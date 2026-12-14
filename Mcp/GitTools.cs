using System.ComponentModel;
using System.Text.Json;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

[McpServerToolType]
public sealed class GitTools
{
    [McpServerTool(ReadOnly = true)]
    [Description("Read-only git overview for the current workspace: registered worktrees (with dirty/ahead-behind state, bound task, drift, and orphan status), local branches, tags, recent commits, and the Cyberdyne diff UI URL.")]
    public static async Task<string> git_status(
        WorkspaceStore store,
        GitRepoInspector inspector,
        TaskLeaseStore taskLeases,
        CyberdyneEndpointOptions endpointOptions,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Max recent commits to include (1-100, default 15).")] int recentCommits = 15)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return JsonSerializer.Serialize(new { ok = false, error = "workspace_not_found", workspaceKey }, CyberdyneJson.Compact);
        }

        if (string.IsNullOrWhiteSpace(workspace.RootPath))
        {
            return JsonSerializer.Serialize(new { ok = false, error = "workspace_has_no_root_path", workspaceKey }, CyberdyneJson.Compact);
        }

        var overview = await inspector.GetOverviewAsync(workspace.RootPath, recentCommits, cancellationToken);
        if (!overview.Ok)
        {
            return JsonSerializer.Serialize(new { ok = false, error = overview.Error, workspaceKey }, CyberdyneJson.Compact);
        }

