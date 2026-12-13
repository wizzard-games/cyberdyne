using System.Buffers.Binary;
using System.Text.Json;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Workflows;
using Cyberdyne.Workspaces;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorkspaceUiModelsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WorkspaceInbox_MergesOpenRequestsAndAwaitingReviewAndFilters()
    {
        var designAttachment = MakeAttachment("att-1", "task-design", "screen.png", "image/png", TaskAttachmentRoles.Design);
        var openRequest = new TaskInputRequest(
            "req-1",
            "task-open",
            "Which API version?",
            [new TaskInputField("ver", "Version", TaskInputFieldKinds.Choice, ["v1", "v2"])],
            [],
            HumanOnly: true,
            State: TaskInputRequestStates.Open,
            AskedBy: "agent-a",
            AgentKey: "coder",
            CreatedAt: BaseTime.AddMinutes(3));
        var answeredRequest = new TaskInputRequest(
            "req-2",
            "task-open",
            "Already answered",
            [new TaskInputField("ok", "OK", TaskInputFieldKinds.Bool, [])],
            [],
            HumanOnly: false,
            State: TaskInputRequestStates.Answered,
            AskedBy: "agent-a",
            AgentKey: "coder",
            CreatedAt: BaseTime.AddMinutes(10));

        var openTask = MakeTask("task-open", "Open task", TaskLeaseStates.InProgress, BaseTime.AddMinutes(1)) with
        {
            Requests = [openRequest, answeredRequest]
        };
        var designReviewTask = MakeTask(
            "task-design",
            "Design task",
            TaskLeaseStates.AwaitingReview,
            BaseTime.AddMinutes(5),
            review: new TaskReviewPacket("Ready for sign-off", null, null, [], null, null)) with
        {
            Attachments = [designAttachment]
        };
        var codeReviewTask = MakeTask(
            "task-code",
            "Code task",
            TaskLeaseStates.AwaitingReview,
            BaseTime.AddMinutes(2));

        var items = WorkspaceInbox.BuildItems([openTask, designReviewTask, codeReviewTask]);

        Assert.Equal(3, items.Count);
        // Sorted descending by CreatedAt: designReview (5m), openRequest (3m), codeReview (2m)
        Assert.Equal("rev:task-design", items[0].ItemId);
        Assert.Equal("signoff", items[0].Kind);
        Assert.Equal("Sign-off", items[0].TypeLabel);
        Assert.Equal("Ready for sign-off", items[0].Headline);

        Assert.Equal("req:req-1", items[1].ItemId);
        Assert.Equal("question", items[1].Kind);
        Assert.Equal("Question", items[1].TypeLabel);
        Assert.Equal("Which API version?", items[1].Headline);
        Assert.Equal("coder", items[1].AgentKey);

        Assert.Equal("rev:task-code", items[2].ItemId);
        Assert.Equal("review", items[2].Kind);
        Assert.Equal("Review", items[2].TypeLabel);
        Assert.Equal("Code task", items[2].Headline);

        Assert.Single(WorkspaceInbox.Filter(items, "question"));
        Assert.Equal(2, WorkspaceInbox.Filter(items, "review").Count);
        Assert.Equal(3, WorkspaceInbox.Filter(items, "").Count);
        Assert.Equal(3, WorkspaceInbox.Filter(items, null).Count);
    }

    [Fact]
    public void TaskSignOffRules_EvaluatesSignOffModeViewerOrderReviewEventsAndStateFormatting()
    {
        var assetImg = MakeAttachment("att-asset", "t1", "out.png", "image/png", TaskAttachmentRoles.Asset);
        var evidenceLog = MakeAttachment("att-log", "t1", "build.log", "text/plain", TaskAttachmentRoles.Evidence);
        var evidenceImg = MakeAttachment("att-ev", "t1", "ev.webp", "image/webp", TaskAttachmentRoles.Evidence);
        var designImg = MakeAttachment("att-des", "t1", "mock.png", "image/png", TaskAttachmentRoles.Design);

        var emptyPayload = JsonDocument.Parse("{}").RootElement.Clone();
        var events = new[]
        {
            new AgentTaskEvent(1, "task_create", "ui", null, "open", "open", emptyPayload, BaseTime),
            new AgentTaskEvent(2, "review_reject", "alice", null, "awaiting_review", "changes_requested", emptyPayload, BaseTime.AddMinutes(1)),
            new AgentTaskEvent(3, "review_accept", "bob", null, "awaiting_review", "approved", emptyPayload, BaseTime.AddMinutes(2))
        };

        var task = MakeTask("t1", "UI Task", TaskLeaseStates.AwaitingReview, BaseTime, events: events) with
        {
            Attachments = [assetImg, evidenceLog, evidenceImg, designImg]
        };

        Assert.True(TaskSignOffRules.HasDesigns(task));
        Assert.True(TaskSignOffRules.IsSignOffMode(task));
        Assert.False(TaskSignOffRules.IsSignOffMode(null));
        Assert.False(TaskSignOffRules.IsSignOffMode(task with { State = TaskLeaseStates.InProgress }));

        Assert.Single(TaskSignOffRules.AttachmentsInRole(task, TaskAttachmentRoles.Design));
        Assert.Equal(2, TaskSignOffRules.AttachmentsInRole(task, TaskAttachmentRoles.Evidence).Count);

        var viewerImages = TaskSignOffRules.ViewerImages(task);
        Assert.Equal(["att-des", "att-ev", "att-asset"], viewerImages.Select(a => a.AttachmentId).ToArray());
        Assert.Equal(0, TaskSignOffRules.ViewerIndex(task, designImg));
        Assert.Equal(1, TaskSignOffRules.ViewerIndex(task, evidenceImg));
        Assert.Equal(2, TaskSignOffRules.ViewerIndex(task, assetImg));
        Assert.Equal(-1, TaskSignOffRules.ViewerIndex(task, evidenceLog));

        var lastReview = TaskSignOffRules.LastReviewEvent(task);
        Assert.NotNull(lastReview);
        Assert.Equal(3, lastReview!.EventId);
        Assert.Equal("bob", lastReview.ActorId);

        Assert.Equal("awaiting review", TaskSignOffRules.FormatState(TaskLeaseStates.AwaitingReview));
        Assert.Equal("in progress", TaskSignOffRules.FormatState(TaskLeaseStates.InProgress));
        Assert.Equal("", TaskSignOffRules.FormatState(""));
    }

    [Fact]
    public void AssetsGallery_MatchesCountsAndOrdersSignOffGroupsFirst()
    {
        var tOlderSignOff = MakeTask("t-signoff", "Signoff", TaskLeaseStates.AwaitingReview, BaseTime.AddMinutes(1)) with
        {
            Attachments = [MakeAttachment("a1", "t-signoff", "d.png", "image/png", TaskAttachmentRoles.Design)]
        };
        var tNewerEvidence = MakeTask("t-ev", "Evidence", TaskLeaseStates.InProgress, BaseTime.AddMinutes(10)) with
        {
            Attachments =
            [
                MakeAttachment("a2", "t-ev", "e.png", "image/png", TaskAttachmentRoles.Evidence),
                MakeAttachment("a3", "t-ev", "out.zip", "application/zip", TaskAttachmentRoles.Asset)
            ]
        };
        var tNoAttachments = MakeTask("t-empty", "Empty", TaskLeaseStates.Open, BaseTime.AddMinutes(20));

        var allTasks = new[] { tNewerEvidence, tNoAttachments, tOlderSignOff };

        Assert.Equal(3, AssetsGallery.Count(allTasks, ""));
        Assert.Equal(1, AssetsGallery.Count(allTasks, TaskAttachmentRoles.Design));
        Assert.Equal(1, AssetsGallery.Count(allTasks, TaskAttachmentRoles.Evidence));
        Assert.Equal(1, AssetsGallery.Count(allTasks, TaskAttachmentRoles.Asset));
        Assert.Equal(1, AssetsGallery.Count(allTasks, AssetsGallery.SignOffFilter));

        var allGroups = AssetsGallery.BuildGroups(allTasks, "");
        Assert.Equal(["t-signoff", "t-ev"], allGroups.Select(t => t.TaskId).ToArray());

        var signOffGroups = AssetsGallery.BuildGroups(allTasks, AssetsGallery.SignOffFilter);
        Assert.Equal(["t-signoff"], signOffGroups.Select(t => t.TaskId).ToArray());

        Assert.True(AssetsGallery.Matches(tOlderSignOff, tOlderSignOff.Attachments[0], AssetsGallery.SignOffFilter));
        Assert.False(AssetsGallery.Matches(tNewerEvidence, tNewerEvidence.Attachments[0], AssetsGallery.SignOffFilter));
    }

    [Fact]
    public void DocumentExplorerTree_FiltersDocumentsAndBuildsHierarchicalRows()
    {
        var docs = new[]
        {
            new KnowledgeDocumentSummary("doc-1", "repo", "wiki/specs/design.md", "wiki", "Design Spec", "active"),
            new KnowledgeDocumentSummary("doc-2", "repo", "wiki/specs/api.md", "wiki", null, "draft"),
            new KnowledgeDocumentSummary("doc-3", "repo", ".cyberdyne/agents/coder.md", "agent", "Coder Agent", "active")
        };

        var wikiOnly = DocumentExplorerTree.FilterDocuments(docs, "wiki", null);
        Assert.Equal(2, wikiOnly.Count);

        var searched = DocumentExplorerTree.FilterDocuments(docs, null, "coder");
        Assert.Equal("doc-3", Assert.Single(searched).Id);

        var rows = DocumentExplorerTree.BuildRows(wikiOnly);
        // repo (depth 0, count 2) -> wiki (depth 1, count 2) -> specs (depth 2, count 2) -> api.md, Design Spec (depth 3)
        Assert.Equal(5, rows.Count);
        Assert.True(rows[0].IsFolder);
        Assert.Equal("repo", rows[0].Name);
        Assert.Equal(0, rows[0].Depth);
        Assert.Equal(2, rows[0].DocumentCount);

        Assert.True(rows[2].IsFolder);
        Assert.Equal("specs", rows[2].Name);
        Assert.Equal(2, rows[2].Depth);
        Assert.Equal(2, rows[2].DocumentCount);

        Assert.False(rows[3].IsFolder);
        Assert.Equal("api.md", rows[3].Name);
        Assert.Equal(3, rows[3].Depth);

        Assert.False(rows[4].IsFolder);
        Assert.Equal("Design Spec", rows[4].Name);
        Assert.Equal(3, rows[4].Depth);
    }

    [Fact]
    public async Task WorkspaceRollupService_UnifiesPerWorkspaceAndPortfolioRollups()
    {
        using var data = TestDataRoot.Create();
        var clock = new ManualTimeProvider(BaseTime);
        var store = data.CreateStore(clock);
        var taskStore = data.CreateTaskLeaseStore(clock);
        var service = new WorkspaceRollupService(store, taskStore);

        var ws1 = await store.CreateWorkspaceAsync("Alpha", "alpha", data.Root);
        var ws2 = await store.CreateWorkspaceAsync("Beta", "beta", data.Root);

        // ws1: 1 open, 1 in_progress with active lease + worktree, 1 awaiting_review
        await taskStore.CreateTaskAsync(ws1.Key, "Open task", "desc");

        var tActive = await taskStore.CreateTaskAsync(ws1.Key, "Active task", "desc");
        await taskStore.ClaimTaskAsync(ws1.Key, tActive.TaskId, actorId: "agent-1", worktreePath: @"C:\wt\a", branch: "feat/a");

        var tReview = await taskStore.CreateTaskAsync(ws1.Key, "Review task", "desc");
        var reviewClaim = await taskStore.ClaimTaskAsync(ws1.Key, tReview.TaskId, actorId: "agent-2");
        await taskStore.SubmitForReviewAsync(ws1.Key, tReview.TaskId, reviewClaim.LeaseToken!, "done", null, null, null);

        // ws2: 1 expired lease
        var tExpired = await taskStore.CreateTaskAsync(ws2.Key, "Expired task", "desc");
        await taskStore.ClaimTaskAsync(ws2.Key, tExpired.TaskId, actorId: "agent-3", ttlSeconds: 60);
        clock.Advance(TimeSpan.FromSeconds(120));

        Assert.Null(await service.GetWorkspaceRollupAsync("does-not-exist"));

        var alphaRollup = await service.GetWorkspaceRollupAsync(ws1.Key);
        Assert.NotNull(alphaRollup);
        Assert.Equal(3, alphaRollup!.Counts.TotalTasks);
        Assert.Equal(1, alphaRollup.Counts.OpenCount);
        Assert.Equal(1, alphaRollup.Counts.InProgressCount);
        Assert.Equal(1, alphaRollup.Counts.AwaitingReviewCount);
        Assert.Equal(1, alphaRollup.Counts.WorktreeCount);

        var portfolio = await service.GetPortfolioRollupAsync();
        Assert.Equal(2, portfolio.Workspaces.Count);
        Assert.Equal(1, portfolio.TotalOpenCount);
        Assert.Equal(2, portfolio.TotalInProgressCount);
        Assert.Equal(1, portfolio.TotalAwaitingReviewCount);
        Assert.Equal(1, portfolio.TotalWorktreeCount);
        // Attention ordering: awaiting_review first, then expired lease
        Assert.Equal(2, portfolio.AttentionTasks.Count);
        Assert.Equal(tReview.TaskId, portfolio.AttentionTasks[0].Task.TaskId);
        Assert.Equal(tExpired.TaskId, portfolio.AttentionTasks[1].Task.TaskId);
    }

    [Fact]
    public void IcoFrameSelector_SelectsBestFrameCrossPlatformAndReadsEmbeddedFavicon()
    {
        var syntheticIco = BuildSyntheticIco(
            (width: 16, payload: [0x89, (byte)'P', (byte)'N', (byte)'G', 16]),
            (width: 32, payload: [0x89, (byte)'P', (byte)'N', (byte)'G', 32]),
            (width: 256, payload: [0x89, (byte)'P', (byte)'N', (byte)'G', 0]));

        var exact16 = IcoFrameSelector.SelectBestPngFrame(syntheticIco, 16);
        Assert.Equal(16, exact16[^1]);

        var preferSmallestLarger = IcoFrameSelector.SelectBestPngFrame(syntheticIco, 24);
        Assert.Equal(32, preferSmallestLarger[^1]);

        var exact256 = IcoFrameSelector.SelectBestPngFrame(syntheticIco, 256);
        Assert.Equal(0, exact256[^1]);

        Assert.True(IcoFrameSelector.SelectBestPngFrame([], 16).IsEmpty);
        Assert.True(IcoFrameSelector.SelectBestPngFrame([0, 0, 1, 0], 16).IsEmpty);

        var embedded = IcoFrameSelector.ReadEmbeddedFaviconBytes();
        Assert.NotNull(embedded);
        var realFrame = IcoFrameSelector.SelectBestPngFrame(embedded!, 32);
        Assert.True(realFrame.Length > 8);
        Assert.Equal((byte)0x89, realFrame[0]);
        Assert.Equal((byte)'P', realFrame[1]);
        Assert.Equal((byte)'N', realFrame[2]);
        Assert.Equal((byte)'G', realFrame[3]);
    }

    [Fact]
    public void TrayMenuModel_BuildsMenuStructureAndConditionalFolderAction()
    {
        var snapshot = new TrayStatusSnapshot(
            WorkspaceCount: 2,
            ActiveLeaseCount: 1,
            AwaitingReviewCount: 2,
            OpenInputRequestCount: 3,
            InFlightMcpCalls: 0,
            McpCallsLastMinute: 5,
            Workspaces:
            [
                new TrayWorkspaceItem("alpha", "Alpha", @"C:\repos\alpha", "https://localhost:9003/workspaces/alpha", "https://localhost:9003/workspaces/alpha/mcp"),
                new TrayWorkspaceItem("beta", "Beta", @"C:\missing\beta", "https://localhost:9003/workspaces/beta", "https://localhost:9003/workspaces/beta/mcp")
            ]);

        var model = TrayMenuModel.Build(
            snapshot,
            autoStartEnabled: true,
            directoryExists: path => path == @"C:\repos\alpha");

        Assert.Equal("Active: 1 · Review: 2 · Inbox: 3 · MCP/m: 5", model.Items[0].Label);
        Assert.False(model.Items[0].IsEnabled);

        var wsMenu = model.Items.Single(i => i.Label == "Workspaces");
        Assert.True(wsMenu.IsSubMenu);
        Assert.Equal(2, wsMenu.Children!.Count);

        var alphaChildren = wsMenu.Children[0].Children!;
        Assert.Equal(3, alphaChildren.Count);
        Assert.Equal(TrayMenuActionKind.OpenWorkspaceFolder, alphaChildren[2].Action!.Kind);

        var betaChildren = wsMenu.Children[1].Children!;
        Assert.Equal(2, betaChildren.Count);

        var autoStart = model.Items.Single(i => i.Action?.Kind == TrayMenuActionKind.ToggleAutoStart);
        Assert.True(autoStart.IsChecked);

        Assert.Equal(TrayMenuActionKind.Quit, model.Items[^1].Action!.Kind);
    }

    [Fact]
    public void WebArgsPlanner_AddsUrlsOnlyWhenNotConfigured()
    {
        var endpoints = new CyberdyneEndpointOptions("https://localhost:9003");

        var defaultArgs = WebArgsPlanner.PlanWebArgs(
            TrayCommandOptions.Parse(["tray"]).ForwardedArgs,
            endpoints,
            aspNetCoreUrls: null);
        Assert.Equal<string>(["--urls", "https://localhost:9003"], defaultArgs);

        var withEnvVar = WebArgsPlanner.PlanWebArgs(
            TrayCommandOptions.Parse(["tray"]).ForwardedArgs,
            endpoints,
            aspNetCoreUrls: "https://localhost:5001");
        Assert.Empty(withEnvVar);

        var withExplicitArg = WebArgsPlanner.PlanWebArgs(
            TrayCommandOptions.Parse(["tray", "--urls=https://localhost:7777"]).ForwardedArgs,
            endpoints,
            aspNetCoreUrls: null);
        Assert.Equal<string>(["--urls=https://localhost:7777"], withExplicitArg);
    }

    [Fact]
    public void WebArgsPlanner_UsesDefaultBaseUrlForBareRun()
    {
        var webArgs = WebArgsPlanner.PlanWebArgs(
            ["--no-tray"],
            new CyberdyneEndpointOptions(null),
            aspNetCoreUrls: null);

        Assert.Equal<string>(["--no-tray", "--urls", CyberdyneEndpointOptions.DefaultBaseUrl], webArgs);
    }

    [Fact]
    public void EndpointOptions_BuildsWorkspaceUiUrl()
    {
        var options = new CyberdyneEndpointOptions("https://localhost:9003");

        Assert.Equal(
            "https://localhost:9003/workspaces/my-ws",
            options.GetWorkspaceUiUrl("my-ws"));
        Assert.Equal(
            "https://localhost:9003/workspaces/my-ws?tab=tasks",
            options.GetWorkspaceUiUrl("my-ws", "tasks"));

        Assert.Throws<ArgumentException>(() => options.GetWorkspaceUiUrl(""));
    }

    private static AgentTask MakeTask(
        string taskId,
        string title,
        string state,
        DateTimeOffset updatedAt,
        TaskReviewPacket? review = null,
        IReadOnlyList<AgentTaskEvent>? events = null) =>
        new(
            WorkspaceKey: "ws",
            TaskId: taskId,
            Title: title,
            Description: "",
            State: state,
            Priority: 0,
            RequiredAgentKey: null,
            Lease: null,
            Worktree: null,
            Review: review,
            CreatedAt: BaseTime,
            UpdatedAt: updatedAt,
            Events: events ?? []);

    private static TaskAttachment MakeAttachment(
        string id,
        string taskId,
        string fileName,
        string contentType,
        string role) =>
        new(id, taskId, fileName, contentType, 128, "sha", null, "agent", BaseTime, role);

    private static byte[] BuildSyntheticIco(params (int width, byte[] payload)[] frames)
    {
        var headerAndDirSize = 6 + frames.Length * 16;
        var totalSize = headerAndDirSize + frames.Sum(f => f.payload.Length);
        var buffer = new byte[totalSize];
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2, 2), 1); // ICO type
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), (ushort)frames.Length);

        var offset = headerAndDirSize;
        for (var i = 0; i < frames.Length; i++)
        {
            var (width, payload) = frames[i];
            var entry = buffer.AsSpan(6 + i * 16, 16);
            entry[0] = width == 256 ? (byte)0 : (byte)width;
            entry[1] = entry[0];
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(8, 4), (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(12, 4), (uint)offset);
            payload.CopyTo(buffer, offset);
            offset += payload.Length;
        }

        return buffer;
    }
}
