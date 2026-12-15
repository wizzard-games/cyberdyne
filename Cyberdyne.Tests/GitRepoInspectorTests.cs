using System.Diagnostics;
using System.Text.Json;
using Cyberdyne.Components.Workspace;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class GitRepoInspectorTests
{
    [Fact]
    public async Task OverviewHistorySkipsMergesAndReturnsBoundedFullCommitIds()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("base.txt", "initial");
        repo.CommitAll("initial");
        var branch = repo.RunGit("branch", "--show-current").Trim();
        repo.RunGit("checkout", "-b", "topic");
        repo.WriteFile("topic.txt", "topic");
        var topic = repo.CommitAll("topic");
        repo.RunGit("checkout", branch);
        repo.RunGit("merge", "--no-ff", "topic", "-m", "merge");
        var git = new GitRepoInspector();
        var latest = Assert.Single(await git.GetRecentActivityAsync(repo.Root, 1));
        Assert.Equal(topic, latest.Sha);
        Assert.Equal("topic", latest.Subject);
        Assert.NotNull(latest.CommittedAt);
        Assert.Equal("merge", Assert.Single((await git.GetOverviewAsync(repo.Root, 1)).RecentCommits).Subject);
    }

    [Fact]
    public async Task GetDiffAsync_DiffsCommitsBranchesWorkingTreeAndFiltersPaths()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("src/app.cs", "Console.WriteLine(\"v1\");\n");
        repo.WriteFile("docs/readme.md", "# v1\n");
        var sha1 = repo.CommitAll("initial");

        repo.RunGit("checkout", "-b", "feat/demo");
        repo.WriteFile("src/app.cs", "Console.WriteLine(\"v1\");\nConsole.WriteLine(\"v2\");\n");
        repo.WriteFile("docs/readme.md", "# v2\n");
        var sha2 = repo.CommitAll("update app and docs");

        var inspector = new GitRepoInspector();

        // 1. Commit range diff with path filter
        var rangeDiff = await inspector.GetDiffAsync(
            repo.Root,
            new GitDiffRequest(BaseRef: sha1, HeadRef: sha2, PathFilter: "src/*.cs"));

        Assert.True(rangeDiff.Ok, rangeDiff.Error);
        Assert.Equal("range", rangeDiff.Mode);
        Assert.Single(rangeDiff.Files);
        Assert.Equal("src/app.cs", rangeDiff.Files[0].Path);
        Assert.Equal("modified", rangeDiff.Files[0].Status);
        Assert.Equal(1, rangeDiff.Files[0].Additions);
        Assert.Contains("+Console.WriteLine(\"v2\");", rangeDiff.Files[0].Patch, StringComparison.Ordinal);

        // 2. Single commit diff
        var commitDiff = await inspector.GetDiffAsync(repo.Root, new GitDiffRequest(Commit: sha2));
        Assert.True(commitDiff.Ok, commitDiff.Error);
        Assert.Equal("commit", commitDiff.Mode);
        Assert.Equal(2, commitDiff.TotalFiles);

        // 3. Working tree + untracked diff
        repo.WriteFile("src/app.cs", "Console.WriteLine(\"v3\");\n");
        repo.WriteFile("notes/new.txt", "hello untracked\n");
        var wtDiff = await inspector.GetDiffAsync(repo.Root, new GitDiffRequest());
        Assert.True(wtDiff.Ok, wtDiff.Error);
        Assert.Equal("working_tree", wtDiff.Mode);
        Assert.Contains(wtDiff.Files, f => f.Path == "src/app.cs" && f.Status == "modified");
        Assert.Contains(wtDiff.Files, f => f.Path == "notes/new.txt" && f.Status == "untracked" && f.Patch.Contains("+hello untracked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetOverviewAsync_ListsWorktreesBranchesAndDirtyState()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("a.txt", "hello\n");
        repo.CommitAll("init");

        var wtPath = Path.Combine(repo.ParentDir, "wt-feature");
        repo.RunGit("worktree", "add", wtPath, "-b", "feat/wt");
        File.WriteAllText(Path.Combine(wtPath, "a.txt"), "changed in worktree\n");
        File.WriteAllText(Path.Combine(wtPath, "extra.txt"), "untracked\n");

        var inspector = new GitRepoInspector();
        var overview = await inspector.GetOverviewAsync(repo.Root);

        Assert.True(overview.Ok, overview.Error);
        Assert.Equal(2, overview.Worktrees.Count);
        var linked = Assert.Single(overview.Worktrees, w => !w.IsMain);
        Assert.Equal("feat/wt", linked.Branch);
        Assert.True(linked.IsDirty);
        Assert.Equal(1, linked.UnstagedCount);
        Assert.Equal(1, linked.UntrackedCount);
        Assert.Contains(overview.Branches, b => b.Name == "feat/wt");
        Assert.NotEmpty(overview.RecentCommits);

        // Diff the linked worktree directly
        var linkedDiff = await inspector.GetDiffAsync(repo.Root, new GitDiffRequest(WorktreePath: wtPath));
        Assert.True(linkedDiff.Ok, linkedDiff.Error);
        Assert.Contains(linkedDiff.Files, f => f.Path == "a.txt" && f.Status == "modified");
        Assert.Contains(linkedDiff.Files, f => f.Path == "extra.txt" && f.Status == "untracked");
    }

    [Fact]
    public async Task GetDiffAsync_RejectsUnsafeRefAndForeignWorktree()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("a.txt", "hello\n");
        repo.CommitAll("init");

        var inspector = new GitRepoInspector();

        var unsafeRef = await inspector.GetDiffAsync(repo.Root, new GitDiffRequest(BaseRef: "--output=evil", HeadRef: "HEAD"));
        Assert.False(unsafeRef.Ok);
        Assert.Contains("Invalid git ref", unsafeRef.Error, StringComparison.OrdinalIgnoreCase);

        var foreign = await inspector.GetDiffAsync(repo.Root, new GitDiffRequest(WorktreePath: Path.GetTempPath()));
        Assert.False(foreign.Ok);
    }

    [Fact]
    public void MatchesFilter_SupportsGlobsSubstringsAndMultipleTokens()
    {
        Assert.True(GitRepoInspector.MatchesFilter("Mcp/GitTools.cs", "Mcp/"));
        Assert.True(GitRepoInspector.MatchesFilter("Mcp/GitTools.cs", "**/*.cs"));
        Assert.True(GitRepoInspector.MatchesFilter("wwwroot/app.css", "*.md, **/*.css"));
        Assert.False(GitRepoInspector.MatchesFilter("Storage/GitRepoInspector.cs", "Mcp/**"));
    }

    [Fact]
    public async Task GitTools_StatusAndDiff_ReturnStructuredJsonAndShareableUiUrl()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("src/main.cs", "var a = 1;\n");
        var sha1 = repo.CommitAll("init");
        repo.WriteFile("src/main.cs", "var a = 2;\n");
        var sha2 = repo.CommitAll("change");

        using var temp = TestDataRoot.Create();
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Git Demo", "git-demo", repo.Root);
        var taskStore = temp.CreateTaskLeaseStore();
        var pathRules = new KnowledgePathRuleService(temp.CreateKnowledgeIndex());
        var inspector = new GitRepoInspector();
        var endpoints = new CyberdyneEndpointOptions("http://localhost:9003");
        var ctx = TestHttpContext.ContextFor("git-demo");

        var statusJson = await GitTools.git_status(store, inspector, taskStore, endpoints, ctx, CancellationToken.None);
        using (var statusDoc = JsonDocument.Parse(statusJson))
        {
            Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("http://localhost:9003/workspaces/git-demo/diff", statusDoc.RootElement.GetProperty("uiUrl").GetString());
            Assert.Single(statusDoc.RootElement.GetProperty("worktrees").EnumerateArray());
        }

        var diffJson = await GitTools.git_diff(
            store,
            inspector,
            taskStore,
            pathRules,
            endpoints,
            ctx,
            CancellationToken.None,
            baseRef: sha1,
            headRef: sha2,
            pathFilter: "src/*.cs");
        using (var diffDoc = JsonDocument.Parse(diffJson))
        {
            Assert.True(diffDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, diffDoc.RootElement.GetProperty("totalFiles").GetInt32());
            var uiUrl = diffDoc.RootElement.GetProperty("uiUrl").GetString()!;
            Assert.StartsWith("http://localhost:9003/workspaces/git-demo/diff?", uiUrl, StringComparison.Ordinal);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(uiUrl).Query);
            Assert.Equal(sha1, query["base"].ToString());
            Assert.Equal(sha2, query["head"].ToString());
            Assert.Equal("src/*.cs", query["path"].ToString());
        }
    }

    [Fact]
    public async Task GitDiff_MatchesKnowledgePathRules_AgentCodeowners()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("wwwroot/app.css", ":root { --accent: #f43f5e; }\n");
        repo.WriteFile("src/service.cs", "class S {}\n");
        var sha1 = repo.CommitAll("init");

        repo.WriteFile("wwwroot/app.css", ":root { --accent: #ff0000; }\n");
        var sha2 = repo.CommitAll("touch css");

        using var temp = TestDataRoot.Create();
        var kbDir = Path.Combine(repo.Root, ".cyberdyne", "kb", "wiki");
        Directory.CreateDirectory(kbDir);
        File.WriteAllText(Path.Combine(kbDir, "css-rules.md"),
            """
            ---
            type: wiki
            title: CSS Guidelines
            paths:
              - "**/*.css"
              - "wwwroot/**"
            agent_prompt: Use CSS tokens from wwwroot/app.css and never raw hex colors.
            review: human
            ---
            # CSS Guidelines
            """);

        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Rules Demo", "rules-demo", repo.Root);
        var taskStore = temp.CreateTaskLeaseStore();
        var pathRules = new KnowledgePathRuleService(temp.CreateKnowledgeIndex());
        var inspector = new GitRepoInspector();
        var endpoints = new CyberdyneEndpointOptions("http://localhost:9003");
        var ctx = TestHttpContext.ContextFor("rules-demo");

        var diffJson = await GitTools.git_diff(
            store,
            inspector,
            taskStore,
            pathRules,
            endpoints,
            ctx,
            CancellationToken.None,
            baseRef: sha1,
            headRef: sha2);

        using var doc = JsonDocument.Parse(diffJson);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        var matched = doc.RootElement.GetProperty("matchedRules").EnumerateArray().ToArray();
        Assert.Single(matched);
        Assert.Equal("CSS Guidelines", matched[0].GetProperty("title").GetString());
        Assert.Equal("human", matched[0].GetProperty("reviewPolicy").GetString());
        Assert.Contains("never raw hex colors", matched[0].GetProperty("agentPrompt").GetString(), StringComparison.Ordinal);
        Assert.Contains("wwwroot/app.css", matched[0].GetProperty("matchedFiles").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void DiffReviewFormatter_ParsesLineNumbersAndFormatsFeedback()
    {
        const string patch = """
            diff --git a/src/app.cs b/src/app.cs
            --- a/src/app.cs
            +++ b/src/app.cs
            @@ -10,3 +10,4 @@
             var a = 1;
            -var b = 2;
            +var b = 3;
            +var c = 4;
            """;

        var lines = DiffReviewFormatter.ParseLines(patch);
        var added = lines.Where(l => l.Kind == "diff-add").ToArray();
        Assert.Equal(2, added.Length);
        Assert.Equal(11, added[0].NewLine);
        Assert.Equal(12, added[1].NewLine);

        var feedback = DiffReviewFormatter.FormatReviewFeedback(
            [new InlineReviewComment("1", "src/app.cs", 12, "+var c = 4;", "Rename c to something descriptive.")],
            "main..feat/demo");

        Assert.Contains("## Diff Review Comments (main..feat/demo)", feedback, StringComparison.Ordinal);
        Assert.Contains("`src/app.cs:12`", feedback, StringComparison.Ordinal);
        Assert.Contains("Rename c to something descriptive.", feedback, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitLocalMerger_MergesCleanBranchAndRemovesLinkedWorktree()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("base.txt", "v1\n");
        repo.CommitAll("init");

        var wtPath = Path.Combine(repo.ParentDir, "wt-clean-merge");
        repo.RunGit("worktree", "add", wtPath, "-b", "feat/clean-merge");
        File.WriteAllText(Path.Combine(wtPath, "feature.txt"), "hello feature\n");
        RunGitIn(wtPath, "add", "-A");
        RunGitIn(wtPath, "commit", "-m", "add feature");

        var merger = new GitLocalMerger();
        var result = await merger.MergeAsync(
            repo.Root,
            new GitLocalMergeRequest(SourceBranch: "feat/clean-merge", WorktreePath: wtPath, RemoveWorktree: true));

        Assert.True(result.Ok, result.Error);
        Assert.False(string.IsNullOrWhiteSpace(result.MergeCommit));
        Assert.True(result.WorktreeRemoved);
        Assert.True(File.Exists(Path.Combine(repo.Root, "feature.txt")));
        Assert.False(Directory.Exists(wtPath));
    }

    [Fact]
    public async Task GitLocalMerger_RefusesDirtyTargetAndConflictsWithoutMutatingTree()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("shared.txt", "line1\n");
        repo.CommitAll("init");

        var wtPath = Path.Combine(repo.ParentDir, "wt-conflict");
        repo.RunGit("worktree", "add", wtPath, "-b", "feat/conflict");
        File.WriteAllText(Path.Combine(wtPath, "shared.txt"), "from feature\n");
        RunGitIn(wtPath, "add", "-A");
        RunGitIn(wtPath, "commit", "-m", "feature edit");

        // 1. Dirty target checkout -> refused with HarnessPrompt
        repo.WriteFile("dirty.txt", "uncommitted\n");
        var merger = new GitLocalMerger();
        var dirtyRes = await merger.MergeAsync(repo.Root, new GitLocalMergeRequest("feat/conflict"));
        Assert.False(dirtyRes.Ok);
        Assert.Contains("uncommitted changes", dirtyRes.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(dirtyRes.HarnessPrompt));

        // Clean dirty file and create a conflicting commit on main
        File.Delete(Path.Combine(repo.Root, "dirty.txt"));
        repo.WriteFile("shared.txt", "from main\n");
        var mainShaBefore = repo.CommitAll("main edit");

        // 2. Conflict -> refused by merge-tree dry-run, working tree untouched
        var conflictRes = await merger.MergeAsync(repo.Root, new GitLocalMergeRequest("feat/conflict"));
        Assert.False(conflictRes.Ok);
        Assert.Contains("conflicts", conflictRes.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rebase", conflictRes.HarnessPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(mainShaBefore, repo.RunGit("rev-parse", "HEAD").Trim());
        Assert.Equal("", repo.RunGit("status", "--porcelain").Trim());
    }

    private static void RunGitIn(string dir, params string[] args)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
        p.Start();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git failed: {err}");
    }

    [Fact]
    public async Task FilePatch_UsesExactListedPathWithoutLoadingOtherPatches()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("original.txt", "rename me\n");
        var start = repo.CommitAll("baseline");
        repo.RunGit("mv", "original.txt", "renamed.txt");
        repo.WriteFile("src/[a].cs", "chosen\n");
        repo.WriteFile("src/a.cs", "other\n");
        repo.WriteFile("café.cs", "unicode\n");
        repo.WriteFile("many-lines.txt", new string('\n', 100_001));
        repo.WriteFile("oversize.txt", new string('a', 2_100_000));
        var end = repo.CommitAll("changes");

        var git = new GitRepoInspector();
        var listing = await git.GetDiffAsync(repo.Root, new(BaseRef: start, HeadRef: end, IncludePatch: false));
        Assert.True(listing.Ok, listing.Error);
        Assert.Equal(6, listing.TotalFiles);
        Assert.All(listing.Files, file => Assert.Empty(file.Patch));
        Task<GitDiffFile> Load(string name) =>
            git.GetFilePatchAsync(listing, listing.Files.ToList().FindIndex(f => f.Path == name));

        var patch = await Load("src/[a].cs");
        Assert.Contains("+chosen", patch.Patch);
        Assert.DoesNotContain("+other", patch.Patch);
        Assert.Contains("+unicode", (await Load("café.cs")).Patch);
        Assert.Contains("rename from original.txt", (await Load("renamed.txt")).Patch);
        var error = await Assert.ThrowsAsync<IOException>(() => Load("oversize.txt"));
        Assert.Contains("2 MB", error.Message);
        var manyLines = await Assert.ThrowsAsync<IOException>(() => Load("many-lines.txt"));
        Assert.Contains("100,000", manyLines.Message);
        Assert.All(listing.Files, file => Assert.Empty(file.Patch));
    }

    [Fact]
    public async Task FilePatch_PreservesStagedAndUntrackedComparisons()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("file.txt", "old\n");
        repo.CommitAll("baseline");
        repo.WriteFile("file.txt", "staged\n");
        repo.RunGit("add", "file.txt");
        repo.WriteFile("file.txt", "local\n");
        repo.WriteFile("new.txt", "new\n");
        var git = new GitRepoInspector();
        var staged = await git.GetDiffAsync(repo.Root, new(StagedOnly: true, IncludePatch: false));
        Assert.Single(staged.Files);
        Assert.Contains("+staged", (await git.GetFilePatchAsync(staged, 0)).Patch);
        var working = await git.GetDiffAsync(repo.Root, new(IncludePatch: false));
        Assert.Contains("+local", (await git.GetFilePatchAsync(working, 0)).Patch);
        Assert.Contains("+new", (await git.GetFilePatchAsync(working, 1)).Patch);
    }

    [Fact]
    public void ReviewRows_AlignChangesAndPreserveLineNumbersAndEscaping()
    {
        var lines = DiffReviewFormatter.ParseLines("--- a/file\n+++ b/file\n@@ -5,2 +5,3 @@\n--- old\n+++ new\n+extra\n context\n");
        var rows = DiffReviewFormatter.Rows(lines, true);
        Assert.Equal(4, rows.Count);
        Assert.Equal(5, rows[1].Left!.OldLine);
        Assert.Equal(5, rows[1].Right!.NewLine);
        Assert.Null(rows[2].Left);
        Assert.Equal(6, rows[2].Right!.NewLine);
        Assert.Equal(6, rows[3].Left!.OldLine);
        Assert.Equal(7, rows[3].Right!.NewLine);
        Assert.Equal(5, DiffReviewFormatter.Rows(lines, false).Count);
        var html = DiffReviewFormatter.Highlight("+<script>var x = \"<img>\";</script>").Value;
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;img&gt;", html);
    }

    [Fact]
    public async Task WorktreeBoard_ComparesToPrimaryAndPreviewsMergeAndLocalChanges()
    {
        using var repo = TempGitRepo.Create();
        repo.WriteFile("base.txt", "initial\n");
        repo.CommitAll("initial");
        var path = Path.Combine(repo.ParentDir, "compare");
        repo.RunGit("worktree", "add", path, "-b", "comparison");
        File.WriteAllText(Path.Combine(path, "linked.txt"), "linked\n");
        RunGitIn(path, "add", "linked.txt");
        RunGitIn(path, "commit", "-m", "linked change");
        repo.WriteFile("primary.txt", "primary\n");
        var parent = repo.CommitAll("primary change");
        var git = new GitRepoInspector();
        var rows = await git.CompareWorktreesAsync(repo.Root);
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].Checkout.IsMain);
        Assert.Equal(0, rows[0].Behind);
        Assert.Equal(1, rows[1].Ahead);
        Assert.Equal(1, rows[1].Behind);
        Assert.Equal(rows[1].Checkout.HeadSha, rows[1].Preview()!.Commit);

        repo.RunGit("merge", "--no-ff", "comparison", "-m", "merged");
        File.WriteAllText(Path.Combine(path, "local.txt"), "local\n");
        rows = await git.CompareWorktreesAsync(repo.Root);
        Assert.Equal(0, rows[1].Ahead);
        Assert.Equal(2, rows[1].Behind);
        var merged = rows[0].Preview()!;
        Assert.Equal(parent, merged.BaseRef);
        Assert.Equal(rows[0].Checkout.HeadSha, merged.HeadRef);
        Assert.False(merged.IncludePatch);
        var file = Assert.Single((await git.GetDiffAsync(repo.Root, merged)).Files);
        Assert.Equal("linked.txt", file.Path);
        Assert.Empty(file.Patch);
        var local = rows[1].Preview()!;
        Assert.Equal(rows[1].Checkout.Path, local.WorktreePath);
        Assert.Equal("local.txt", Assert.Single((await git.GetDiffAsync(repo.Root, local)).Files).Path);
    }

    private sealed class TempGitRepo : IDisposable
    {
        public string ParentDir { get; }
        public string Root { get; }

        private TempGitRepo(string parentDir, string root)
        {
            ParentDir = parentDir;
            Root = root;
        }

        public static TempGitRepo Create()
        {
            var parent = Path.Combine(Path.GetTempPath(), $"cyberdyne-git-test-{Guid.NewGuid():N}");
            var root = Path.Combine(parent, "repo");
            Directory.CreateDirectory(root);
            var repo = new TempGitRepo(parent, root);
            repo.RunGit("init");
            repo.RunGit("config", "user.email", "test@cyberdyne.local");
            repo.RunGit("config", "user.name", "Cyberdyne Test");
            return repo;
        }

        public void WriteFile(string relativePath, string content)
        {
            var full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        public string CommitAll(string message)
        {
            RunGit("add", "-A");
            RunGit("commit", "-m", message);
            return RunGit("rev-parse", "HEAD").Trim();
        }

        public string RunGit(params string[] args)
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "git",
                    WorkingDirectory = Root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
            p.Start();
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
            }

            return stdout;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(ParentDir))
                {
                    Directory.Delete(ParentDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
