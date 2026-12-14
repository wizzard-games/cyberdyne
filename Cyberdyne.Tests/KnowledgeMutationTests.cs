using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class KnowledgeMutationTests
{
    private const string ValidDoc =
        """
        ---
        type: wiki
        title: Guide
        status: active
        ---
        # Guide

        First paragraph.

        Second paragraph.
        """;

    [Fact]
    public void PatchEngine_AppliesTargetedEditsAndPreservesCrlf()
    {
        var original = "---\r\ntype: wiki\r\ntitle: Guide\r\n---\r\n# Guide\r\n\r\nOld line.\r\n";
        var result = KnowledgePatchEngine.Apply(
            original,
            [new KnowledgePatchEdit("Old line.", "New line.")]);

        Assert.True(result.Applied);
        Assert.Contains("New line.\r\n", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("Old line.", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void PatchEngine_RejectsMissingOrAmbiguousOldText()
    {
        var missing = KnowledgePatchEngine.Apply(ValidDoc, [new KnowledgePatchEdit("Not here", "Replacement")]);
        Assert.False(missing.Applied);
        Assert.Contains("not found", missing.Error, StringComparison.OrdinalIgnoreCase);

        var ambiguous = KnowledgePatchEngine.Apply(ValidDoc, [new KnowledgePatchEdit("paragraph.", "section.")]);
        Assert.False(ambiguous.Applied);
        Assert.Contains("matched 2 times", ambiguous.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteRequiresCurrentContentWhenHashProvided()
    {
        using var temp = TestDataRoot.Create();
        var workspace = await temp.CreateStore().CreateWorkspaceAsync("Example", "example", temp.CreateKnowledgeRoot());
        var mutations = new KnowledgeMutationService(temp.CreateKnowledgeIndex());
        const string path = "wiki/delete.md";
        var first = await mutations.WriteAsync(workspace, "workspace", path, ValidDoc);
        var second = await mutations.WriteAsync(workspace, "workspace", path, ValidDoc + "\nNew edit.");
        Assert.True(first.Applied && second.Applied);
        Assert.False((await mutations.DeleteAsync(workspace, "workspace", path, expectedHash: first.ContentHash)).Applied);
        Assert.True((await mutations.DeleteAsync(workspace, "workspace", path, expectedHash: second.ContentHash)).Applied);
    }

    [Fact]
    public void PatchEngine_BuildDiffProducesHunksForModifyCreateAndDelete()
    {
        var modified = ValidDoc.Replace("First paragraph.", "Updated paragraph.", StringComparison.Ordinal);
        var modifyHunks = KnowledgePatchEngine.BuildDiff(ValidDoc, modified);
        var hunk = Assert.Single(modifyHunks);
        Assert.Contains(hunk.Lines, l => l.Kind == "remove" && l.Text == "First paragraph.");
        Assert.Contains(hunk.Lines, l => l.Kind == "add" && l.Text == "Updated paragraph.");

        var createHunks = KnowledgePatchEngine.BuildDiff(null, "# Hello\nWorld");
        Assert.Single(createHunks);
        Assert.All(createHunks[0].Lines, l => Assert.Equal("add", l.Kind));

        var deleteHunks = KnowledgePatchEngine.BuildDiff("# Hello\nWorld", null);
        Assert.Single(deleteHunks);
        Assert.All(deleteHunks[0].Lines, l => Assert.Equal("remove", l.Kind));
    }

    [Fact]
    public async Task KnowledgeTools_WritePatchDelete_WorkAcrossWorkspaceAndGlobalRoots()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var globalRoot = Path.Combine(temp.Root, "global");
        Directory.CreateDirectory(globalRoot);

        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Example", "example", projectRoot);
        var index = temp.CreateKnowledgeIndex();
        var mutations = temp.CreateKnowledgeMutations(index);
        var ctx = TestHttpContext.ContextFor("example");

        // Write into workspace root
        var writeResult = await WorkspaceTools.knowledge_write(
            "workspace", "wiki/guide.md", ValidDoc, store, mutations, ctx, CancellationToken.None);
        Assert.True(writeResult.Applied);
        Assert.True(writeResult.Created);
        Assert.True(File.Exists(Path.Combine(projectRoot, "wiki", "guide.md")));

        // Patch targeted text
        var patchResult = await WorkspaceTools.knowledge_patch(
            "workspace",
            "wiki/guide.md",
            [new KnowledgePatchEdit("Second paragraph.", "Updated second paragraph.")],
            store,
            mutations,
            ctx,
            CancellationToken.None);
        Assert.True(patchResult.Applied);
        var updatedText = await File.ReadAllTextAsync(Path.Combine(projectRoot, "wiki", "guide.md"));
        Assert.Contains("Updated second paragraph.", updatedText, StringComparison.Ordinal);

        // Write into inherited global root
        var globalWrite = await WorkspaceTools.knowledge_write(
            "global", "conventions/style.md", ValidDoc, store, mutations, ctx, CancellationToken.None);
        Assert.True(globalWrite.Applied);
        Assert.True(File.Exists(Path.Combine(globalRoot, "conventions", "style.md")));

        // Delete workspace doc
        var deleteResult = await WorkspaceTools.knowledge_delete(
            "workspace", "wiki/guide.md", store, mutations, ctx, CancellationToken.None);
        Assert.True(deleteResult.Applied);
        Assert.False(File.Exists(Path.Combine(projectRoot, "wiki", "guide.md")));
    }

    [Fact]
    public async Task KnowledgeMutation_PublishesSkillChangesToListeners()
    {
        const string skillUri = "skill://csharp-refactor/SKILL.md";
        const string skillPath = "skills/csharp-refactor/SKILL.md";
        const string skillDoc =
            """
            ---
            name: csharp-refactor
            description: Helps with focused C# refactoring in dotnet projects.
            ---
            # C# Refactor

            Apply small, safe refactors.
            """;

        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Example", "example", projectRoot);
        var notifier = new ResourceChangeNotifier();
        var mutations = new KnowledgeMutationService(temp.CreateKnowledgeIndex(), notifier);

        using var listener = notifier.Subscribe("example", [skillUri], resourcesListChanged: true);
        using var uriOnly = notifier.Subscribe("example", [skillUri]);
        using var otherWorkspace = notifier.Subscribe("other", [skillUri], resourcesListChanged: true);

        // A doc outside any skill directory publishes nothing.
        Assert.True((await mutations.WriteAsync(workspace, "workspace", "wiki/guide.md", ValidDoc)).Applied);
        Assert.Empty(Drain(listener));

        // A new SKILL.md updates its URI and the list.
        Assert.True((await mutations.WriteAsync(workspace, "workspace", skillPath, skillDoc)).Applied);
        Assert.Equal([new ResourceChange(skillUri), ResourceChange.ListChanged], Drain(listener));
        Assert.Equal([new ResourceChange(skillUri)], Drain(uriOnly));

        // A new support file changes the list, but not SKILL.md.
        Assert.True((await mutations.WriteAsync(workspace, "workspace", "skills/csharp-refactor/checklist.md", ValidDoc)).Applied);
        Assert.Equal([ResourceChange.ListChanged], Drain(listener));
        Assert.Empty(Drain(uriOnly));

        // An edit to SKILL.md updates it.
        var patch = await mutations.PatchAsync(
            workspace,
            "workspace",
            skillPath,
            [new KnowledgePatchEdit("Apply small, safe refactors.", "Apply one small refactor at a time.")]);
        Assert.True(patch.Applied);
        Assert.Equal([new ResourceChange(skillUri), ResourceChange.ListChanged], Drain(listener));

        // A deleted SKILL.md removes the skill.
        Assert.True((await mutations.DeleteAsync(workspace, "workspace", skillPath)).Applied);
        Assert.Equal([new ResourceChange(skillUri), ResourceChange.ListChanged], Drain(listener));

        Assert.Empty(Drain(otherWorkspace));
    }

    private static List<ResourceChange> Drain(ResourceChangeSubscription subscription)
    {
        var changes = new List<ResourceChange>();
        while (subscription.Reader.TryRead(out var change))
        {
            changes.Add(change);
        }

        return changes;
    }

    [Fact]
    public async Task KnowledgeMutation_RejectsTraversalReadOnlyAndInvalidOkf()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var readOnlyRoot = Path.Combine(temp.Root, "ro");
        Directory.CreateDirectory(readOnlyRoot);

        var store = temp.CreateStore();
        var knowledge = new WorkspaceKnowledgeConfig
        {
            Libraries =
            [
                new WorkspaceKnowledgeLibrary("kb", projectRoot, "/", "repo", "readwrite"),
                new WorkspaceKnowledgeLibrary("shared", readOnlyRoot, "/shared", "shared", "readonly")
            ]
        };
        var workspace = await store.CreateWorkspaceAsync("Example", "example", projectRoot, knowledge);
        var mutations = temp.CreateKnowledgeMutations();

        var traversal = await mutations.WriteAsync(workspace, "kb", "../escape.md", ValidDoc);
        Assert.False(traversal.Applied);

        var nonMarkdown = await mutations.WriteAsync(workspace, "kb", "wiki/notes.txt", ValidDoc);
        Assert.False(nonMarkdown.Applied);

        var readOnly = await mutations.WriteAsync(workspace, "shared", "doc.md", ValidDoc);
        Assert.False(readOnly.Applied);
        Assert.Contains("read-only", readOnly.Error, StringComparison.OrdinalIgnoreCase);

        var invalidOkf = await mutations.WriteAsync(workspace, "kb", "wiki/bad.md", "---\nnot_closed: true\n# Oops");
        Assert.False(invalidOkf.Applied);
        Assert.NotNull(invalidOkf.Validation);
        Assert.False(File.Exists(Path.Combine(projectRoot, "wiki", "bad.md")));
    }

    [Fact]
    public async Task KnowledgeMutation_RejectsWriteThroughLinkOutsideLibrary()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var outside = Path.Combine(temp.Root, "outside");
        Directory.CreateDirectory(outside);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(projectRoot, "linked"), outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var store = temp.CreateStore();
        var knowledge = new WorkspaceKnowledgeConfig
        {
            Libraries = [new WorkspaceKnowledgeLibrary("kb", projectRoot, "/", "repo", "readwrite")]
        };
        var workspace = await store.CreateWorkspaceAsync("Example", "example", projectRoot, knowledge);
        var mutations = temp.CreateKnowledgeMutations();

        var result = await mutations.WriteAsync(workspace, "kb", "linked/escape.md", ValidDoc);

        Assert.False(result.Applied);
        Assert.Contains("escapes library root", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(outside, "escape.md")));
    }

    [Fact]
    public async Task KnowledgeSuggestions_CreatePreviewAcceptRejectAndDetectStale()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(projectRoot, "wiki"));
        var docPath = Path.Combine(projectRoot, "wiki", "guide.md");
        await File.WriteAllTextAsync(docPath, ValidDoc);

        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Example", "example", projectRoot);
        var mutations = temp.CreateKnowledgeMutations();
        var suggestions = temp.CreateKnowledgeSuggestions(mutations);
        var ctx = TestHttpContext.ContextFor("example");

        // 1. Suggest a targeted patch
        var created = await WorkspaceTools.knowledge_suggest(
            libraryKey: "workspace",
            relativePath: "wiki/guide.md",
            store: store,
            suggestions: suggestions,
            workspaceContext: ctx,
            cancellationToken: CancellationToken.None,
            summary: "Clarify first paragraph",
            edits: [new KnowledgePatchEdit("First paragraph.", "Clarified first paragraph.")],
            author: "browser-agent");

        Assert.True(created.Created);
        Assert.NotNull(created.Suggestion);
        var suggestionId = created.Suggestion!.SuggestionId;

        // File on disk is untouched before accept
        Assert.Contains("First paragraph.", await File.ReadAllTextAsync(docPath), StringComparison.Ordinal);

        // 2. Preview shows diff and CanApply = true
        var preview = await suggestions.PreviewAsync(workspace, suggestionId);
        Assert.NotNull(preview);
        Assert.True(preview!.CanApply);
        Assert.False(preview.IsStale);
        Assert.Single(preview.DiffHunks);

        // 3. Accept applies the patch and marks accepted
        var accepted = await suggestions.AcceptAsync(workspace, suggestionId, "Looks good");
        Assert.True(accepted.Accepted);
        Assert.Equal(KnowledgeSuggestionStatuses.Accepted, accepted.Suggestion?.Status);
        Assert.Contains("Clarified first paragraph.", await File.ReadAllTextAsync(docPath), StringComparison.Ordinal);

        // 4. Create a second patch suggestion, then mutate disk so it becomes stale
        var second = await suggestions.CreateAsync(
            workspace,
            "workspace",
            "wiki/guide.md",
            edits: [new KnowledgePatchEdit("Second paragraph.", "Revised second paragraph.")],
            summary: "Revise second paragraph");
        Assert.True(second.Created);
        var secondId = second.Suggestion!.SuggestionId;

        await File.WriteAllTextAsync(docPath, ValidDoc.Replace("Second paragraph.", "Completely different.", StringComparison.Ordinal));

        var stalePreview = await suggestions.PreviewAsync(workspace, secondId);
        Assert.NotNull(stalePreview);
        Assert.True(stalePreview!.IsStale);
        Assert.False(stalePreview.CanApply);

        var staleAccept = await suggestions.AcceptAsync(workspace, secondId);
        Assert.False(staleAccept.Accepted);

        // 5. Reject marks rejected cleanly
        var rejected = await suggestions.RejectAsync(workspace.Key, secondId, "Superseded by manual edit");
        Assert.NotNull(rejected);
        Assert.Equal(KnowledgeSuggestionStatuses.Rejected, rejected!.Status);
    }

    [Fact]
    public async Task WorkspaceStrictValidation_ToggleAndOnDemandValidate()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Notes", "notes", projectRoot);
        var index = temp.CreateKnowledgeIndex();
        var mutations = temp.CreateKnowledgeMutations(index);
        var ctx = TestHttpContext.ContextFor("notes");

        const string plainDoc = "# Plain Note\n\nJust markdown, no frontmatter.\n";

        // 1. Default (non-strict) workspace allows saving and patching plain Markdown.
        var looseWrite = await WorkspaceTools.knowledge_write(
            "workspace", "plain.md", plainDoc, store, mutations, ctx, CancellationToken.None);
        Assert.True(looseWrite.Applied);

        var loosePatch = await WorkspaceTools.knowledge_patch(
            "workspace",
            "plain.md",
            [new KnowledgePatchEdit("Just markdown, no frontmatter.", "Updated plain markdown.")],
            store,
            mutations,
            ctx,
            CancellationToken.None);
        Assert.True(loosePatch.Applied);

        // 2. Explicit strict=true on knowledge_write rejects plain Markdown even in a non-strict workspace.
        var explicitStrictWrite = await WorkspaceTools.knowledge_write(
            "workspace", "strict-doc.md", plainDoc, store, mutations, ctx, CancellationToken.None, strict: true);
        Assert.False(explicitStrictWrite.Applied);
        Assert.Contains(explicitStrictWrite.Validation!.Diagnostics, d => d.Code == "OKF_FRONTMATTER_MISSING");

        // 3. On-demand knowledge_validate (whole workspace) defaults to strict=true and reports OKF issues.
        var onDemand = await WorkspaceTools.knowledge_validate(store, index, ctx, CancellationToken.None);
        Assert.Equal("errors", onDemand.ValidationState);
        Assert.Contains(onDemand.Diagnostics, d => d.Code == "OKF_FRONTMATTER_MISSING" && d.RelativePath == "plain.md");

        // 4. Enabling strict validation per workspace enforces OKF on indexing and writes.
        var strictWorkspace = await store.SetStrictValidationAsync("notes", true);
        Assert.True(strictWorkspace.Knowledge?.StrictValidation);

        var strictSummary = await index.RebuildWorkspaceAsync(strictWorkspace);
        Assert.Equal("errors", strictSummary.ValidationState);

        var blockedWrite = await WorkspaceTools.knowledge_write(
            "workspace", "another-plain.md", plainDoc, store, mutations, ctx, CancellationToken.None);
        Assert.False(blockedWrite.Applied);
        Assert.Contains(blockedWrite.Validation!.Diagnostics, d => d.Code == "OKF_FRONTMATTER_MISSING");

        // 5. Switching back to plain-Markdown mode restores loose indexing and saving.
        var looseAgain = await store.SetStrictValidationAsync("notes", false);
        Assert.False(looseAgain.Knowledge?.StrictValidation);

        var looseSummary = await index.RebuildWorkspaceAsync(looseAgain);
        Assert.Equal("ok", looseSummary.ValidationState);
    }
}
