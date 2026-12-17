using System.Reflection;
using System.Text;
using System.Text.Json;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class McpTests
{
    [Fact]
    public async Task WorkspacePlanResource_IsMarkdown()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        File.WriteAllText(Path.Combine(sourceRoot, "PLAN.md"),
            """
            ---
            id: cyberdyne.plan
            type: wiki
            title: Cyberdyne Dogfooding Plan
            ---
            # Cyberdyne Dogfooding Plan

            Test the active plan resource.
            """);
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);

        var resource = await WorkspaceResources.Plan(store, TestHttpContext.ContextFor("example-project"), CancellationToken.None);

        Assert.Equal("cyberdyne://workspace/plan", resource.Uri);
        Assert.Equal("text/markdown", resource.MimeType);
        Assert.Contains("# Cyberdyne Dogfooding Plan", resource.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceTodoResource_IsMarkdown()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        File.WriteAllText(Path.Combine(sourceRoot, "TODO.md"),
            """
            ---
            id: cyberdyne.todo
            type: wiki
            title: Cyberdyne TODO
            ---
            # Cyberdyne TODO

            Test the dogfood resource.
            """);
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);

        var resource = await WorkspaceResources.Todo(store, TestHttpContext.ContextFor("example-project"), CancellationToken.None);

        Assert.Equal("cyberdyne://knowledge/todo", resource.Uri);
        Assert.Equal("text/markdown", resource.MimeType);
        Assert.Contains("# Cyberdyne TODO", resource.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlanAndTodoResources_PreferTheCyberdyneFolderOverTheLibraryRoot()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, ".cyberdyne"));
        foreach (var name in new[] { "PLAN.md", "TODO.md" })
        {
            File.WriteAllText(Path.Combine(sourceRoot, name), "# Old");
            File.WriteAllText(Path.Combine(sourceRoot, ".cyberdyne", name), $"# New {name}");
        }

        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);
        var context = TestHttpContext.ContextFor("example-project");

        Assert.Equal("# New PLAN.md", (await WorkspaceResources.Plan(store, context, CancellationToken.None)).Text);
        Assert.Equal("# New TODO.md", (await WorkspaceResources.Todo(store, context, CancellationToken.None)).Text);
    }

    [Fact]
    public async Task WorkspaceIndex_AdvertisesPrunedCanonicalResources()
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateStore();
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        await store.CreateWorkspaceAsync("Example Project", "example-project", null);

        var json = await WorkspaceTools.workspace_index(store, knowledgeIndex, TestHttpContext.ContextFor("example-project"), CancellationToken.None);
        using var document = JsonDocument.Parse(json);
        var resources = document.RootElement
            .GetProperty("resources")
            .EnumerateArray()
            .Select(resource => resource.GetString())
            .ToArray();

        Assert.Contains("cyberdyne://workspace", resources);
        Assert.Contains("cyberdyne://workspace/plan", resources);
        Assert.Contains("cyberdyne://knowledge/index", resources);
        Assert.Contains("cyberdyne://knowledge/todo", resources);
        Assert.DoesNotContain("cyberdyne://workspace/summary", resources);
        Assert.DoesNotContain("cyberdyne://knowledge/libraries", resources);
        Assert.DoesNotContain("cyberdyne://tasks", resources);
        Assert.DoesNotContain("cyberdyne://worktrees", resources);
    }

    [Fact]
    public async Task WorkspaceIndex_IncludesOnboardingGuidance()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, ".cyberdyne"));
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, ".cyberdyne", "index.md"),
            """
            ---
            intro: Call workspace_index before loading context.
            resources:
              - cyberdyne://workspace
            ---
            Short profile body.
            """);
        var store = temp.CreateStore();
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);

        var json = await WorkspaceTools.workspace_index(store, knowledgeIndex, TestHttpContext.ContextFor("example-project"), CancellationToken.None);
        using var document = JsonDocument.Parse(json);
        var onboarding = document.RootElement.GetProperty("onboarding");

        Assert.Equal("Call workspace_index before loading context.", onboarding.GetProperty("intro").GetString());
        Assert.Equal("Short profile body.", onboarding.GetProperty("guidance").GetString());
        Assert.False(onboarding.TryGetProperty("resources", out _));
        Assert.False(onboarding.TryGetProperty("context", out _));
        var resources = document.RootElement.GetProperty("resources").EnumerateArray().Select(resource => resource.GetString()).ToArray();
        Assert.Equal(1, resources.Count(resource => resource == "cyberdyne://workspace"));
    }

    [Fact]
    public async Task WorkspaceIndex_SizeDoesNotGrowWithDocuments()
    {
        static async Task<(string Json, JsonElement Root)> IndexForAsync(int documentCount, int brokenLinkCount)
        {
            using var temp = TestDataRoot.Create();
            var sourceRoot = temp.CreateKnowledgeRoot();
            Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
            for (var i = 0; i < documentCount; i++)
            {
                var link = i < brokenLinkCount ? $"See [missing](/wiki/missing-{i}.md)." : "";
                await File.WriteAllTextAsync(Path.Combine(sourceRoot, "wiki", $"page-{i:000}.md"),
                    $"""
                    ---
                    type: wiki
                    title: Page {i}
                    status: active
                    ---
                    # Page {i}

                    {link}
                    """);
            }

            var store = temp.CreateStore();
            await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);
            var json = await WorkspaceTools.workspace_index(store, temp.CreateKnowledgeIndex(), TestHttpContext.ContextFor("example-project"), CancellationToken.None);
            using var doc = JsonDocument.Parse(json);
            return (json, doc.RootElement.Clone());
        }

        var (smallJson, small) = await IndexForAsync(documentCount: 3, brokenLinkCount: 0);
        var (largeJson, large) = await IndexForAsync(documentCount: 120, brokenLinkCount: 40);

        var knowledge = large.GetProperty("knowledge");
        Assert.Equal(120, knowledge.GetProperty("documentCount").GetInt32());
        Assert.Equal(120, knowledge.GetProperty("kinds").GetProperty("wiki").GetInt32());
        Assert.Equal(120, knowledge.GetProperty("statuses").GetProperty("active").GetInt32());
        Assert.False(knowledge.TryGetProperty("documents", out _));
        Assert.False(knowledge.TryGetProperty("queryViews", out _));

        var diagnostics = knowledge.GetProperty("diagnostics");
        Assert.Equal(40, diagnostics.GetProperty("warning").GetInt32());
        var preview = diagnostics.GetProperty("preview").EnumerateArray().ToArray();
        Assert.Equal(WorkspaceIndexPayload.DiagnosticLimit, preview.Length);
        Assert.All(preview, diagnostic => Assert.NotEqual("info", diagnostic.GetProperty("severity").GetString()));
        Assert.Equal(0, small.GetProperty("knowledge").GetProperty("diagnostics").GetProperty("preview").GetArrayLength());

        Assert.True(largeJson.Length - smallJson.Length < 1500, $"workspace_index grew {largeJson.Length - smallJson.Length} chars for 117 more documents");
        Assert.True(largeJson.Length < 4000, $"workspace_index is {largeJson.Length} chars");
    }

    [Fact]
    public async Task WorkspaceSkillsService_PackagesIndexedSkillDirectoriesForMcpSkills()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        var skillRoot = Path.Combine(sourceRoot, "skills", "csharp-refactor");
        Directory.CreateDirectory(skillRoot);
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "SKILL.md"),
            """
            ---
            name: csharp-refactor
            description: Helps with focused C# refactoring in dotnet projects.
            ---
            # C# Refactor

            Apply small, safe refactors.
            """);
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "checklist.md"), "Run tests after each edit.");

        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);
        var service = new WorkspaceSkillsService(temp.CreateKnowledgeIndex());

        var packages = await service.LoadPackagesAsync(workspace);
        var package = Assert.Single(packages, p => p.Skill.ProtocolSkill?.Name == "csharp-refactor");
        Assert.Contains("csharp-refactor/SKILL.md", package.Skill.ProtocolSkill?.Uri ?? "", StringComparison.Ordinal);
        Assert.Equal(2, package.Resources.Count);

        // The kb defines no `cyberdyne` skill, so the built-in default is served.
        var entry = Assert.Single(packages, p => p.Skill.ProtocolSkill?.Name == "cyberdyne");
        Assert.Equal("skill://cyberdyne/SKILL.md", entry.Skill.ProtocolSkill?.Uri);

        var summaries = await service.ListSkillSummariesAsync(workspace);
        var summary = Assert.Single(summaries);
        Assert.Equal("csharp-refactor", summary.Name);
        Assert.Equal("skill://csharp-refactor/SKILL.md", summary.SkillUri);
    }

    [Fact]
    public async Task WorkspaceSkillsService_KbCyberdyneSkillReplacesTheDefault()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        var skillRoot = Path.Combine(sourceRoot, "skills", "cyberdyne");
        Directory.CreateDirectory(skillRoot);
        await File.WriteAllTextAsync(Path.Combine(skillRoot, "SKILL.md"),
            """
            ---
            name: cyberdyne
            description: Workspace entry skill.
            ---
            # Cyberdyne
            """);

        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Example Project", "example-project", sourceRoot);
        var service = new WorkspaceSkillsService(temp.CreateKnowledgeIndex());

        var packages = await service.LoadPackagesAsync(workspace);
        var entry = Assert.Single(packages, p => p.Skill.ProtocolSkill?.Name == "cyberdyne");
        Assert.Equal("Workspace entry skill.", entry.Skill.ProtocolSkill?.Description);
    }

    [Fact]
    public async Task WorkspaceIndex_AdvertisesAllCanonicalAgentVisibleTools()
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateStore();
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        await store.CreateWorkspaceAsync("Example Project", "example-project", null);

        var json = await WorkspaceTools.workspace_index(store, knowledgeIndex, TestHttpContext.ContextFor("example-project"), CancellationToken.None);
        using var document = JsonDocument.Parse(json);
        var tools = document.RootElement
            .GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetString()!)
            .ToArray();

        Assert.Equal(McpCatalog.AllToolNames, tools);
        Assert.Contains("workspace_index", tools);
        Assert.Contains("knowledge_validate", tools);
        Assert.Contains("knowledge_write", tools);
        Assert.Contains("knowledge_patch", tools);
        Assert.Contains("knowledge_delete", tools);
        Assert.Contains("knowledge_suggest", tools);
        Assert.Contains("task_review", tools);
        Assert.Contains("task_ask", tools);
        Assert.Contains("task_answer", tools);
        Assert.Contains("task_wait", tools);
        Assert.Contains("cyberdyne_tasks_ui", tools);
        Assert.Contains("cyberdyne_assets_ui", tools);
        Assert.DoesNotContain("tool_search", tools);
        Assert.DoesNotContain("tool_load", tools);
        Assert.DoesNotContain("worktree_list", tools);
        Assert.DoesNotContain("task_review_accept", tools);
        Assert.DoesNotContain("task_review_reject", tools);
        Assert.DoesNotContain("ui_task_action", tools);
        Assert.DoesNotContain("ui_task_answer", tools);
        Assert.DoesNotContain("ui_asset_get", tools);
    }

    [Fact]
    public async Task TaskAttachmentAdd_ValidatesSourcePathAgainstWorkspaceAndLinkedWorktrees()
    {
        using var temp = TestDataRoot.Create();
        var mainRepo = Path.Combine(temp.Root, "main-repo");
        var mainGit = Path.Combine(mainRepo, ".git");
        var wtGitDir = Path.Combine(mainGit, "worktrees", "wt-ui");
        var wtPath = Path.Combine(temp.Root, "wt-ui");
        Directory.CreateDirectory(Path.Combine(mainGit, "refs", "heads"));
        Directory.CreateDirectory(wtGitDir);
        Directory.CreateDirectory(wtPath);
        File.WriteAllText(Path.Combine(mainGit, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(wtGitDir, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(wtGitDir, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(wtGitDir, "gitdir"), Path.Combine(wtPath, ".git").Replace('\\', '/') + "\n");
        File.WriteAllText(Path.Combine(wtPath, ".git"), $"gitdir: {wtGitDir}\n");

        var fakePath = Path.Combine(temp.Root, "fake-wt");
        Directory.CreateDirectory(fakePath);
        File.WriteAllText(Path.Combine(fakePath, ".git"), $"gitdir: {wtGitDir}\n");

        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Example Project", "example-project", mainRepo);
        var tasks = temp.CreateTaskLeaseStore();
        var task = await tasks.CreateTaskAsync("example-project", "Attach proof", "");
        var context = TestHttpContext.ContextFor("example-project");

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2 };
        var outsidePath = Path.Combine(temp.Root, "secret.png");
        var insideWorkspacePath = Path.Combine(mainRepo, "inside.png");
        var insideWorktreePath = Path.Combine(wtPath, "worktree.png");
        await File.WriteAllBytesAsync(outsidePath, png);
        await File.WriteAllBytesAsync(insideWorkspacePath, png);
        await File.WriteAllBytesAsync(insideWorktreePath, png);

        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, store, context, CancellationToken.None, sourcePath: outsidePath));

        var workspaceJson = await TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, store, context, CancellationToken.None, sourcePath: insideWorkspacePath);
        Assert.Contains("inside.png", workspaceJson, StringComparison.Ordinal);

        var worktreeJson = await TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, store, context, CancellationToken.None, sourcePath: insideWorktreePath);
        Assert.Contains("worktree.png", worktreeJson, StringComparison.Ordinal);

        var fakeWorktreeFile = Path.Combine(fakePath, "secret.png");
        await File.WriteAllBytesAsync(fakeWorktreeFile, png);
        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, store, context, CancellationToken.None, sourcePath: fakeWorktreeFile));

        var linkPath = Path.Combine(mainRepo, "link.png");
        try
        {
            File.CreateSymbolicLink(linkPath, outsidePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        await Assert.ThrowsAsync<ArgumentException>(() => TaskWorkflowTools.task_attachment_add(
            task.TaskId, tasks, store, context, CancellationToken.None, sourcePath: linkPath));
    }

    [Fact]
    public async Task TaskAttachmentGet_SkipsInlineReadWhenOversized()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        var context = TestHttpContext.ContextFor("cyberdyne");
        var task = await tasks.CreateTaskAsync("cyberdyne", "Large log", "");

        var oversized = new byte[McpAppAssets.InlinePreviewMaxBytes + 16];
        Array.Fill(oversized, (byte)'a');
        using var stream = new MemoryStream(oversized);
        var att = await tasks.AddAttachmentAsync("cyberdyne", task.TaskId, "large.txt", stream, "text/plain");

        var result = await TaskWorkflowTools.task_attachment_get(task.TaskId, att.AttachmentId, tasks, context, CancellationToken.None);
        Assert.Single(result.Content);
        Assert.True(result.StructuredContent!.Value.GetProperty("asset").GetProperty("needsFetch").GetBoolean());
    }

    [Fact]
    public async Task McpUiViewsAndActions_ServeHtmlBundlesStructuredPayloadsAndAppOnlyActions()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        var context = TestHttpContext.ContextFor("cyberdyne");

        var taskHtml = WorkspaceResources.TaskApp();
        Assert.Equal(McpAppAssets.TaskAppUri, taskHtml.Uri);
        Assert.Equal(McpAppAssets.MimeType, taskHtml.MimeType);
        Assert.Contains("<!doctype html>", taskHtml.Text, StringComparison.Ordinal);
        Assert.Contains("<script>", taskHtml.Text, StringComparison.Ordinal);

        var assetHtml = WorkspaceResources.AssetApp();
        Assert.Equal(McpAppAssets.AssetAppUri, assetHtml.Uri);
        Assert.Equal(McpAppAssets.MimeType, assetHtml.MimeType);
        Assert.Contains("<!doctype html>", assetHtml.Text, StringComparison.Ordinal);
        Assert.Contains("<script>", assetHtml.Text, StringComparison.Ordinal);

        var taskGetUi = typeof(TaskWorkflowTools).GetMethod(nameof(TaskWorkflowTools.task_get))!
            .GetCustomAttribute<McpAppUiAttribute>();
        Assert.Equal(McpAppAssets.TaskAppUri, taskGetUi?.ResourceUri);

        var taskListUi = typeof(TaskWorkflowTools).GetMethod(nameof(TaskWorkflowTools.task_list))!
            .GetCustomAttribute<McpAppUiAttribute>();
        Assert.Equal(McpAppAssets.TaskAppUri, taskListUi?.ResourceUri);

        var attGetUi = typeof(TaskWorkflowTools).GetMethod(nameof(TaskWorkflowTools.task_attachment_get))!
            .GetCustomAttribute<McpAppUiAttribute>();
        Assert.Equal(McpAppAssets.AssetAppUri, attGetUi?.ResourceUri);

        var tasksUiMeta = typeof(McpAppUiTools).GetMethod(nameof(McpAppUiTools.cyberdyne_tasks_ui))!
            .GetCustomAttributes<McpMetaAttribute>().ToArray();
        Assert.Contains(tasksUiMeta, m => m.Name == "com.google.antigravity/ui" && (m.JsonValue ?? "").Contains("aux_pane") && (m.JsonValue ?? "").Contains("global"));

        var assetsUiMeta = typeof(McpAppUiTools).GetMethod(nameof(McpAppUiTools.cyberdyne_assets_ui))!
            .GetCustomAttributes<McpMetaAttribute>().ToArray();
        Assert.Contains(assetsUiMeta, m => m.Name == "com.google.antigravity/ui" && (m.JsonValue ?? "").Contains("aux_pane") && (m.JsonValue ?? "").Contains("global"));

        var appOnlyUi = typeof(McpAppUiTools).GetMethod(nameof(McpAppUiTools.ui_task_answer))!
            .GetCustomAttribute<McpAppUiAttribute>();
        Assert.NotNull(appOnlyUi?.Visibility);
        Assert.Contains(McpUiToolVisibility.App, appOnlyUi!.Visibility!);

        var task = await tasks.CreateTaskAsync("cyberdyne", "Ship MCP UI", "Interactive task & asset cards", priority: 5);
        var claimed = await tasks.ClaimTaskAsync("cyberdyne", task.TaskId, "agent-1");
        var req = await tasks.CreateInputRequestAsync(
            "cyberdyne",
            task.TaskId,
            claimed.LeaseToken!,
            "Approve layout?",
            [new TaskInputField("decision", "Decision", "choice", ["Yes", "No"])],
            attachmentIds: null,
            humanOnly: true);

        using var textStream = new MemoryStream(Encoding.UTF8.GetBytes("diff --git a/a b/b\n+added line\n"));
        var att = await tasks.AddAttachmentAsync("cyberdyne", task.TaskId, "preview.diff", textStream, "text/x-diff", "UI diff", "agent-1", TaskAttachmentRoles.Asset);

        var boardResult = await McpAppUiTools.cyberdyne_tasks_ui(tasks, context, CancellationToken.None);
        Assert.Equal("board", boardResult.StructuredContent!.Value.GetProperty("mode").GetString());
        Assert.Equal(task.TaskId, boardResult.StructuredContent.Value.GetProperty("task").GetProperty("taskId").GetString());

        var galleryResult = await McpAppUiTools.cyberdyne_assets_ui(tasks, context, CancellationToken.None);
        Assert.Equal("gallery", galleryResult.StructuredContent!.Value.GetProperty("mode").GetString());
        Assert.Equal(att.AttachmentId, galleryResult.StructuredContent.Value.GetProperty("asset").GetProperty("attachment").GetProperty("attachmentId").GetString());

        var answered = await McpAppUiTools.ui_task_answer(
            task.TaskId,
            req.RequestId,
            new Dictionary<string, string> { ["decision"] = "Yes" },
            tasks,
            context,
            CancellationToken.None);
        Assert.Equal(0, answered.StructuredContent!.Value.GetProperty("task").GetProperty("openRequestCount").GetInt32());

        await tasks.SubmitForReviewAsync("cyberdyne", task.TaskId, claimed.LeaseToken!, "Ready for sign-off");
        var approved = await McpAppUiTools.ui_task_action(task.TaskId, "approve", tasks, context, CancellationToken.None, note: "Looks great");
        Assert.Equal(TaskLeaseStates.Approved, approved.StructuredContent!.Value.GetProperty("task").GetProperty("state").GetString());

        var completed = await McpAppUiTools.ui_task_action(task.TaskId, "complete", tasks, context, CancellationToken.None, mergeCommit: "abc123");
        Assert.Equal(TaskLeaseStates.Completed, completed.StructuredContent!.Value.GetProperty("task").GetProperty("state").GetString());

        var assetResult = await McpAppUiTools.ui_asset_get(task.TaskId, att.AttachmentId, tasks, context, CancellationToken.None);
        Assert.Contains("+added line", assetResult.StructuredContent!.Value.GetProperty("asset").GetProperty("previewText").GetString()!, StringComparison.Ordinal);
        Assert.Equal(TaskLeaseStates.Completed, assetResult.StructuredContent.Value.GetProperty("asset").GetProperty("task").GetProperty("state").GetString());
    }

    [Fact]
    public async Task ResourceChangeNotifier_PublishesTaskUpdatesScopedByWorkspace()
    {
        Assert.True(ResourceChangeNotifier.IsSupportedResourceUri("cyberdyne://tasks"));
        Assert.True(ResourceChangeNotifier.IsSupportedResourceUri("cyberdyne://tasks/task-123"));
        Assert.False(ResourceChangeNotifier.IsSupportedResourceUri("cyberdyne://tasks/"));
        Assert.False(ResourceChangeNotifier.IsSupportedResourceUri("cyberdyne://tasks/task-123/extra"));
        Assert.False(ResourceChangeNotifier.IsSupportedResourceUri("cyberdyne://workspace"));
        Assert.True(ResourceChangeNotifier.IsSupportedResourceUri("skill://csharp-refactor/SKILL.md"));
        Assert.False(ResourceChangeNotifier.IsSupportedResourceUri("skill://"));

        using var temp = TestDataRoot.Create();
        var notifier = new ResourceChangeNotifier();
        var tasks = new TaskLeaseStore(new CyberdyneStorageOptions(temp.Root), TimeProvider.System, notifier);
        using var board = notifier.Subscribe("cyberdyne", [ResourceChangeNotifier.TasksBoardUri]);
        var task = await tasks.CreateTaskAsync("cyberdyne", "Push test", "");
        Assert.True(board.Reader.TryRead(out var created) && created.TaskCreated);
        var detailUri = ResourceChangeNotifier.TaskUri(task.TaskId);

        using var sub = notifier.Subscribe("cyberdyne", [detailUri, ResourceChangeNotifier.TasksBoardUri]);
        using var otherWorkspaceSub = notifier.Subscribe("other", [detailUri, ResourceChangeNotifier.TasksBoardUri]);
        using var everyWorkspace = notifier.SubscribeToAllTasks();

        var claimed = await tasks.ClaimTaskAsync("cyberdyne", task.TaskId, "agent-1");
        Assert.True(board.Reader.TryRead(out var updated) && !updated.TaskCreated);
        Assert.Equal(new ResourceChange(detailUri), await sub.Reader.ReadAsync());
        Assert.Equal(new ResourceChange(ResourceChangeNotifier.TasksBoardUri), await sub.Reader.ReadAsync());
        Assert.False(otherWorkspaceSub.Reader.TryRead(out _));
        Assert.Equal(new ResourceChange(ResourceChangeNotifier.TasksBoardUri), await everyWorkspace.Reader.ReadAsync());
        Assert.False(everyWorkspace.Reader.TryRead(out _));

        await tasks.SubmitForReviewAsync("cyberdyne", task.TaskId, claimed.LeaseToken!, "Ready");
        await tasks.ReviewTaskAsync("cyberdyne", task.TaskId, "ui-reviewer", accept: true, "Ship it");

        var received = new List<string?>();
        while (sub.Reader.TryRead(out var change))
        {
            received.Add(change.Uri);
        }

        Assert.Contains(detailUri, received);
        Assert.Contains(ResourceChangeNotifier.TasksBoardUri, received);
    }

    [Fact]
    public async Task TasksUiPayloadCarriesTheWebBaseUrlTheClientUsed()
    {
        using var temp = TestDataRoot.Create();
        var tasks = temp.CreateTaskLeaseStore();
        await tasks.CreateTaskAsync("cyberdyne", "Open me", "Linked from the MCP App view", priority: 0);
        var http = TestHttpContext.RouteContext("cyberdyne");
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost", 9003);
        var context = new McpWorkspaceContext(new FixedHttpContextAccessor(http));

        var board = await McpAppUiTools.cyberdyne_tasks_ui(tasks, context, CancellationToken.None);

        Assert.Equal("http://localhost:9003", board.StructuredContent!.Value.GetProperty("webBaseUrl").GetString());
    }
}
