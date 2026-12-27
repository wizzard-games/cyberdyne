using System.Text.Json;
using Cyberdyne.Mcp;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class HarnessIdentityTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private const string Workspace = "harness-ws";

    private readonly CyberdyneWebApplicationFactory _factory;

    public HarnessIdentityTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("claude-code", "claude-code/2.1.347 (claude-desktop, agent-sdk/0.3.347)", "claude-code")]
    [InlineData(null, "claude-code/2.1.316 (cli)", "claude-code")]
    [InlineData(null, "codex-mcp-client/0.178.0-alpha.5", "codex")]
    [InlineData(null, "antigravity-client/2.41.1", "antigravity")]
    [InlineData("antigravity-client", "Go-http-client/1.1", "antigravity")]
    [InlineData("claude-ai (via mcp-remote 0.1.37)", "undici", "claude-ai")]
    [InlineData("Visual Studio Code", null, "visual-studio-code")]
    [InlineData(null, "undici", null)]
    [InlineData(null, "Go-http-client/2.0", null)]
    [InlineData(null, "curl/8.18.0", null)]
    [InlineData(null, "", null)]
    [InlineData("  ", null, null)]
    public void Detect_PrefersClientInfo_AndIgnoresHttpLibraries(string? clientName, string? userAgent, string? expected) =>
        Assert.Equal(expected, HarnessIdentity.Detect(clientName, userAgent));

    [Theory]
    [InlineData("codex", @"C:\wt\overview\", "codex:overview")]
    [InlineData("codex", "/home/me/wt/overview", "codex:overview")]
    [InlineData("codex", null, "codex")]
    [InlineData(null, "/home/me/wt/overview", null)]
    public void DefaultActorId_JoinsTheHarnessAndTheWorktreeFolder(string? harness, string? path, string? expected) =>
        Assert.Equal(expected, HarnessIdentity.DefaultActorId(harness, path));

    [Theory]
    [InlineData("2026-07-28", "claude-code", "undici", "claude-code")]
    [InlineData("2025-06-18", "codex-mcp-client", "codex-mcp-client/0.178.0", "codex")]
    public async Task CreateAndClaim_OverHttp_RecordTheCallerWithoutBeingTold(
        string protocolVersion, string clientName, string userAgent, string expected)
    {
        await using var client = await ConnectAsync(protocolVersion, clientName, userAgent);
        var taskId = $"detect-{expected}";

        await CallAsync(client, "task_create", new() { ["title"] = "Find me", ["description"] = "", ["taskId"] = taskId });
        var claim = await CallAsync(client, "task_claim", new() { ["taskId"] = taskId, ["worktreePath"] = "/wt/find-me" });

        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var claimed = (await tasks.GetTaskAsync(Workspace, taskId))!;
        Assert.Equal(expected, claimed.CreatedBy?.Harness);
        Assert.Equal(expected, claimed.ClaimedBy?.Harness);
        Assert.Equal($"{expected}:find-me", claimed.Lease?.Holder);
        Assert.Null(claimed.Lease?.AgentKey);

        // The claimer stays on the Task when review submission drops the lease.
        await tasks.SubmitForReviewAsync(Workspace, taskId, claim.GetProperty("leaseToken").GetString()!, "Done.");
        var summary = AgentTaskSummary.Create((await tasks.GetTaskAsync(Workspace, taskId))!);
        Assert.Null(summary.Lease);
        Assert.Equal(expected, summary.CreatedBy);
        Assert.Equal(expected, summary.ClaimedBy);
    }

    [Fact]
    public async Task RoutedTask_OverHttp_RefusesOtherHarnesses_AndOnlyTheClaimerSeesTheToken()
    {
        await using var claude = await ConnectAsync("2026-07-28", "claude-code", "undici");
        await using var codex = await ConnectAsync("2025-06-18", "codex-mcp-client", "codex-mcp-client/0.178.0");
        await CallAsync(claude, "task_create", new()
        {
            ["title"] = "For Codex", ["description"] = "", ["taskId"] = "routed", ["allowedHarnesses"] = new[] { "codex" }
        });

        var refused = await claude.CallToolAsync("task_claim", new Dictionary<string, object?> { ["taskId"] = "routed" });
        Assert.True(refused.IsError);
        Assert.Contains("only for codex", refused.Content.OfType<TextContentBlock>().Single().Text, StringComparison.Ordinal);

        var token = (await CallAsync(codex, "task_claim", new() { ["taskId"] = "routed" })).GetProperty("leaseToken").GetString()!;
        foreach (var tool in (string[])["task_get", "task_list", "cyberdyne_tasks_ui", "ui_task_action"])
        {
            var seen = await claude.CallToolAsync(tool, tool == "task_list"
                ? new Dictionary<string, object?>()
                : new Dictionary<string, object?> { ["taskId"] = "routed", ["action"] = "refresh" });
            Assert.False(seen.IsError == true, tool);
            Assert.DoesNotContain(token, JsonSerializer.Serialize(seen, ModelContextProtocol.McpJsonUtilities.DefaultOptions), StringComparison.Ordinal);
        }

        // The claimer still works with the token from its claim.
        await CallAsync(codex, "task_submit_review", new() { ["taskId"] = "routed", ["leaseToken"] = token, ["summary"] = "Done." });
    }

    [Fact]
    public async Task EventsWithoutAHarness_UseTheActorId_AndAReleaseClearsTheClaimer()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var created = await tasks.CreateTaskAsync(Workspace, "Old task", "", actorId: "ui");
        var claim = await tasks.ClaimTaskAsync(Workspace, created.TaskId, "codex:old-worktree");

        var claimed = (await tasks.GetTaskAsync(Workspace, created.TaskId))!;
        Assert.Equal("ui", claimed.CreatedBy?.Label);
        Assert.Equal("codex", claimed.ClaimedBy?.Harness);

        await tasks.ReleaseLeaseAsync(Workspace, created.TaskId, claim.LeaseToken);
        Assert.Null((await tasks.GetTaskAsync(Workspace, created.TaskId))!.ClaimedBy);
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        Assert.False(result.IsError == true, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private async Task<McpClient> ConnectAsync(string protocolVersion, string clientName, string userAgent)
    {
        var http = _factory.CreateClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_factory.Server.BaseAddress, $"workspaces/{Workspace}/mcp") },
            http,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ProtocolVersion = protocolVersion,
            ClientInfo = new Implementation { Name = clientName, Version = "1.0.0" }
        });
    }
}
