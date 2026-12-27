using System.Net;
using System.Text.Json;
using Cyberdyne.Hosting;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorkspaceEventsTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private const string Workspace = "events-ws";
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(15);

    private readonly CyberdyneWebApplicationFactory _factory;

    public WorkspaceEventsTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void EventTypeMapping_AndWildcardPatterns_WorkForCurrentAndFutureDomains()
    {
        Assert.Equal(WorkspaceEventTypes.TaskCreated, WorkspaceEventTypes.FromTaskAction("task_create"));
        Assert.Equal(WorkspaceEventTypes.TaskReviewAccepted, WorkspaceEventTypes.FromTaskAction("review_accept"));
        Assert.Equal(WorkspaceEventTypes.TaskReviewRejected, WorkspaceEventTypes.FromTaskAction("review_reject"));
        Assert.Equal(WorkspaceEventTypes.TaskAskAnswered, WorkspaceEventTypes.FromTaskAction("input_answer"));
        Assert.Equal("task.custom_future", WorkspaceEventTypes.FromTaskAction("custom_future"));

        Assert.True(WorkspaceEventTypes.MatchesPattern("task.created", "*"));
        Assert.True(WorkspaceEventTypes.MatchesPattern("task.created", "task.*"));
        Assert.True(WorkspaceEventTypes.MatchesPattern("task.review.accepted", "task.review.*"));
        Assert.True(WorkspaceEventTypes.MatchesPattern("knowledge.suggestion.created", "knowledge.*"));
        Assert.False(WorkspaceEventTypes.MatchesPattern("task.created", "task.review.*"));
        Assert.False(WorkspaceEventTypes.MatchesPattern("knowledge.updated", "task.*"));
    }

    [Fact]
    public void EventFilter_MatchesStateAgentKeyAndExcludeActor()
    {
        using var payloadDoc = JsonDocument.Parse("{}");
        var ev = new WorkspaceEvent(
            Cursor: 7,
            Type: WorkspaceEventTypes.TaskCreated,
            WorkspaceKey: "cyberdyne",
            ResourceUri: "cyberdyne://tasks/t1",
            TaskId: "t1",
            TaskTitle: "Add feature",
            TaskState: TaskLeaseStates.Open,
            RequiredAgentKey: "implementer",
            ActorId: "ui",
            AgentKey: null,
            FromState: "",
            ToState: TaskLeaseStates.Open,
            Payload: payloadDoc.RootElement.Clone(),
            OccurredAt: DateTimeOffset.UtcNow);

        var matching = new WorkspaceEventFilter(["task.*"], "t1", "open", "implementer", "antigravity:worker");
        Assert.True(matching.Matches(ev));

        var excludedActor = new WorkspaceEventFilter(["task.*"], ExcludeActor: "ui");
        Assert.False(excludedActor.Matches(ev));

        var wrongAgent = new WorkspaceEventFilter(["task.*"], AgentKey: "reviewer");
        Assert.False(wrongAgent.Matches(ev));
    }

    [Fact]
    public async Task WaitForEvents_FullBatch_DoesNotSkipTheMatchesItLeftOut()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        var filter = new WorkspaceEventFilter([WorkspaceEventTypes.TaskCreated]);

        // Events: created A, claimed A, created B, created C. With a limit of 2, C must come in the next batch.
        var a = await tasks.CreateTaskAsync("cyberdyne", "A", "Desc");
        await tasks.ClaimTaskAsync(new ClaimTaskRequest("cyberdyne", a.TaskId, "agent"));
        await tasks.CreateTaskAsync("cyberdyne", "B", "Desc");
        await tasks.CreateTaskAsync("cyberdyne", "C", "Desc");

        var first = await tasks.WaitForEventsAsync("cyberdyne", filter, afterCursor: 0, timeout: Long, maxEvents: 2);
        var second = await tasks.WaitForEventsAsync("cyberdyne", filter, first.Cursor, timeout: Long, maxEvents: 2);

        Assert.Equal(["A", "B"], first.Events.Select(ev => ev.TaskTitle));
        Assert.Equal(["C"], second.Events.Select(ev => ev.TaskTitle));
    }

    [Fact]
    public async Task WaitForEvents_WakesImmediatelyOnMatchingTaskCreated_AndReturnsCursor()
    {
        using var temp = TestDataRoot.Create();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, new ResourceChangeNotifier());
        var filter = new WorkspaceEventFilter([WorkspaceEventTypes.TaskCreated]);

        var waitTask = tasks.WaitForEventsAsync("cyberdyne", filter, afterCursor: 0, timeout: Long);
        Assert.False(waitTask.IsCompleted);

        var created = await tasks.CreateTaskAsync("cyberdyne", "Watch me", "Desc", priority: 1, requiredAgentKey: "implementer");
        var batch = await waitTask.WaitAsync(Long);

        Assert.True(batch.Matched);
        var ev = Assert.Single(batch.Events);
        Assert.Equal(WorkspaceEventTypes.TaskCreated, ev.Type);
        Assert.Equal(created.TaskId, ev.TaskId);
        Assert.Equal("Watch me", ev.TaskTitle);
        Assert.Equal("implementer", ev.RequiredAgentKey);
        Assert.Equal(ev.Cursor, batch.Cursor);
    }

    [Fact]
    public async Task WaitForEvents_CatchesUpFromExplicitCursor_AndAdvancesPastNonMatchingEvents()
    {
        using var temp = TestDataRoot.Create();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, new ResourceChangeNotifier());

        var created = await tasks.CreateTaskAsync("cyberdyne", "Catchup", "Desc");
        var claim = await tasks.ClaimTaskAsync("cyberdyne", created.TaskId, "session-1");
        await tasks.SubmitForReviewAsync("cyberdyne", created.TaskId, claim.LeaseToken!, "Ready");

        var reviewBatch = await tasks.WaitForEventsAsync(
            "cyberdyne",
            new WorkspaceEventFilter([WorkspaceEventTypes.TaskReviewSubmitted]),
            afterCursor: 0,
            timeout: TimeSpan.FromSeconds(1));

        Assert.True(reviewBatch.Matched);
        var ev = Assert.Single(reviewBatch.Events);
        Assert.Equal(WorkspaceEventTypes.TaskReviewSubmitted, ev.Type);
        Assert.True(reviewBatch.Cursor >= 3);

        // Waiting again from the returned cursor with no new events times out cleanly.
        var emptyBatch = await tasks.WaitForEventsAsync(
            "cyberdyne",
            new WorkspaceEventFilter([WorkspaceEventTypes.TaskReviewAccepted]),
            afterCursor: reviewBatch.Cursor,
            timeout: TimeSpan.FromSeconds(1));
        Assert.False(emptyBatch.Matched);
        Assert.Empty(emptyBatch.Events);
        Assert.Equal(reviewBatch.Cursor, emptyBatch.Cursor);
    }

    [Fact]
    public async Task HttpEventsWait_AndCliWait_ReturnMatchedEvent()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var cursorBefore = await tasks.GetLatestEventCursorAsync(Workspace);

        using var output = new StringWriter();
        using var error = new StringWriter();
        using var handler = _factory.Server.CreateHandler();

        var cliTask = EventWaitCommand.RunWaitAsync(
            [
                "wait",
                "--workspace", Workspace,
                "--base-url", _factory.Server.BaseAddress.ToString(),
                "--event", "task.created",
                "--after", cursorBefore.ToString(),
                "--timeout", "10"
            ],
            output,
            error,
            Directory.GetCurrentDirectory(),
            handler);

        var created = await tasks.CreateTaskAsync(Workspace, "CLI Wait Task", "Triggered while waiting");
        var exitCode = await cliTask.WaitAsync(Long);

        Assert.Equal(EventWaitCommand.ExitMatched, exitCode);
        Assert.Equal(string.Empty, error.ToString());

        using var json = JsonDocument.Parse(output.ToString());
        Assert.True(json.RootElement.GetProperty("matched").GetBoolean());
        var first = json.RootElement.GetProperty("events")[0];
        Assert.Equal(WorkspaceEventTypes.TaskCreated, first.GetProperty("type").GetString());
        Assert.Equal(created.TaskId, first.GetProperty("taskId").GetString());
    }

    [Fact]
    public async Task HttpEventsSse_StreamsLiveEvents_AndResumesFromLastEventId()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var cursorBefore = await tasks.GetLatestEventCursorAsync(Workspace);

        var created = await tasks.CreateTaskAsync(Workspace, "SSE Resume Task", "Before connect");
        var claim = await tasks.ClaimTaskAsync(Workspace, created.TaskId, "session-sse");
        await tasks.SubmitForReviewAsync(Workspace, created.TaskId, claim.LeaseToken!, "Review me");

        using var client = _factory.CreateClient();
        using var cts = new CancellationTokenSource(Long);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/workspaces/{Workspace}/events?events=task.created,task.review.*");
        request.Headers.TryAddWithoutValidation("Last-Event-ID", cursorBefore.ToString());

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);

        var receivedTypes = new List<string>();
        while (receivedTypes.Count < 2)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            Assert.NotNull(line);
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                receivedTypes.Add(line["event: ".Length..]);
            }
        }

        Assert.Equal([WorkspaceEventTypes.TaskCreated, WorkspaceEventTypes.TaskReviewSubmitted], receivedTypes);
    }

    [Fact]
    public async Task AntigravityInstallSidecar_WritesManifestAndStarterConfig_WithoutOverwritingExistingConfig()
    {
        using var temp = TestDataRoot.Create();
        var configDir = Path.Combine(temp.Root, "agy-config");
        var repoDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(repoDir);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AntigravitySidecarCommand.RunAsync(
            [
                "antigravity", "install-sidecar",
                "--workspace", "cyberdyne",
                "--base-url", "http://localhost:9003",
                "--workspace-dir", repoDir,
                "--config-dir", configDir,
                "--sidecar-id", "test-watcher"
            ],
            output,
            error,
            repoDir);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error.ToString());

        var sidecarPath = Path.Combine(configDir, "sidecars", "test-watcher", "sidecar.json");
        var watcherConfigPath = Path.Combine(configDir, "sidecars", "test-watcher", "watcher-config.json");
        Assert.True(File.Exists(sidecarPath));
        Assert.True(File.Exists(watcherConfigPath));

        using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarPath));
        Assert.Equal("cyberdyne", manifestDoc.RootElement.GetProperty("command").GetString());
        Assert.Equal("always", manifestDoc.RootElement.GetProperty("restart_policy").GetString());
        var args = manifestDoc.RootElement.GetProperty("args").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["antigravity", "watch", "--config", watcherConfigPath], args);

        // Customize watcher-config.json and confirm re-running install-sidecar without --force preserves it.
        await File.WriteAllTextAsync(watcherConfigPath, "{\"workspace\":\"custom\",\"rules\":[]}");
        var exit2 = await AntigravitySidecarCommand.RunAsync(
            [
                "antigravity", "install-sidecar",
                "--workspace", "cyberdyne",
                "--config-dir", configDir,
                "--sidecar-id", "test-watcher"
            ],
            new StringWriter(),
            new StringWriter(),
            repoDir);
        Assert.Equal(0, exit2);
        Assert.Contains("\"custom\"", await File.ReadAllTextAsync(watcherConfigPath));
    }

    [Fact]
    public async Task AntigravityDispatch_WakesBoundConversations_AndOpensNoneByDefault()
    {
        using var temp = TestDataRoot.Create();
        var mapPath = Path.Combine(temp.Root, "task-conversations.json");
        var config = AntigravitySidecarCommand.CreateDefaultWatcherConfig("cyberdyne", "http://localhost:9003");
        var invocations = new List<IReadOnlyList<string>>();

        AntigravitySidecarCommand.AgentApiRunner runner = (args, _) =>
        {
            invocations.Add(args);
            var stdout = args[0] == "new-conversation"
                ? "{\"conversationId\":\"11111111-2222-3333-4444-555555555555\"}"
                : "ok";
            return Task.FromResult(new AgentApiResult(0, stdout, ""));
        };

        using var payloadDoc = JsonDocument.Parse("{}");
        var createdEvent = new WorkspaceEvent(
            1, WorkspaceEventTypes.TaskCreated, "cyberdyne", "cyberdyne://tasks/t-42",
            "t-42", "Implement watcher", TaskLeaseStates.Open, null, "ui", null, "", TaskLeaseStates.Open,
            payloadDoc.RootElement.Clone(), DateTimeOffset.UtcNow);

        await AntigravitySidecarCommand.DispatchEventAsync(
            createdEvent, config, mapPath, dryRun: false, runner, new StringWriter(), new StringWriter());

        var approvedEvent = new WorkspaceEvent(
            2, WorkspaceEventTypes.TaskReviewAccepted, "cyberdyne", "cyberdyne://tasks/t-42",
            "t-42", "Implement watcher", TaskLeaseStates.Approved, null, "ui-reviewer", null,
            TaskLeaseStates.AwaitingReview, TaskLeaseStates.Approved,
            payloadDoc.RootElement.Clone(), DateTimeOffset.UtcNow);

        await AntigravitySidecarCommand.DispatchEventAsync(
            approvedEvent, config, mapPath, dryRun: false, runner, new StringWriter(), new StringWriter());
        Assert.Empty(invocations);

        // A user can still add a rule that opens a conversation, which then gets the later events.
        var optIn = config with
        {
            Rules = [new AntigravityWatcherRule([WorkspaceEventTypes.TaskCreated], AntigravityWatcherActions.NewConversation, "Start {{taskId}}"), .. config.Rules]
        };
        await AntigravitySidecarCommand.DispatchEventAsync(
            createdEvent, optIn, mapPath, dryRun: false, runner, new StringWriter(), new StringWriter());
        await AntigravitySidecarCommand.DispatchEventAsync(
            approvedEvent, optIn, mapPath, dryRun: false, runner, new StringWriter(), new StringWriter());

        Assert.Equal(2, invocations.Count);
        Assert.Equal("new-conversation", invocations[0][0]);
        Assert.Contains("t-42", invocations[0][^1]);
        Assert.Equal(["send-message", "--as-user", "11111111-2222-3333-4444-555555555555"], invocations[1].Take(3));
        Assert.Equal(4, invocations[1].Count);
        Assert.Contains("task.review.accepted", invocations[1][^1]);
    }

    [Fact]
    public void AntigravityResolveAgentApi_PrefersTheExecutableAntigravityProvides()
    {
        var provided = AntigravitySidecarCommand.ResolveAgentApi(@"C:\agy\language_server.exe", ["send-message"]);
        Assert.Equal(@"C:\agy\language_server.exe", provided.Executable);
        Assert.Equal(["agentapi", "send-message"], provided.Args);

        var fallback = AntigravitySidecarCommand.ResolveAgentApi(null, ["send-message"]);
        Assert.Equal("agentapi", fallback.Executable);
        Assert.Equal(["send-message"], fallback.Args);
    }

    [Fact]
    public async Task AntigravityBind_StoresConversationIdInStateDir()
    {
        using var temp = TestDataRoot.Create();
        var stateDir = Path.Combine(temp.Root, "state");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await AntigravitySidecarCommand.RunAsync(
            ["antigravity", "bind", "task-abc", "--conversation-id", "conv_999", "--state-dir", stateDir],
            output,
            error,
            temp.Root);

        Assert.Equal(0, exit);
        var mapJson = await File.ReadAllTextAsync(Path.Combine(stateDir, "task-conversations.json"));
        Assert.Contains("task-abc", mapJson);
        Assert.Contains("conv_999", mapJson);
    }

    [Fact]
    public async Task AntigravityWatch_StreamsSseEvents_DispatchesAndPersistsCursor()
    {
        using var temp = TestDataRoot.Create();
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var cursorBefore = await tasks.GetLatestEventCursorAsync(Workspace);

        var configPath = Path.Combine(temp.Root, "watcher-config.json");
        var stateDir = Path.Combine(temp.Root, "state");
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "cursor.txt"), cursorBefore.ToString());
        await File.WriteAllTextAsync(Path.Combine(stateDir, "task-conversations.json"), """{"sidecar-live":"conv_live_1"}""");

        var config = AntigravitySidecarCommand.CreateDefaultWatcherConfig(Workspace, _factory.Server.BaseAddress.ToString());
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(config, CyberdyneJson.Indented));

        using var cts = new CancellationTokenSource(Long);
        var dispatched = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        AntigravitySidecarCommand.AgentApiRunner runner = (args, _) =>
        {
            dispatched.TrySetResult(args);
            return Task.FromResult(new AgentApiResult(0, "ok", ""));
        };

        using var handler = _factory.Server.CreateHandler();
        var watchTask = AntigravitySidecarCommand.RunAsync(
            ["antigravity", "watch", "--config", configPath, "--state-dir", stateDir],
            new StringWriter(),
            new StringWriter(),
            temp.Root,
            handler,
            runner,
            cts.Token);

        var created = await tasks.CreateTaskAsync(Workspace, "Sidecar Live Task", "Wake Antigravity", requestedTaskId: "sidecar-live");
        var claim = await tasks.ClaimTaskAsync(Workspace, created.TaskId, "antigravity:live");
        await tasks.SubmitForReviewAsync(Workspace, created.TaskId, claim.LeaseToken!, "Ready");
        await tasks.ReviewTaskAsync(Workspace, created.TaskId, "ui-reviewer", accept: true);
        var argsReceived = await dispatched.Task.WaitAsync(Long);
        cts.Cancel();
        var exit = await watchTask.WaitAsync(Long);

        Assert.Equal(0, exit);
        Assert.Equal(["send-message", "--as-user", "conv_live_1"], argsReceived.Take(3));
        Assert.Contains(created.TaskId, argsReceived[^1]);

        var persistedCursor = long.Parse((await File.ReadAllTextAsync(Path.Combine(stateDir, "cursor.txt"))).Trim());
        Assert.True(persistedCursor > cursorBefore);
    }
}