        var tasks = await taskLeases.ListTasksAsync(workspaceKey, cancellationToken: cancellationToken);
        var baseUri = endpointOptions.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl).ToString().TrimEnd('/');
        var diffBaseUrl = $"{baseUri}/workspaces/{Uri.EscapeDataString(workspaceKey)}/diff";

        var worktrees = overview.Worktrees.Select(wt =>
        {
            var boundTask = FindBoundTask(tasks, wt);
            var submittedHead = boundTask?.Worktree?.HeadSha;
            var headDrifted = !string.IsNullOrWhiteSpace(submittedHead)
                && !string.IsNullOrWhiteSpace(wt.HeadSha)
                && !wt.HeadSha.StartsWith(submittedHead, StringComparison.OrdinalIgnoreCase)
                && !submittedHead.StartsWith(wt.HeadSha, StringComparison.OrdinalIgnoreCase);
            var isOrphaned = !wt.IsMain && (boundTask is null || boundTask.State == TaskLeaseStates.Completed);

            return new
            {
                wt.Path,
                wt.Branch,
                wt.HeadSha,
                wt.IsMain,
                wt.IsDetached,
                wt.IsPrunable,
                wt.IsDirty,
                wt.StagedCount,
                wt.UnstagedCount,
                wt.UntrackedCount,
                wt.Ahead,
                wt.Behind,
                wt.Upstream,
                taskId = boundTask?.TaskId,
                taskState = boundTask?.State,
                headDrifted,
                isOrphaned,
                diffUrl = BuildDiffUrl(baseUri, workspaceKey, worktreePath: wt.IsMain ? null : wt.Path)
            };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            ok = true,
            workspaceKey,
            repoRoot = overview.RepoRoot,
            uiUrl = diffBaseUrl,
            worktrees,
            branches = overview.Branches,
            tags = overview.Tags,
            recentCommits = overview.RecentCommits
        }, CyberdyneJson.Compact);
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Read-only git diff for any commits, branches, tags, worktree working tree, staged changes, or bound Cyberdyne task. Supports path/glob filtering, matches changed files against Knowledge path rules (Agent CODEOWNERS), and returns a shareable Cyberdyne diff UI URL.")]
    public static async Task<string> git_diff(
        WorkspaceStore store,
        GitRepoInspector inspector,
        TaskLeaseStore taskLeases,
        KnowledgePathRuleService pathRules,
        CyberdyneEndpointOptions endpointOptions,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Base ref (commit SHA, branch, or tag). Omit with headRef to inspect uncommitted working-tree changes.")] string? baseRef = null,
        [Description("Head ref (commit SHA, branch, or tag).")] string? headRef = null,
        [Description("Single commit SHA/ref to inspect (equivalent to git show).")] string? commit = null,
        [Description("Optional linked worktree checkout path within this workspace.")] string? worktreePath = null,
        [Description("Optional Cyberdyne taskId to resolve baseSha/headSha/worktreePath automatically.")] string? taskId = null,
        [Description("Set true to inspect staged (--cached) changes only.")] bool stagedOnly = false,
        [Description("Set true to use three-dot merge-base diff (baseRef...headRef) instead of two-dot (baseRef..headRef).")] bool mergeBase = false,
        [Description("Optional comma-separated path prefix or glob filter (e.g. 'Mcp/**, *.md').")] string? pathFilter = null,
        [Description("Set false to return file list and +/- stats without unified diff patches.")] bool includePatch = true,
        [Description("Max total patch bytes returned before truncating (4096-2000000, default 200000).")] int maxPatchBytes = 200_000)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return JsonSerializer.Serialize(new { ok = false, error = "workspace_not_found", workspaceKey }, CyberdyneJson.Compact);
        }

        if (string.IsNullOrWhiteSpace(workspace.RootPath))
        {
            return JsonSerializer.Serialize(new { ok = false, error = "workspace_has_no_root_path", workspaceKey }, CyberdyneJson.Compact);
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var task = await taskLeases.GetTaskAsync(workspaceKey, taskId.Trim(), cancellationToken);
            if (task is null)
            {
                return JsonSerializer.Serialize(new { ok = false, error = "task_not_found", taskId }, CyberdyneJson.Compact);
            }

            worktreePath ??= !string.IsNullOrWhiteSpace(task.Worktree?.Path) && Directory.Exists(task.Worktree.Path)
                ? task.Worktree.Path
                : null;
            baseRef ??= task.Worktree?.BaseSha;
            headRef ??= task.Worktree?.HeadSha ?? task.Worktree?.Branch;
        }

        var result = await inspector.GetDiffAsync(
            workspace.RootPath,
            new GitDiffRequest(
                BaseRef: baseRef,
                HeadRef: headRef,
                Commit: commit,
                WorktreePath: worktreePath,
                StagedOnly: stagedOnly,
                MergeBase: mergeBase,
                PathFilter: pathFilter,
                IncludePatch: includePatch,
                MaxPatchBytes: maxPatchBytes),
            cancellationToken);

        var baseUri = endpointOptions.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl).ToString().TrimEnd('/');
        var uiUrl = BuildDiffUrl(
            baseUri,
            workspaceKey,
            baseRef: commit is null ? baseRef : null,
            headRef: commit is null ? headRef : null,
            commit: commit,
            worktreePath: worktreePath,
            stagedOnly: stagedOnly,
            mergeBase: mergeBase,
            pathFilter: pathFilter,
            taskId: taskId);

        var matchedRules = result.Ok && result.Files.Count > 0
            ? await pathRules.MatchFilesAsync(workspace, result.Files.Select(f => f.Path), cancellationToken)
            : [];

        return JsonSerializer.Serialize(new
        {
            result.Ok,
            result.Error,
            workspaceKey,
            uiUrl,
            result.Mode,
            result.BaseRef,
            result.HeadRef,
            result.WorktreePath,
            result.PathFilter,
            result.TotalFiles,
            result.TotalAdditions,
            result.TotalDeletions,
            result.Truncated,
            matchedRules,
            files = result.Files
        }, CyberdyneJson.Compact);
    }

    internal static AgentTask? FindBoundTask(IReadOnlyList<AgentTask> tasks, GitWorktreeStatus wt)
    {
        var normalizedPath = NormalizePath(wt.Path);
        return tasks
            .OrderByDescending(t => t.State != TaskLeaseStates.Completed)
            .ThenByDescending(t => t.UpdatedAt)
            .FirstOrDefault(t =>
                (!string.IsNullOrWhiteSpace(t.Worktree?.Path)
                    && string.Equals(NormalizePath(t.Worktree.Path), normalizedPath, StringComparison.OrdinalIgnoreCase))
                || (!wt.IsMain
                    && !string.IsNullOrWhiteSpace(wt.Branch)
                    && string.Equals(t.Worktree?.Branch, wt.Branch, StringComparison.OrdinalIgnoreCase)));
    }

    internal static string BuildDiffUrl(
        string baseUri,
        string workspaceKey,
        string? baseRef = null,
        string? headRef = null,
        string? commit = null,
        string? worktreePath = null,
        bool stagedOnly = false,
        bool mergeBase = false,
        string? pathFilter = null,
        string? taskId = null)
    {
        var url = $"{baseUri.TrimEnd('/')}/workspaces/{Uri.EscapeDataString(workspaceKey)}/diff";
        var query = new Dictionary<string, string?>();
        if (!string.IsNullOrWhiteSpace(baseRef)) query["base"] = baseRef.Trim();
        if (!string.IsNullOrWhiteSpace(headRef)) query["head"] = headRef.Trim();
        if (!string.IsNullOrWhiteSpace(commit)) query["commit"] = commit.Trim();
        if (!string.IsNullOrWhiteSpace(worktreePath)) query["worktree"] = worktreePath.Trim();
        if (stagedOnly) query["staged"] = "1";
        if (mergeBase) query["mergeBase"] = "1";
        if (!string.IsNullOrWhiteSpace(pathFilter)) query["path"] = pathFilter.Trim();
        if (!string.IsNullOrWhiteSpace(taskId)) query["taskId"] = taskId.Trim();

        return query.Count == 0 ? url : QueryHelpers.AddQueryString(url, query);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }
}
