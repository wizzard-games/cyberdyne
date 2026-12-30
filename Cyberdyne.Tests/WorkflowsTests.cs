using System.Security.Cryptography;
using System.Text.Json;
using Cyberdyne.Mcp;
using Cyberdyne.Workflows;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorkflowsTests
{
    [Fact]
    public async Task TaskLeases_EnforceAgentRequirementWorktreeExclusivityAndTtlTakeover()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var store = temp.CreateTaskLeaseStore(clock);

        var task1 = await store.CreateTaskAsync("cyberdyne", "Add OAuth", "Implement OAuth flow", priority: 10, requiredAgentKey: "implementer", actorId: "claude-code:oauth");
        var task2 = await store.CreateTaskAsync("cyberdyne", "Add Logging", "Structured logs", priority: 5);
        Assert.Equal("claude-code:oauth", Assert.Single(task1.Events, e => e.Action == "task_create").ActorId);
        Assert.Null(Assert.Single(task2.Events, e => e.Action == "task_create").ActorId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ClaimTaskAsync("cyberdyne", task1.TaskId, "session-1", agentKey: "reviewer"));

        var claim1 = await store.ClaimTaskAsync(
            "cyberdyne",
            task1.TaskId,
            "session-1",
            agentKey: "implementer",
            ttlSeconds: 300,
            worktreePath: @"C:\code\cyberdyne-wt-auth",
            branch: "task/oauth",
            baseSha: "1111111");
        Assert.Equal(TaskLeaseStates.InProgress, claim1.State);
        Assert.False(string.IsNullOrWhiteSpace(claim1.LeaseToken));

        // Another caller cannot double-claim while active.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ClaimTaskAsync("cyberdyne", task1.TaskId, "session-2", agentKey: "implementer"));

        // Another task cannot bind the same active worktree or branch.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ClaimTaskAsync("cyberdyne", task2.TaskId, "session-2", branch: "task/oauth"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ClaimTaskAsync("cyberdyne", task2.TaskId, "session-2", worktreePath: @"C:\code\cyberdyne-wt-auth"));

        // Advance clock past TTL -> lease expires and can be taken over.
        clock.Advance(TimeSpan.FromSeconds(301));
        var expired = await store.ListTasksAsync("cyberdyne", expiredLeasesOnly: true);
        var expiredTask = Assert.Single(expired);
        Assert.Equal(task1.TaskId, expiredTask.TaskId);

        var takeover = await store.ClaimTaskAsync("cyberdyne", task1.TaskId, "session-2", agentKey: "implementer", ttlSeconds: 600);
        Assert.NotEqual(claim1.LeaseToken, takeover.LeaseToken);

        // Old token is rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RenewLeaseAsync("cyberdyne", task1.TaskId, claim1.LeaseToken!));
    }

    [Fact]
    public async Task ClaimTask_RefusesAHarnessThatTheTaskDoesNotAllow()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var store = temp.CreateTaskLeaseStore(clock);
        var task = await store.CreateTaskAsync(
            "cyberdyne", "Codex only", "", allowedHarnesses: ["Codex", "codex-mcp-client"], suggestedModel: " gpt-5-codex ");
        Assert.Equal(["codex"], task.AllowedHarnesses);
        Assert.Equal("gpt-5-codex", task.SuggestedModel);

        Task<TaskActionResult> Claim(string? harness) =>
            store.ClaimTaskAsync(new ClaimTaskRequest("cyberdyne", task.TaskId, "session-1", TtlSeconds: 60, Harness: harness));

        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => Claim("claude-code"));
        Assert.Contains("only for codex, but this call came from claude-code", wrong.Message, StringComparison.Ordinal);
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => Claim(null));
        Assert.Contains("an unknown harness", unknown.Message, StringComparison.Ordinal);

        var claimed = await Claim("codex");
        Assert.Contains("Suggested model: gpt-5-codex.", claimed.Message, StringComparison.Ordinal);

        // An expired lease does not open the Task to another harness.
        clock.Advance(TimeSpan.FromSeconds(61));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Claim("claude-code"));
        await Claim("codex");

        var summary = AgentTaskSummary.Create(Assert.Single(await store.ListTasksAsync("cyberdyne")));
        Assert.Equal(["codex"], summary.AllowedHarnesses);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateTaskAsync("cyberdyne", "Bad", "", allowedHarnesses: [" "]));
    }

    [Fact]
    public async Task ChildTask_TakesTheRoleAndReviewSettingOfItsProject()
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateTaskLeaseStore();
        var project = await store.CreateTaskAsync("cyberdyne", "Project", "", reviewSetting: "agent", childRole: "coder", requestedByUser: true);
        Assert.Null(project.RequiredAgentKey);

        var child = await store.CreateTaskAsync("cyberdyne", "Child", "", parentTaskId: project.TaskId);
        Assert.Equal((project.TaskId, "coder", TaskReviewSettings.Agent), (child.ParentTaskId, child.RequiredAgentKey, child.ReviewSetting));
        var variant = await store.CreateTaskAsync(
            "cyberdyne", "Variant", "", requiredAgentKey: "reviewer-security", parentTaskId: project.TaskId, reviewSetting: "Human");
        Assert.Equal(("reviewer-security", TaskReviewSettings.Human), (variant.RequiredAgentKey, variant.ReviewSetting));

        Assert.Equal(2, (await store.ListTasksAsync("cyberdyne", parentTaskId: project.TaskId)).Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateTaskAsync("cyberdyne", "Lost", "", parentTaskId: "no-such-task"));
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("none", false)]
    [InlineData("agent", false)]
    public async Task OnlyTheUserCanRelaxTheReviewSetting(string setting, bool inProject)
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateTaskLeaseStore();
        var project = await store.CreateTaskAsync("cyberdyne", "Project", "");
        Assert.Equal(TaskReviewSettings.Human, project.ReviewSetting);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateTaskAsync("cyberdyne", "Relaxed", "", parentTaskId: inProject ? project.TaskId : null, reviewSetting: setting));
        Assert.Contains("Only the user can relax the review setting", refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateTaskAsync("cyberdyne", "Typo", "", reviewSetting: "nobody"));
    }

    [Fact]
    public async Task ClaimTask_WaitsForTheTasksThatItDependsOn()
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateTaskLeaseStore();
        var project = await store.CreateTaskAsync("cyberdyne", "Project", "");
        var first = await store.CreateTaskAsync("cyberdyne", "First", "");
        var dropped = await store.CreateTaskAsync("cyberdyne", "Dropped", "");
        var second = await store.CreateTaskAsync("cyberdyne", "Second", "", dependsOn: [first.TaskId, dropped.TaskId, first.TaskId]);
        Assert.Equal([first.TaskId, dropped.TaskId], second.DependsOn);

        await store.DeleteTaskAsync("cyberdyne", dropped.TaskId);
        var claim = await store.ClaimTaskAsync("cyberdyne", first.TaskId, "session-1");
        await store.SubmitForReviewAsync("cyberdyne", first.TaskId, claim.LeaseToken!, "Done.");
        await store.ReviewTaskAsync("cyberdyne", first.TaskId, "ui", accept: true);

        // Approved is not enough: the work is not merged yet.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ClaimTaskAsync("cyberdyne", second.TaskId, "session-2"));
        Assert.Equal($"Task '{second.TaskId}' waits for '{first.TaskId}' to be completed.", refused.Message);

        await store.CompleteTaskAsync("cyberdyne", first.TaskId, "ui");
        Assert.Equal(TaskLeaseStates.InProgress, (await store.ClaimTaskAsync("cyberdyne", second.TaskId, "session-2")).State);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateTaskAsync("cyberdyne", "Lost", "", dependsOn: ["no-such-task"]));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateTaskAsync("cyberdyne", "Circle", "", parentTaskId: project.TaskId, dependsOn: [project.TaskId]));
    }

    [Fact]
    public async Task TasksFromBeforeHarnessRouting_StayOpenToAnyHarness()
    {
        using var temp = TestDataRoot.Create();
        var task = await temp.CreateTaskLeaseStore().CreateTaskAsync("cyberdyne", "Old", "");
        var database = Directory.GetFiles(temp.Root, "workflow.sqlite", SearchOption.AllDirectories).Single();
        await using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                string.Concat(((string[])["allowed_harnesses", "suggested_model", "parent_task_id", "depends_on", "review_setting", "child_role"])
                    .Select(column => $"alter table agent_tasks drop column {column};"));
            await command.ExecuteNonQueryAsync();
        }

        var store = temp.CreateTaskLeaseStore();
        var old = (await store.GetTaskAsync("cyberdyne", task.TaskId))!;
        Assert.Empty(old.AllowedHarnesses);
        Assert.Empty(old.DependsOn);
        Assert.Null(old.ParentTaskId);
        Assert.Equal(TaskReviewSettings.Human, old.ReviewSetting);
        var claim = await store.ClaimTaskAsync(new ClaimTaskRequest("cyberdyne", task.TaskId, "session-1", Harness: "claude-code"));
        Assert.Equal(TaskLeaseStates.InProgress, claim.State);
    }

    [Fact]
    public async Task ListWorktrees_LeavesOutCompletedTasks()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var store = temp.CreateTaskLeaseStore(clock);

        var live = await store.CreateTaskAsync("cyberdyne", "Live", "Still in progress");
        var done = await store.CreateTaskAsync("cyberdyne", "Done", "Merged and finished");
        await store.ClaimTaskAsync("cyberdyne", live.TaskId, "session-1", branch: "task/live");
        var doneClaim = await store.ClaimTaskAsync("cyberdyne", done.TaskId, "session-2", branch: "task/done");
        await store.SubmitForReviewAsync("cyberdyne", done.TaskId, doneClaim.LeaseToken!, "Ready");
        await store.ReviewTaskAsync("cyberdyne", done.TaskId, "reviewer", accept: true);
        await store.CompleteTaskAsync("cyberdyne", done.TaskId, "reviewer", mergeCommit: "abc1234", note: null);

        var worktrees = await store.ListWorktreesAsync("cyberdyne");

        Assert.Equal("task/live", Assert.Single(worktrees).Branch);
    }

    [Fact]
    public async Task TaskCrossSessionReviewLoop_PreservesWorktreeAndRendersMcpResources()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero));
        var tasks = temp.CreateTaskLeaseStore(clock);
        var context = TestHttpContext.ContextFor("cyberdyne");

        var createdJson = await TaskWorkflowTools.task_create("Ship Leases", "Wire task leases", tasks, context, CancellationToken.None, priority: 8);
        using var createdDoc = JsonDocument.Parse(createdJson);
        var taskId = createdDoc.RootElement.GetProperty("taskId").GetString()!;

        var claimJson = await TaskWorkflowTools.task_claim(
            taskId,
            tasks,
            context,
            CancellationToken.None,
            actorId: "antigravity-session-1",
            ttlSeconds: 900,
            worktreePath: @"C:\code\cyberdyne-wt-leases",
            branch: "task/leases",
            baseSha: "aaa111",
            agentKey: "implementer");
        using var claimDoc = JsonDocument.Parse(claimJson);
        var leaseToken = claimDoc.RootElement.GetProperty("leaseToken").GetString()!;

        await TaskWorkflowTools.task_submit_review(
            taskId,
            leaseToken,
            "Implemented TaskLeaseStore and MCP tools.",
            tasks,
            context,
            CancellationToken.None,
            headSha: "bbb222",
            diffSummary: "3 files changed",
            testsRun: "89 passed",
            artifacts: ["Workflows/TaskLeaseStore.cs"]);

        await TaskWorkflowTools.task_review(taskId, "claude-desktop-reviewer", "reject", tasks, context, CancellationToken.None, note: "Add worktree exclusivity test.");

        var afterReject = await tasks.GetTaskAsync("cyberdyne", taskId);
        Assert.Equal(TaskLeaseStates.ChangesRequested, afterReject!.State);
        Assert.Equal("task/leases", afterReject.Worktree?.Branch);
        Assert.Null(afterReject.Lease);

        // Re-claim from a new session, resubmit, approve, and complete.
        var reclaimJson = await TaskWorkflowTools.task_claim(taskId, tasks, context, CancellationToken.None, actorId: "antigravity-session-2", agentKey: "implementer");
        using var reclaimDoc = JsonDocument.Parse(reclaimJson);
        var leaseToken2 = reclaimDoc.RootElement.GetProperty("leaseToken").GetString()!;
        await TaskWorkflowTools.task_submit_review(taskId, leaseToken2, "Added exclusivity test.", tasks, context, CancellationToken.None, headSha: "ccc333");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskWorkflowTools.task_review(taskId, "chatgpt-reviewer", "accept", tasks, context, CancellationToken.None, note: "Looks good."));
        Assert.Contains("Only the user can approve", refused.Message, StringComparison.Ordinal);
        Assert.Equal(TaskLeaseStates.AwaitingReview, (await tasks.GetTaskAsync("cyberdyne", taskId))!.State);
        await tasks.ReviewTaskAsync("cyberdyne", taskId, "ui-reviewer", accept: true, "Looks good.");
        await TaskWorkflowTools.task_complete(taskId, "human", tasks, context, CancellationToken.None, mergeCommit: "ddd444");

        var listResult = await TaskWorkflowTools.task_list(tasks, context, CancellationToken.None);
        var listJson = ((TextContentBlock)listResult.Content[0]).Text;
        var inlineList = listResult.StructuredContent!.Value;
        Assert.Equal("list", inlineList.GetProperty("mode").GetString());
        Assert.Equal(listJson, inlineList.GetProperty("tasks").GetRawText());
        using var listDoc = JsonDocument.Parse(listJson);
        var listed = listDoc.RootElement.EnumerateArray().Single();
        Assert.Equal(taskId, listed.GetProperty("taskId").GetString());
        Assert.Equal("task/leases", listed.GetProperty("branch").GetString());
        Assert.Equal($"cyberdyne://tasks/{taskId}", listed.GetProperty("resource").GetString());
        foreach (var detailOnly in new[] { "events", "review", "description", "attachments" })
        {
            Assert.False(listed.TryGetProperty(detailOnly, out _), $"task_list leaves {detailOnly} to task_get");
        }
        Assert.DoesNotContain("Implemented TaskLeaseStore", listJson, StringComparison.Ordinal);

        var getResult = await TaskWorkflowTools.task_get(taskId, tasks, context, CancellationToken.None);
        var getJson = ((TextContentBlock)getResult.Content[0]).Text;
        Assert.Contains("review_accept", getJson, StringComparison.Ordinal);
        Assert.Contains("Added exclusivity test.", getJson, StringComparison.Ordinal);
        Assert.NotNull(getResult.StructuredContent);
    }

    [Fact]
    public async Task TaskAttachments_StoreFilesAuditAndEnforceLimits()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        var store = temp.CreateTaskLeaseStore(clock);
        var task = await store.CreateTaskAsync("cyberdyne", "Fix layout", "Header overlaps");

        clock.Advance(TimeSpan.FromMinutes(1));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var added = await store.AddAttachmentAsync(
            "cyberdyne",
            task.TaskId,
            @"C:\Users\me\Desktop\broken header.png",
            new MemoryStream(png),
            description: "Before the fix",
            actorId: "session-1");
        Assert.Equal("broken header.png", added.FileName);
        Assert.Equal("image/png", added.ContentType);
        Assert.True(added.IsImage);
        Assert.Equal((long)png.Length, added.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(png)), added.Sha256);

        var log = await store.AddAttachmentAsync("cyberdyne", task.TaskId, "build.log", new MemoryStream("boom"u8.ToArray()));
        Assert.Equal("text/plain", log.ContentType);
        var svg = await store.AddAttachmentAsync("cyberdyne", task.TaskId, "icon.svg", new MemoryStream("<svg/>"u8.ToArray()));
        Assert.False(svg.IsImage);

        var reloaded = await store.GetTaskAsync("cyberdyne", task.TaskId);
        Assert.Equal(3, reloaded!.Attachments.Count);
        Assert.Equal(clock.GetUtcNow(), reloaded.UpdatedAt);
        Assert.Equal(3, reloaded.Events.Count(e => e.Action == "attachment_add"));
        Assert.Equal(TaskLeaseStates.Open, reloaded.State);

        var opened = await store.OpenAttachmentAsync("cyberdyne", task.TaskId, added.AttachmentId);
        Assert.NotNull(opened);
        await using (opened!.Value.Content)
        {
            using var copy = new MemoryStream();
            await opened.Value.Content.CopyToAsync(copy);
            Assert.Equal(png, copy.ToArray());
        }

        Assert.True(await store.RemoveAttachmentAsync("cyberdyne", task.TaskId, log.AttachmentId, "ui"));
        Assert.False(await store.RemoveAttachmentAsync("cyberdyne", task.TaskId, log.AttachmentId, "ui"));
        Assert.Null(await store.OpenAttachmentAsync("cyberdyne", task.TaskId, log.AttachmentId));
        var logPath = Path.Combine(temp.Root, "workspaces", "cyberdyne", "attachments", task.TaskId, log.AttachmentId);
        Assert.False(File.Exists(logPath));
        var afterRemove = await store.GetTaskAsync("cyberdyne", task.TaskId);
        Assert.Equal(2, afterRemove!.Attachments.Count);
        Assert.Contains(afterRemove.Events, e => e.Action == "attachment_remove");

        // Guards: unknown task, empty file, oversized file, path-walking task id.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AddAttachmentAsync("cyberdyne", "task-missing", "a.png", new MemoryStream(png)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AddAttachmentAsync("cyberdyne", task.TaskId, "empty.txt", new MemoryStream()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AddAttachmentAsync("cyberdyne", task.TaskId, "huge.bin", new MemoryStream(new byte[TaskLeaseStore.MaxAttachmentBytes + 1])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AddAttachmentAsync("cyberdyne", "../escape", "a.png", new MemoryStream(png)));
        var leftovers = Directory.GetFiles(Path.Combine(temp.Root, "workspaces", "cyberdyne", "attachments"), "*", SearchOption.AllDirectories);
        Assert.Equal(2, leftovers.Length);
        Assert.Equal(2, afterRemove!.Attachments.Count);
    }

    [Fact]
    public async Task DeleteTask_RemovesRowsAndFilesAndGuardsLiveLease()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
        var store = temp.CreateTaskLeaseStore(clock);
        var doomed = await store.CreateTaskAsync("cyberdyne", "Throwaway", "TEST");
        var kept = await store.CreateTaskAsync("cyberdyne", "Keep me", "Stays");
        await store.AddAttachmentAsync("cyberdyne", doomed.TaskId, "shot.png", new MemoryStream([1, 2, 3]));
        await store.AddAttachmentAsync("cyberdyne", kept.TaskId, "kept.log", new MemoryStream("ok"u8.ToArray()));
        var claim = await store.ClaimTaskAsync("cyberdyne", doomed.TaskId, "session-1", ttlSeconds: 300);
        await store.CreateInputRequestAsync(
            "cyberdyne",
            doomed.TaskId,
            claim.LeaseToken!,
            "Which?",
            [new TaskInputField("pick", "Pick", TaskInputFieldKinds.Choice, ["a", "b"])]);

        // A live lease blocks a delete without its token, and with a wrong one.
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteTaskAsync("cyberdyne", doomed.TaskId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteTaskAsync("cyberdyne", doomed.TaskId, "lease-wrong"));
        Assert.NotNull(await store.GetTaskAsync("cyberdyne", doomed.TaskId));

        var result = await store.DeleteTaskAsync("cyberdyne", doomed.TaskId, claim.LeaseToken);
        Assert.Equal("deleted", result.State);
        Assert.Null(result.Resource);
        Assert.Null(await store.GetTaskAsync("cyberdyne", doomed.TaskId));
        Assert.False(Directory.Exists(Path.Combine(temp.Root, "workspaces", "cyberdyne", "attachments", doomed.TaskId)));

        var dbPath = Path.Combine(temp.Root, "workspaces", "cyberdyne", "workflow.sqlite");
        await using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync();
            foreach (var table in new[] { "agent_tasks", "agent_task_events", "agent_task_attachments", "agent_task_requests" })
            {
                await using var count = connection.CreateCommand();
                count.CommandText = $"select count(*) from {table} where task_id = $task_id;";
                count.Parameters.AddWithValue("$task_id", doomed.TaskId);
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
            }
        }

        // The other task keeps its rows and files.
        var keptAfter = await store.GetTaskAsync("cyberdyne", kept.TaskId);
        Assert.Single(keptAfter!.Attachments);
        Assert.NotEmpty(keptAfter.Events);
        Assert.NotNull(await store.OpenAttachmentAsync("cyberdyne", kept.TaskId, keptAfter.Attachments[0].AttachmentId));

        // An expired lease does not block; a missing task is an error.
        await store.ClaimTaskAsync("cyberdyne", kept.TaskId, "session-2", ttlSeconds: 60);
        clock.Advance(TimeSpan.FromSeconds(61));
        await store.DeleteTaskAsync("cyberdyne", kept.TaskId);
        Assert.Null(await store.GetTaskAsync("cyberdyne", kept.TaskId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteTaskAsync("cyberdyne", kept.TaskId));
    }

    [Fact]
    public async Task TaskDeleteMcpTool_RefusesLiveLeaseWithoutToken()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore(new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)));
        var context = TestHttpContext.ContextFor("cyberdyne");
        Assert.Contains("task_delete", McpCatalog.AllToolNames);

        var created = await tasks.CreateTaskAsync("cyberdyne", "Throwaway", "TEST");
        var claim = await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "session-1");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskWorkflowTools.task_delete(created.TaskId, tasks, context, CancellationToken.None));
        Assert.Contains("leaseToken", refused.Message, StringComparison.Ordinal);

        var json = await TaskWorkflowTools.task_delete(created.TaskId, tasks, context, CancellationToken.None, leaseToken: claim.LeaseToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(created.TaskId, doc.RootElement.GetProperty("taskId").GetString());
        Assert.Equal("deleted", doc.RootElement.GetProperty("state").GetString());
        Assert.Null(await tasks.GetTaskAsync("cyberdyne", created.TaskId));
    }

    [Fact]
    public async Task TaskAttachmentMcpTools_ReturnImagesAndText()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        var workspaces = temp.CreateStore();
        await workspaces.CreateWorkspaceAsync("Cyberdyne", "cyberdyne", temp.Root);
        var tasks = temp.CreateTaskLeaseStore(clock);
        var context = TestHttpContext.ContextFor("cyberdyne");
        var task = await tasks.CreateTaskAsync("cyberdyne", "Screenshot evidence", "");

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9 };
        var screenshotPath = Path.Combine(temp.Root, "shot.png");
        await File.WriteAllBytesAsync(screenshotPath, png);

        var fromPathJson = await TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, workspaces, context, CancellationToken.None, sourcePath: screenshotPath, description: "After", actorId: "implementer");
        using var fromPath = JsonDocument.Parse(fromPathJson);
        var imageId = fromPath.RootElement.GetProperty("attachmentId").GetString()!;
        Assert.Equal("shot.png", fromPath.RootElement.GetProperty("fileName").GetString());
        Assert.Equal("implementer", fromPath.RootElement.GetProperty("addedBy").GetString());

        var fromBase64Json = await TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, workspaces, context, CancellationToken.None,
            contentBase64: "data:text/plain;base64," + Convert.ToBase64String("all green"u8.ToArray()),
            fileName: "tests.txt");
        using var fromBase64 = JsonDocument.Parse(fromBase64Json);
        var textId = fromBase64.RootElement.GetProperty("attachmentId").GetString()!;

        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, workspaces, context, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, workspaces, context, CancellationToken.None, sourcePath: "relative.png"));
        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, workspaces, context, CancellationToken.None, contentBase64: "aGk="));

        var image = await TaskWorkflowTools.task_attachment_get(task.TaskId, imageId, tasks, context, CancellationToken.None);
        var imageBlock = Assert.Single(image.Content.OfType<ImageContentBlock>());
        Assert.Equal("image/png", imageBlock.MimeType);
        Assert.Equal(png, imageBlock.DecodedData.ToArray());

        var text = await TaskWorkflowTools.task_attachment_get(task.TaskId, textId, tasks, context, CancellationToken.None);
        Assert.Contains(text.Content.OfType<TextContentBlock>(), block => block.Text == "all green");

        var taskResult = await TaskWorkflowTools.task_get(task.TaskId, tasks, context, CancellationToken.None);
        var taskJson = ((TextContentBlock)taskResult.Content[0]).Text;
        Assert.Contains(imageId, taskJson, StringComparison.Ordinal);
        Assert.NotNull(image.StructuredContent);
    }

    [Fact]
    public async Task TaskAttachmentRoles_DefaultToEvidenceAndRejectUnknownValues()
    {
        using var temp = TestDataRoot.Create();
        var workspaces = temp.CreateStore();
        await workspaces.CreateWorkspaceAsync("Cyberdyne", "cyberdyne", temp.Root);
        var store = temp.CreateTaskLeaseStore();
        var context = TestHttpContext.ContextFor("cyberdyne");
        var task = await store.CreateTaskAsync("cyberdyne", "Design sign-off", "");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 4, 2 };

        var plain = await store.AddAttachmentAsync("cyberdyne", task.TaskId, "evidence.png", new MemoryStream(png));
        Assert.Equal(TaskAttachmentRoles.Evidence, plain.Role);
        var design = await store.AddAttachmentAsync("cyberdyne", task.TaskId, "01-detail.png", new MemoryStream(png), role: " Design ");
        Assert.Equal(TaskAttachmentRoles.Design, design.Role);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.AddAttachmentAsync("cyberdyne", task.TaskId, "x.png", new MemoryStream(png), role: "mockup"));

        var shotPath = Path.Combine(temp.Root, "asset.png");
        await File.WriteAllBytesAsync(shotPath, png);
        var json = await TaskWorkflowTools.task_attachment_add(
            task.TaskId, store, workspaces, context, CancellationToken.None, sourcePath: shotPath, role: "asset");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("asset", doc.RootElement.GetProperty("role").GetString());
        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, store, workspaces, context, CancellationToken.None, sourcePath: shotPath, role: "draft"));

        var reloaded = await store.GetTaskAsync("cyberdyne", task.TaskId);
        Assert.Equal("evidence,design,asset", string.Join(",", reloaded!.Attachments.Select(a => a.Role)));
        Assert.Equal(3, reloaded.Attachments.Count);
    }

    [Fact]
    public async Task TaskAttachmentRoleColumn_AddedToExistingDatabaseAsEvidence()
    {
        using var temp = TestDataRoot.Create();
        var dbPath = Path.Combine(temp.Root, "workspaces", "cyberdyne", "workflow.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        await using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            // The schema before attachment roles, with one task and one attachment row.
            command.CommandText =
                """
                create table agent_tasks (
                    workspace_key text not null, task_id text not null, title text not null, description text not null,
                    state text not null, priority integer not null default 0, required_agent_key text null,
                    assigned_agent_key text null, lease_holder text null, lease_token text null, lease_acquired_at text null,
                    lease_expires_at text null, worktree_path text null, branch text null, base_sha text null, head_sha text null,
                    review_summary text null, review_evidence_json text null, review_feedback text null, reviewed_by text null,
                    created_at text not null, updated_at text not null, primary key (workspace_key, task_id));
                create table agent_task_attachments (
                    workspace_key text not null, task_id text not null, attachment_id text not null, file_name text not null,
                    content_type text not null, size_bytes integer not null, sha256 text not null, description text null,
                    added_by text null, created_at text not null, primary key (workspace_key, attachment_id));
                insert into agent_tasks(workspace_key, task_id, title, description, state, created_at, updated_at)
                values ('cyberdyne', 'task-old', 'Old task', '', 'open', '2026-12-01T00:00:00+00:00', '2026-12-01T00:00:00+00:00');
                insert into agent_task_attachments(workspace_key, task_id, attachment_id, file_name, content_type, size_bytes, sha256, created_at)
                values ('cyberdyne', 'task-old', 'att-old', 'old.png', 'image/png', 3, 'abc', '2026-12-01T00:00:00+00:00');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var store = temp.CreateTaskLeaseStore();
        var task = await store.GetTaskAsync("cyberdyne", "task-old");
        Assert.Equal(TaskAttachmentRoles.Evidence, Assert.Single(task!.Attachments).Role);

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 };
        var added = await store.AddAttachmentAsync("cyberdyne", "task-old", "new.png", new MemoryStream(png), role: "design");
        Assert.Equal(TaskAttachmentRoles.Design, added.Role);
        var again = temp.CreateTaskLeaseStore();
        Assert.Equal(2, (await again.GetTaskAsync("cyberdyne", "task-old"))!.Attachments.Count);
    }

    [Fact]
    public async Task TaskInputRequests_EnforceLeasesTypedFieldsHumanOnlyGuardAndAuditEvents()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();

        var created = await tasks.CreateTaskAsync("cyberdyne", "Pick palette", "Needs user input", priority: 2);
        var claim = await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "agent-session-1", agentKey: "implementer");
        var leaseToken = claim.LeaseToken!;

        // Wrong lease token is rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tasks.CreateInputRequestAsync(
                "cyberdyne",
                created.TaskId,
                "wrong-token",
                "Which color?",
                [new TaskInputField("color", "Color", TaskInputFieldKinds.Choice, ["noir", "slate"])]));

        // Choice field without options is rejected.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tasks.CreateInputRequestAsync(
                "cyberdyne",
                created.TaskId,
                leaseToken,
                "Empty choice",
                [new TaskInputField("color", "Color", TaskInputFieldKinds.Choice, [])]));

        // Unknown attachmentId is rejected.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tasks.CreateInputRequestAsync(
                "cyberdyne",
                created.TaskId,
                leaseToken,
                "Bad attachment",
                [new TaskInputField("note", "Note", TaskInputFieldKinds.Text, [])],
                attachmentIds: ["att-missing"]));

        // Valid humanOnly request via MCP task_ask keeps Task state in_progress and sets NeedsInput.
        var context = TestHttpContext.ContextFor("cyberdyne");
        var askJson = await TaskWorkflowTools.task_ask(
            created.TaskId,
            leaseToken,
            "Approve Tech Noir palette?",
            [
                new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["tech-noir", "carbon"], Required: true),
                new TaskInputField("ship", "Ship today?", TaskInputFieldKinds.Bool, [], Required: true),
                new TaskInputField("notes", "Notes", TaskInputFieldKinds.Text, [], Required: false)
            ],
            tasks,
            context,
            CancellationToken.None,
            humanOnly: true);
        Assert.Contains("req-", askJson, StringComparison.Ordinal);

        var loaded = await tasks.GetTaskAsync("cyberdyne", created.TaskId);
        Assert.NotNull(loaded);
        Assert.Equal(TaskLeaseStates.InProgress, loaded!.State);
        Assert.True(loaded.NeedsInput);
        var requestId = Assert.Single(loaded.Requests).RequestId;

        // MCP task_answer refuses humanOnly requests.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TaskWorkflowTools.task_answer(
                created.TaskId,
                requestId,
                new Dictionary<string, string> { ["theme"] = "tech-noir", ["ship"] = "true" },
                tasks,
                context,
                CancellationToken.None));

        // UI answer validates required fields.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tasks.AnswerInputRequestAsync(
                "cyberdyne",
                created.TaskId,
                requestId,
                new Dictionary<string, string> { ["theme"] = "tech-noir" },
                actorId: "ui",
                fromMcp: false));

        // UI answer succeeds, normalizes bool, clears NeedsInput, and records input_answer event.
        var answered = await tasks.AnswerInputRequestAsync(
            "cyberdyne",
            created.TaskId,
            requestId,
            new Dictionary<string, string> { ["theme"] = "tech-noir", ["ship"] = "yes", ["notes"] = "Looks sharp" },
            actorId: "ui",
            fromMcp: false);
        Assert.Equal(TaskInputRequestStates.Answered, answered.State);
        Assert.Equal("true", answered.Answer!.Values["ship"]);

        // Final answer cannot be overwritten.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tasks.AnswerInputRequestAsync(
                "cyberdyne",
                created.TaskId,
                requestId,
                new Dictionary<string, string> { ["theme"] = "carbon", ["ship"] = "false" },
                actorId: "ui",
                fromMcp: false));

        var after = await tasks.GetTaskAsync("cyberdyne", created.TaskId);
        Assert.False(after!.NeedsInput);
        Assert.Contains(after.Events, e => e.Action == "input_ask");
        Assert.Contains(after.Events, e => e.Action == "input_answer");

        // Non-humanOnly request can be answered via MCP task_answer, and another can be withdrawn.
        var mcpReq = await tasks.CreateInputRequestAsync(
            "cyberdyne",
            created.TaskId,
            leaseToken,
            "Which branch?",
            [new TaskInputField("branch", "Branch", TaskInputFieldKinds.Text, [])],
            humanOnly: false);
        var mcpAnswerJson = await TaskWorkflowTools.task_answer(
            created.TaskId,
            mcpReq.RequestId,
            new Dictionary<string, string> { ["branch"] = "main" },
            tasks,
            context,
            CancellationToken.None);
        Assert.Contains("\"answered\"", mcpAnswerJson, StringComparison.Ordinal);

        var withdrawReq = await tasks.CreateInputRequestAsync(
            "cyberdyne",
            created.TaskId,
            leaseToken,
            "Nevermind?",
            [new TaskInputField("ok", "Ok", TaskInputFieldKinds.Bool, [])]);
        var withdrawn = await tasks.WithdrawInputRequestAsync("cyberdyne", created.TaskId, withdrawReq.RequestId, leaseToken);
        Assert.Equal(TaskInputRequestStates.Withdrawn, withdrawn.State);
    }

    [Fact]
    public void TaskAskElicitation_MapsFieldsRoundTripsStateAndYieldsValuesOnlyOnAccept()
    {
        var request = new TaskInputRequest(
            "req-1",
            "task-1",
            "Ship the palette?",
            [
                new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["tech-noir", "carbon"]),
                new TaskInputField("ship", "Ship today?", TaskInputFieldKinds.Bool, []),
                new TaskInputField("notes", "Notes", TaskInputFieldKinds.Text, [], Required: false),
                new TaskInputField("review", "Review", TaskInputFieldKinds.Comments, [], Required: false)
            ],
            ["att-1"],
            HumanOnly: false,
            TaskInputRequestStates.Open,
            AskedBy: null,
            AgentKey: null,
            DateTimeOffset.UnixEpoch);

        var form = TaskAskElicitation.BuildForm(request);
        Assert.Contains("Ship the palette?", form.Message, StringComparison.Ordinal);
        Assert.Contains("att-1", form.Message, StringComparison.Ordinal);
        var properties = form.RequestedSchema!.Properties;
        var themeSchema = Assert.IsType<ElicitRequestParams.UntitledSingleSelectEnumSchema>(properties["theme"]);
        Assert.Equal<string>(["tech-noir", "carbon"], themeSchema.Enum);
        Assert.IsType<ElicitRequestParams.BooleanSchema>(properties["ship"]);
        Assert.IsType<ElicitRequestParams.StringSchema>(properties["notes"]);
        Assert.IsType<ElicitRequestParams.StringSchema>(properties["review"]);
        Assert.Equal("theme,ship", string.Join(",", form.RequestedSchema.Required ?? []));

        var state = TaskAskElicitation.EncodeState("task-1", "req-1");
        Assert.True(TaskAskElicitation.TryDecodeState(state, out var taskId, out var requestId));
        Assert.Equal("task-1", taskId);
        Assert.Equal("req-1", requestId);
        Assert.False(TaskAskElicitation.TryDecodeState("spike-v1:x", out _, out _));
        Assert.False(TaskAskElicitation.TryDecodeState("task_ask:v1:task-1", out _, out _));
        Assert.False(TaskAskElicitation.TryDecodeState(null, out _, out _));

        var formCapability = new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() } };
        var urlOnly = new ClientCapabilities { Elicitation = new ElicitationCapability { Url = new UrlElicitationCapability() } };
        Assert.True(TaskAskElicitation.CanAsk(true, formCapability));
        Assert.False(TaskAskElicitation.CanAsk(false, formCapability));
        Assert.False(TaskAskElicitation.CanAsk(true, new ClientCapabilities()));
        Assert.False(TaskAskElicitation.CanAsk(true, urlOnly));
        Assert.False(TaskAskElicitation.CanAsk(true, null));

        static IDictionary<string, InputResponse> Responses(ElicitResult result) =>
            new Dictionary<string, InputResponse> { [TaskAskElicitation.InputKey] = InputResponse.FromElicitResult(result) };

        var accepted = TaskAskElicitation.ReadAcceptedValues(Responses(new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement>
            {
                ["theme"] = JsonSerializer.SerializeToElement("carbon"),
                ["ship"] = JsonSerializer.SerializeToElement(true),
                ["count"] = JsonSerializer.SerializeToElement(3)
            }
        }));
        Assert.NotNull(accepted);
        Assert.Equal("carbon", accepted!["theme"]);
        Assert.Equal("true", accepted["ship"]);
        Assert.Equal("3", accepted["count"]);
        Assert.Null(TaskAskElicitation.ReadAcceptedValues(Responses(new ElicitResult { Action = "decline" })));
        Assert.Null(TaskAskElicitation.ReadAcceptedValues(Responses(new ElicitResult { Action = "cancel" })));
        Assert.Null(TaskAskElicitation.ReadAcceptedValues(null));
    }

    [Fact]
    public async Task TaskAsk_AsksThroughMrtrOverLoopbackAndKeepsDeclinedInInbox()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        var workspaceContext = TestHttpContext.ContextFor("cyberdyne");

        var askTool = McpServerTool.Create(
            (string taskId, string leaseToken, McpServer server, RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken) =>
                TaskWorkflowTools.task_ask(
                    taskId,
                    leaseToken,
                    "Ship the palette?",
                    [
                        new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["tech-noir", "carbon"]),
                        new TaskInputField("ship", "Ship today?", TaskInputFieldKinds.Bool, []),
                        new TaskInputField("notes", "Notes", TaskInputFieldKinds.Text, [], Required: false)
                    ],
                    tasks,
                    workspaceContext,
                    cancellationToken,
                    humanOnly: true,
                    server: server,
                    context: context),
            new McpServerToolCreateOptions { Name = "task_ask" });

        async Task<(string TaskId, string RequestText)> AskAsync(Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicit)
        {
            var created = await tasks.CreateTaskAsync("cyberdyne", "Pick palette", "MRTR", priority: 1);
            var claim = await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "agent-session-mrtr", agentKey: "implementer");

            var clientOptions = new McpClientOptions();
            if (elicit is not null)
            {
                clientOptions.Handlers = new McpClientHandlers { ElicitationHandler = elicit };
            }

            await using var pipe = await InMemoryMcpPipe.ConnectAsync(
                new McpServerOptions { ToolCollection = [askTool] },
                clientOptions);

            var result = await pipe.Client.CallToolAsync(
                "task_ask",
                new Dictionary<string, object?> { ["taskId"] = created.TaskId, ["leaseToken"] = claim.LeaseToken });
            var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
            Assert.False(result.IsError is true, $"task_ask call should succeed: {text}");
            return (created.TaskId, text);
        }

        async Task<TaskInputRequest> OnlyRequestAsync(string taskId)
        {
            var task = await tasks.GetTaskAsync("cyberdyne", taskId);
            return Assert.Single(task!.Requests);
        }

        // Accept: the form shows the fields, and the answer is recorded in the same call, humanOnly included.
        ElicitRequestParams? seen = null;
        var (acceptedTaskId, acceptedText) = await AskAsync((request, _) =>
        {
            seen = request;
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>
                {
                    ["theme"] = JsonSerializer.SerializeToElement("carbon"),
                    ["ship"] = JsonSerializer.SerializeToElement(true)
                }
            });
        });
        Assert.Contains("\"delivery\": \"answered\"", acceptedText, StringComparison.Ordinal);
        Assert.Contains("Ship the palette?", seen?.Message ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("theme,ship", string.Join(",", seen?.RequestedSchema?.Required ?? []));
        var accepted = await OnlyRequestAsync(acceptedTaskId);
        Assert.Equal(TaskInputRequestStates.Answered, accepted.State);
        Assert.Equal(TaskAskElicitation.AnsweredBy, accepted.Answer!.AnsweredBy);
        Assert.Equal("carbon", accepted.Answer.Values["theme"]);
        Assert.Equal("true", accepted.Answer.Values["ship"]);

        // Decline: the request stays open in the Inbox.
        var (declinedTaskId, declinedText) = await AskAsync((_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }));
        Assert.Contains("\"delivery\": \"inbox\"", declinedText, StringComparison.Ordinal);
        Assert.Equal(TaskInputRequestStates.Open, (await OnlyRequestAsync(declinedTaskId)).State);
        Assert.True((await tasks.GetTaskAsync("cyberdyne", declinedTaskId))!.NeedsInput);

        // Accept without a required field: nothing is recorded, and the request stays open.
        var (invalidTaskId, invalidText) = await AskAsync((_, _) => ValueTask.FromResult(new ElicitResult
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement> { ["theme"] = JsonSerializer.SerializeToElement("carbon") }
        }));
        Assert.Contains("not recorded", invalidText, StringComparison.Ordinal);
        Assert.Equal(TaskInputRequestStates.Open, (await OnlyRequestAsync(invalidTaskId)).State);

        // A client with no elicitation handler gets the Inbox path, not an error.
        var (inboxTaskId, inboxText) = await AskAsync(elicit: null);
        Assert.Contains("\"delivery\": \"inbox\"", inboxText, StringComparison.Ordinal);
        Assert.Equal(TaskInputRequestStates.Open, (await OnlyRequestAsync(inboxTaskId)).State);

        // The attribute-bound tool takes server and context from the SDK, not from the model's arguments.
        var services = new ServiceCollection()
            .AddSingleton(tasks)
            .AddSingleton(workspaceContext)
            .BuildServiceProvider();
        var bound = McpServerTool.Create(
            typeof(TaskWorkflowTools).GetMethod(nameof(TaskWorkflowTools.task_ask))!,
            target: null,
            new McpServerToolCreateOptions { Services = services });
        var schema = bound.ProtocolTool.InputSchema.GetProperty("properties");
        Assert.True(schema.TryGetProperty("taskId", out _));
        Assert.False(schema.TryGetProperty("server", out _));
        Assert.False(schema.TryGetProperty("context", out _));
    }
}
