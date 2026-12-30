using Cyberdyne.Mcp;
using Cyberdyne.Workflows;
using Cyberdyne.Workspaces;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class TaskApprovalTests : IDisposable
{
    private const string Key = "cyberdyne";
    private readonly TestDataRoot _temp = TestDataRoot.Create();
    private readonly TaskLeaseStore _tasks;

    public TaskApprovalTests() => _tasks = _temp.CreateTaskLeaseStore();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task TheOrchestratorApprovesSubWork_AndTheUserSignsOffTheProject()
    {
        var project = await StartProjectAsync();
        await SubmitChildAsync("part");
        Assert.Empty(await InboxAsync());

        await ApproveAsync("part", project);
        var part = await GetAsync("part");
        Assert.Equal((TaskLeaseStates.Approved, "lead"), (part.State, part.Review!.ReviewedBy));
        await _tasks.CompleteTaskAsync(Key, "part", "lead");

        await _tasks.SubmitForReviewAsync(Key, "shop", project, "All done.");
        Assert.Equal("shop", Assert.Single(await InboxAsync()).Task.TaskId);
        await RefusedAsync("shop", project, "not part of a project");
    }

    [Fact]
    public async Task ApprovalNeedsTheLiveLeaseOfTheRightProject()
    {
        var project = await StartProjectAsync();
        var other = await StartProjectAsync("other");
        var worker = await SubmitChildAsync("part");
        await RefusedAsync("part", null, "Only the user can approve");
        await RefusedAsync("part", worker, "does not match");
        await RefusedAsync("part", other, "does not match");

        // No session runs the project any more, so the review goes up to the user.
        await _tasks.ReleaseLeaseAsync(Key, "shop", project);
        await RefusedAsync("part", project, "not actively leased");
        Assert.Equal("part", Assert.Single(await InboxAsync()).Task.TaskId);
        Assert.Equal(TaskLeaseStates.Approved, (await _tasks.ReviewTaskAsync(Key, "part", "ui", accept: true)).State);
    }

    [Fact]
    public async Task Designs_HumanReviews_AndOwnWork_WaitForTheUser()
    {
        var project = await StartProjectAsync();
        await CreateAsync("mockup", "shop");
        await _tasks.AddAttachmentAsync(Key, "mockup", "a.png", new MemoryStream([1]), role: TaskAttachmentRoles.Design);
        await SubmitAsync("mockup");
        await RefusedAsync("mockup", project, "has Designs");

        await CreateAsync("strict", "shop", "human");
        await SubmitAsync("strict");
        await RefusedAsync("strict", project, "review setting is human");
        Assert.Equal(["mockup", "strict"], (await InboxAsync()).Select(item => item.Task.TaskId).Order());

        await CreateAsync("own", "shop");
        await SubmitAsync("own", "lead");
        await RefusedAsync("own", project, "cannot approve it");
    }

    [Fact]
    public async Task ATaskOutsideAProject_StartsOpen_AndWaitsForTheUserAtTheEnd()
    {
        await CreateAsync("alone", origin: "agent");
        var task = await GetAsync("alone");
        Assert.Equal((TaskLeaseStates.Open, "agent", false), (task.State, task.Origin, task.OrchestratorMayApprove));
        await SubmitAsync("alone");
        Assert.Equal("alone", Assert.Single(await InboxAsync()).Task.TaskId);
        await Assert.ThrowsAsync<ArgumentException>(() => CreateAsync("typo", origin: "nobody"));
    }

    [Fact]
    public async Task WhenTheUserTurnsReviewOff_SubmitApproves_ExceptDesigns()
    {
        await _tasks.CreateTaskAsync(Key, "Free", "", requestedTaskId: "free", reviewSetting: "none", requestedByUser: true);
        await CreateAsync("free-child", "free");
        await SubmitAsync("free-child");
        var child = await GetAsync("free-child");
        Assert.Equal(TaskLeaseStates.Approved, child.State);
        Assert.Null(child.Review!.ReviewedBy);

        await _tasks.AddAttachmentAsync(Key, "free", "a.png", new MemoryStream([1]), role: TaskAttachmentRoles.Design);
        await SubmitAsync("free");
        Assert.Equal(TaskLeaseStates.AwaitingReview, (await GetAsync("free")).State);
    }

    private async Task<string> StartProjectAsync(string id = "shop")
    {
        await CreateAsync(id);
        return (await _tasks.ClaimTaskAsync(Key, id, "lead")).LeaseToken!;
    }

    private async Task<string> SubmitChildAsync(string id)
    {
        await CreateAsync(id, "shop");
        return await SubmitAsync(id);
    }

    private Task CreateAsync(string id, string? parent = null, string? reviewSetting = null, string origin = "user") =>
        TaskWorkflowTools.task_create(id, "", _tasks, TestHttpContext.ContextFor(Key), CancellationToken.None,
            taskId: id, parentTaskId: parent, reviewSetting: reviewSetting, origin: origin);

    private async Task<string> SubmitAsync(string id, string actorId = "worker")
    {
        var token = (await _tasks.ClaimTaskAsync(Key, id, actorId)).LeaseToken!;
        await _tasks.SubmitForReviewAsync(Key, id, token, "Done.");
        return token;
    }

    private Task<string> ApproveAsync(string id, string? token) =>
        TaskWorkflowTools.task_review(id, "lead", "accept", _tasks, TestHttpContext.ContextFor(Key), CancellationToken.None,
            projectLeaseToken: token);

    private async Task RefusedAsync(string id, string? token, string reason)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ApproveAsync(id, token));
        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Equal(TaskLeaseStates.AwaitingReview, (await GetAsync(id)).State);
    }

    private async Task<IReadOnlyList<WorkspaceInboxItem>> InboxAsync() => WorkspaceInbox.BuildItems(await _tasks.ListTasksAsync(Key));

    private async Task<AgentTask> GetAsync(string id) => (await _tasks.GetTaskAsync(Key, id))!;
}
