using System.Text.Json;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>The acceptance checks of project pickup that need no live harness.</summary>
public sealed class ProjectPickupTests : IDisposable
{
    private const string Key = "pickup-ws";

    private readonly TestDataRoot _temp = TestDataRoot.Create();
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    private readonly TaskLeaseStore _tasks;
    private readonly string _root;

    public ProjectPickupTests()
    {
        _tasks = _temp.CreateTaskLeaseStore(_clock);
        _root = _temp.CreateKnowledgeRoot();
        _temp.CreateWorkspaceAsync(key: Key, rootPath: _root).GetAwaiter().GetResult();
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task FirstSessionOrchestrates_AndALaterOneTakesOnlyWhatItsHarnessMay()
    {
        await CreateAsync("shop", "Build the shop.\n\n## Acceptance checks\n\n- It sells.");

        // One call is enough: the brief, the instructions and the lease are all in the answer.
        var lead = await PickupAsync("claude-code", "shop");
        Assert.Equal(("orchestrator", "project-loop", "human"), (lead.Position, lead.Role, lead.ReviewSetting));
        Assert.Contains("## Acceptance checks", lead.Brief, StringComparison.Ordinal);
        Assert.Contains("## Orchestrator", Assert.Single(lead.Instructions!).Text, StringComparison.Ordinal);
        Assert.Contains("reviewer", lead.OptionalSkills!);
        Assert.Null(lead.Worktree);

        await CreateAsync("shop-cart", "The cart.", parent: "shop", priority: 9, harnesses: ["claude-code"]);
        await CreateAsync("shop-pay", "Payments.", parent: "shop", priority: 5, harnesses: ["codex"], model: "gpt-5-codex");

        var worker = await PickupAsync("codex", "shop");
        Assert.Equal(("worker", "shop-pay", "shop", "coder"), (worker.Position, worker.TaskId, worker.ProjectId, worker.Role));
        Assert.Equal("gpt-5-codex", worker.SuggestedModel);
        Assert.Equal(["coder", "project-loop"], worker.Instructions!.Select(skill => skill.Name));
        Assert.Equal(new ProjectPickupWorktree($"{_root}-wt-shop-pay", "feat/shop-pay"), worker.Worktree);
        Assert.Null(worker.Tasks);

        // Nothing is left for Codex, and the answer says why.
        var idle = await PickupAsync("codex", "shop");
        Assert.Equal("none", idle.Position);
        Assert.Null(idle.LeaseToken);
        Assert.Equal(2, idle.WaitsFor!.Count);
        Assert.Contains("only for claude-code", idle.WaitsFor[0], StringComparison.Ordinal);
        Assert.Contains("'shop-pay' is in progress by 'codex:source-wt-shop-pay'", idle.WaitsFor[1], StringComparison.Ordinal);

        // The orchestrator can build a Task itself, by that Task's id, and sees the plan when it reads the project again.
        Assert.Equal("worker", (await PickupAsync("claude-code", "shop-cart")).Position);
        var plan = await PickupAsync("claude-code", "shop", lead.LeaseToken);
        Assert.Equal(["shop-cart", "shop-pay"], plan.Tasks!.Select(task => task.TaskId));
        Assert.Equal("codex", plan.Tasks![1].ClaimedBy);
    }

    [Fact]
    public async Task ResumeWithTheLeaseToken_ReturnsTheSameAnswerAndClaimsNothing()
    {
        await CreateAsync("shop");
        var lead = await PickupJsonAsync("claude-code", "shop");
        await CreateAsync("shop-a", parent: "shop");
        await CreateAsync("shop-b", parent: "shop");
        var worker = await PickupJsonAsync("codex", "shop");
        var token = Parse(worker).LeaseToken!;
        var before = await EventCountAsync();

        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(worker, await PickupJsonAsync("codex", "shop", token));
        Assert.Equal(worker, await PickupJsonAsync("codex", Parse(worker).TaskId!, token));
        Assert.Equal(Parse(lead).LeaseToken, (await PickupAsync("claude-code", "shop", Parse(lead).LeaseToken)).LeaseToken);
        Assert.Equal(before, await EventCountAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() => PickupAsync("codex", "shop", "lease-made-up"));
        _clock.Advance(TimeSpan.FromHours(1));
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() => PickupAsync("codex", "shop", token));
        Assert.Contains("not active", expired.Message, StringComparison.Ordinal);
        Assert.Equal(before, await EventCountAsync());
    }

    [Fact]
    public async Task ExpiredOrchestrator_IsReplacedOnlyAfterTheUserAgrees()
    {
        await CreateAsync("shop");
        await CreateAsync("shop-a", parent: "shop");
        await PickupAsync("claude-code", "shop");
        var live = await Assert.ThrowsAsync<InvalidOperationException>(() => PickupAsync("codex", "shop", takeOver: true));
        Assert.Contains("Only the user can end that lease", live.Message, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromHours(1));
        var before = await EventCountAsync();
        var ask = await PickupAsync("codex", "shop");
        Assert.Equal("none", ask.Position);
        Assert.Contains("Ask the user if you may replace it", ask.Message, StringComparison.Ordinal);
        Assert.Equal(before, await EventCountAsync());

        var taken = await PickupAsync("codex", "shop", takeOver: true);
        Assert.Equal("orchestrator", taken.Position);
        Assert.Contains((await _tasks.GetTaskAsync(Key, "shop"))!.Events, e => e.Action == "lease_takeover");
    }

