using Cyberdyne.Hosting;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class CodexSidecarTests : IDisposable
{
    private const string Workspace = "watch-tests";
    private readonly TestDataRoot _temp = TestDataRoot.Create();
    private readonly TaskLeaseStore _tasks;
    private readonly string _thread = Guid.NewGuid().ToString();
    private readonly List<IReadOnlyList<string>> _sent = [];
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public CodexSidecarTests() => _tasks = _temp.CreateTaskLeaseStore();

    public void Dispose() => _temp.Dispose();

    private CodexSidecar Sidecar(int code = 0) =>
        new(new CyberdyneStorageOptions(_temp.Root), _tasks, NullLogger<CodexSidecar>.Instance)
        {
            Queue = (args, _) =>
            {
                _sent.Add(args);
                return Task.FromResult(new AgentApiResult(code, "", ""));
            }
        };

    private Task<int> Cli(params string[] args) =>
        Sidecar().RunAsync(["codex", .. args, "--workspace", Workspace], _output, _error, _temp.Root);

    private async Task<string> SubmittedAsync()
    {
        var task = await _tasks.CreateTaskAsync(Workspace, "Scratch", "Test");
        var claim = await _tasks.ClaimTaskAsync(Workspace, task.TaskId, "fixture");
        await _tasks.SubmitForReviewAsync(Workspace, task.TaskId, claim.LeaseToken!, "Review");
        return task.TaskId;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartAndReplayDeliverOnceToOriginalThread(bool accept)
    {
        var task = await SubmittedAsync();
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        var other = await SubmittedAsync();
        await _tasks.ReviewTaskAsync(Workspace, other, "user", true, "Other");
        await _tasks.ReviewTaskAsync(Workspace, task, "user", accept, "Do not embed feedback");
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        var events = await _tasks.ListEventsAfterAsync(Workspace, 0);
        await Sidecar().DeliverAsync(Workspace, [.. events, events[^1]], default);
        await Sidecar().DeliverAsync(Workspace, events, default);
        var message = Assert.Single(_sent);
        Assert.Equal(["queue", "--thread", _thread, "--message"], message.Take(4));
        Assert.Contains(accept ? "task.review.accepted" : "task.review.rejected", message.Last());
        Assert.Contains(task, message.Last());
        Assert.DoesNotContain("embed feedback", message.Last());
    }

    [Fact]
    public async Task NoReplayBeforeBindingAndNoSilentRetargeting()
    {
        var task = await SubmittedAsync();
        await _tasks.ReviewTaskAsync(Workspace, task, "user", true, "Done");
        Assert.Equal(1, await Cli("bind", task, "--thread", "invalid"));
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        Assert.Equal(1, await Cli("bind", task, "--thread", Guid.NewGuid().ToString()));
        await Sidecar().DeliverAsync(Workspace, await _tasks.ListEventsAfterAsync(Workspace, 0), default);
        Assert.Empty(_sent);
        Assert.Equal(0, await Cli("unbind", task));
        Assert.Empty(Sidecar().Workspaces());
    }

    [Fact]
    public async Task OnlyLastAnswerWakesAfterAllGatesClear()
    {
        var task = await _tasks.CreateTaskAsync(Workspace, "Test", "Test");
        var claim = await _tasks.ClaimTaskAsync(Workspace, task.TaskId, "fixture");
        Assert.Equal(0, await Cli("bind", task.TaskId, "--thread", _thread));
        Task<TaskInputRequest> Ask() => _tasks.CreateInputRequestAsync(Workspace, task.TaskId,
            claim.LeaseToken!, "Theme?", [new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["one", "two"])]);
        var first = await Ask();
        var second = await Ask();
        foreach (var request in new[] { first, second })
        {
            await _tasks.AnswerInputRequestAsync(Workspace, task.TaskId, request.RequestId,
                new Dictionary<string, string> { ["theme"] = "one" }, "user");
            await Sidecar().DeliverAsync(Workspace, await _tasks.ListEventsAfterAsync(Workspace, 0), default);
            if (request == first) Assert.Empty(_sent);
        }
        Assert.Contains("task.ask.answered", Assert.Single(_sent).Last());
    }

    [Fact]
    public async Task ReclaimedTaskDoesNotReplayOldRejection()
    {
        var task = await SubmittedAsync();
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        await _tasks.ReviewTaskAsync(Workspace, task, "user", false, "Fix it");
        await _tasks.ClaimTaskAsync(Workspace, task, "new-worker");
        await Sidecar().DeliverAsync(Workspace, await _tasks.ListEventsAfterAsync(Workspace, 0), default);
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task ReplayOfAnswersAndWithdrawalCoalescesIntoOneWake()
    {
        var task = await _tasks.CreateTaskAsync(Workspace, "Question", "Test");
        var claim = await _tasks.ClaimTaskAsync(Workspace, task.TaskId, "fixture");
        Assert.Equal(0, await Cli("bind", task.TaskId, "--thread", _thread));
        for (var i = 0; i < 2; i++)
        {
            var question = await _tasks.CreateInputRequestAsync(Workspace, task.TaskId, claim.LeaseToken!, "Theme?",
                [new TaskInputField("theme", "Theme", TaskInputFieldKinds.Choice, ["one", "two"])]);
            if (i == 0)
                await _tasks.AnswerInputRequestAsync(Workspace, task.TaskId, question.RequestId,
                    new Dictionary<string, string> { ["theme"] = "one" }, "user");
            else
                await _tasks.WithdrawInputRequestAsync(Workspace, task.TaskId, question.RequestId, claim.LeaseToken!);
        }
        await Sidecar().DeliverAsync(Workspace, await _tasks.ListEventsAfterAsync(Workspace, 0), default);
        Assert.Contains("task.ask.withdrawn", Assert.Single(_sent).Last());
    }

    [Fact]
    public async Task QueueFailureLeavesReservationUntilExplicitRetry()
    {
        var task = await SubmittedAsync();
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        await _tasks.ReviewTaskAsync(Workspace, task, "user", true, "OK");
        var events = await _tasks.ListEventsAfterAsync(Workspace, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Sidecar(1).DeliverAsync(Workspace, events, default));
        await Sidecar().DeliverAsync(Workspace, events, default);
        Assert.Single(_sent);
        Assert.Equal(0, await Cli("retry", task));
        Assert.Equal(1, await Cli("retry", task));
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task SharedCursorHasOneWriterAndPreviewDoesNotConsumeEvents()
    {
        var task = await SubmittedAsync();
        var events = await _tasks.ListEventsAfterAsync(Workspace, 0);
        using (var real = new SidecarWatcher(_temp.Root))
        {
            real.Advance(0);
            Assert.Throws<IOException>(() => new SidecarWatcher(_temp.Root));
            using var preview = new SidecarWatcher(_temp.Root, preview: true);
            await preview.DeliverAsync(events[^1], (_, _) => Task.CompletedTask, default);
        }
        using var resumed = new SidecarWatcher(_temp.Root);
        Assert.Equal(0, resumed.Cursor);
        Assert.Equal(task, events[^1].TaskId);
    }

    [Fact]
    public async Task HostDiscoversBindingAndReplaysOfflineDecisionOnlyOnce()
    {
        var task = await SubmittedAsync();
        Assert.Equal(0, await Cli("bind", task, "--thread", _thread));
        await _tasks.ReviewTaskAsync(Workspace, task, "user", true, "OK");
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sidecar = new CodexSidecar(new CyberdyneStorageOptions(_temp.Root), _tasks, NullLogger<CodexSidecar>.Instance)
        {
            Queue = (args, _) =>
            {
                _sent.Add(args);
                sent.TrySetResult();
                return Task.FromResult(new AgentApiResult(0, "", ""));
            }
        };
        using var host = new CodexSidecarHost(sidecar, NullLogger<CodexSidecarHost>.Instance);
        await host.StartAsync(default);
        try { await sent.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await host.StopAsync(default); }
        await Sidecar().DeliverAsync(Workspace, await _tasks.ListEventsAfterAsync(Workspace, 0), default);
        Assert.Single(_sent);
    }
}