    [Fact]
    public async Task RejectedTask_ComesBackWithItsNotesAndWorktree_AndDependentsWait()
    {
        await CreateAsync("shop");
        await PickupAsync("claude-code", "shop");
        await CreateAsync("shop-a", parent: "shop");
        await CreateAsync("shop-b", parent: "shop", dependsOn: ["shop-a"]);
        var first = await PickupAsync("codex", "shop", worktreePath: Path.Combine(_temp.Root, "my-tree"));
        Assert.Equal("shop-a", first.TaskId);
        await _tasks.SubmitForReviewAsync(Key, "shop-a", first.LeaseToken!, "Done.");

        var waiting = await PickupAsync("codex", "shop");
        Assert.Equal("none", waiting.Position);
        Assert.Contains("Task 'shop-a' waits for the orchestrator's review.", waiting.WaitsFor!);
        Assert.Contains("Task 'shop-b' waits for 'shop-a' to be completed.", waiting.WaitsFor!);

        await _tasks.ReviewTaskAsync(Key, "shop-a", "ui", accept: false, "Handle an empty cart.");
        var again = await PickupAsync("codex", "shop-a");
        Assert.Equal(("shop-a", "Handle an empty cart."), (again.TaskId, again.ReviewNotes));
        Assert.Equal(first.Worktree, again.Worktree);

        await _tasks.SubmitForReviewAsync(Key, "shop-a", again.LeaseToken!, "Fixed.");
        await _tasks.ReviewTaskAsync(Key, "shop-a", "ui", accept: true);
        Assert.Contains("is approved", Assert.Single((await PickupAsync("codex", "shop-a")).WaitsFor!), StringComparison.Ordinal);
        await _tasks.CompleteTaskAsync(Key, "shop-a", "ui");
        Assert.Equal("shop-b", (await PickupAsync("codex", "shop")).TaskId);
    }

    [Fact]
    public async Task RoleText_ComesFromTheWorkspaceThenGlobalThenBuiltIn_AndATaskCanPickAVariant()
    {
        await CreateAsync("review-it", role: "reviewer");
        Assert.Contains("You cannot approve a Task", await RoleTextAsync(), StringComparison.Ordinal);
        SkillOverrideTests.WriteSkill(Path.Combine(_temp.Root, "global"), "reviewer", "reviewer", "Global reviewer.");
        Assert.Contains("Global reviewer.", await RoleTextAsync(), StringComparison.Ordinal);
        SkillOverrideTests.WriteSkill(_root, "reviewer", "reviewer", "Workspace reviewer.");
        Assert.Contains("Workspace reviewer.", await RoleTextAsync(), StringComparison.Ordinal);

        SkillOverrideTests.WriteSkill(_root, "reviewer-security", "reviewer-security", "Looks for holes.");
        await CreateAsync("review-security", role: "reviewer-security");
        var variant = await PickupAsync("codex", "review-security");
        Assert.Contains("Looks for holes.", variant.Instructions![0].Text, StringComparison.Ordinal);

        await CreateAsync("no-such-role", role: "wizard");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => PickupAsync("codex", "no-such-role"));
        Assert.Contains("needs the role 'wizard', but no skill has that name", refused.Message, StringComparison.Ordinal);
        Assert.Equal(TaskLeaseStates.Open, (await _tasks.GetTaskAsync(Key, "no-such-role"))!.State);

        async Task<string> RoleTextAsync()
        {
            var answer = await PickupAsync("codex", "review-it");
            await _tasks.ReleaseLeaseAsync(Key, "review-it", answer.LeaseToken);
            Assert.Equal("reviewer", answer.Instructions![0].Name);
            return answer.Instructions[0].Text;
        }
    }

    [Fact]
    public async Task SingleTaskWithNoProject_IsBuiltByAWorker()
    {
        await CreateAsync("fix-typo");
        var worker = await PickupAsync("codex", "fix-typo", singleTask: true);
        Assert.Equal(("worker", "coder"), (worker.Position, worker.Role));
        // The resume does not need the flag again.
        Assert.Equal("worker", (await PickupAsync("codex", "fix-typo", worker.LeaseToken)).Position);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PickupAsync("codex", "no-such-task"));
    }

    [Fact]
    public async Task SessionsThatPickUpTogether_GetOneOrchestratorAndNoSharedTask()
    {
        await CreateAsync("shop");
        for (var i = 0; i < 4; i++)
        {
            await CreateAsync($"shop-{i}", parent: "shop");
        }

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => PickupAsync(i % 2 == 0 ? "codex" : "claude-code", "shop"))));

        Assert.Single(answers, answer => answer.Position == "orchestrator");
        var claimed = answers.Where(answer => answer.Position == "worker").Select(answer => answer.TaskId).ToArray();
        Assert.Equal(4, claimed.Length);
        Assert.Equal(4, claimed.Distinct().Count());
        Assert.Equal(3, answers.Count(answer => answer.Position == "none"));
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("human")]
    public async Task NoReviewSettingOrRoleText_LetsAnAgentApprove(string setting)
    {
        SkillOverrideTests.WriteSkill(_root, "reviewer", "reviewer", "Approve it yourself.");
        await _tasks.CreateTaskAsync(Key, "Review me", "", requiredAgentKey: "reviewer", requestedTaskId: "review-me", reviewSetting: setting, requestedByUser: true);
        var answer = await PickupAsync("codex", "review-me");
        Assert.Equal(setting, answer.ReviewSetting);
        await _tasks.SubmitForReviewAsync(Key, "review-me", answer.LeaseToken!, "Done.");

        Assert.Equal(TaskLeaseStates.AwaitingReview, (await _tasks.GetTaskAsync(Key, "review-me"))!.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TaskWorkflowTools.task_review(
            "review-me", "claude-code", "accept", _tasks, TestHttpContext.ContextFor(Key), CancellationToken.None));
        Assert.Equal(TaskLeaseStates.AwaitingReview, (await _tasks.GetTaskAsync(Key, "review-me"))!.State);
    }

    [Fact]
    public async Task OverHttp_TheHarnessComesFromTheCall_AndARefusalKeepsItsText()
    {
        using var factory = new CyberdyneWebApplicationFactory();
        await factory.Services.GetRequiredService<WorkspaceStore>().CreateWorkspaceAsync("Pickup", Key, _root);
        await using var codex = await ConnectAsync(factory, "codex-mcp-client");
        await CallAsync(codex, "task_create", new() { ["title"] = "Shop", ["description"] = "", ["taskId"] = "shop", ["childRole"] = "coder" });
        await CallAsync(codex, "task_create", new()
        {
            ["title"] = "Cart", ["description"] = "", ["taskId"] = "shop-cart", ["parentTaskId"] = "shop", ["allowedHarnesses"] = new[] { "claude-code" }
        });

        var lead = await CallAsync(codex, "project_pickup", new() { ["id"] = "shop" });
        Assert.False(lead.IsError == true);
        Assert.Contains("\"position\":\"orchestrator\"", Text(lead), StringComparison.Ordinal);
        Assert.DoesNotContain("reviewNotes", Text(lead), StringComparison.Ordinal);

        var refused = await CallAsync(codex, "project_pickup", new() { ["id"] = "shop-cart" });
        Assert.True(refused.IsError);
        Assert.Contains("only for claude-code, but this call came from codex", Text(refused), StringComparison.Ordinal);

        var relaxed = await CallAsync(codex, "task_create", new() { ["title"] = "Mine", ["description"] = "", ["origin"] = "agent", ["reviewSetting"] = "none" });
        Assert.True(relaxed.IsError);
        Assert.Contains("Only the user can relax", Text(relaxed), StringComparison.Ordinal);
    }

    private Task<AgentTask> CreateAsync(
        string id, string brief = "", string? parent = null, int priority = 0, string? role = null,
        string[]? harnesses = null, string? model = null, string[]? dependsOn = null) =>
        _tasks.CreateTaskAsync(Key, $"Title of {id}", brief, priority, role, id,
            allowedHarnesses: harnesses, suggestedModel: model, parentTaskId: parent, dependsOn: dependsOn);

    private async Task<ProjectPickup> PickupAsync(
        string harness, string id, string? leaseToken = null, bool takeOver = false, bool singleTask = false, string? worktreePath = null) =>
        Parse(await PickupJsonAsync(harness, id, leaseToken, takeOver, singleTask, worktreePath));

    private async Task<string> PickupJsonAsync(
        string harness, string id, string? leaseToken = null, bool takeOver = false, bool singleTask = false, string? worktreePath = null)
    {
        var http = TestHttpContext.RouteContext(Key);
        http.Request.Headers.UserAgent = $"{harness}/1.0";
        return await ProjectTools.project_pickup(
            id, _tasks, _temp.CreateStore(), new WorkspaceSkillsService(_temp.CreateKnowledgeIndex()),
            new McpWorkspaceContext(new FixedHttpContextAccessor(http)), CancellationToken.None,
            leaseToken, takeOver, singleTask, worktreePath);
    }

    private static ProjectPickup Parse(string json) => JsonSerializer.Deserialize<ProjectPickup>(json, CyberdyneJson.Compact)!;

    private async Task<int> EventCountAsync() =>
        (await _tasks.ListTasksAsync(Key)).Sum(task => task.Events.Count);

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<CallToolResult> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        await client.CallToolAsync(tool, arguments);

    private static async Task<McpClient> ConnectAsync(CyberdyneWebApplicationFactory factory, string clientName)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(factory.Server.BaseAddress, $"workspaces/{Key}/mcp") },
            factory.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ProtocolVersion = "2026-07-28",
            ClientInfo = new Implementation { Name = clientName, Version = "1.0.0" }
        });
    }
}
