using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Rules;

/// <summary>
/// Evaluates <c>rules.json</c> Task gates and builds diff + matched path-rule context on demand.
/// </summary>
public static class TaskGateEvaluator
{
    public static async Task EnforceAsync(
        CyberdyneRulesEngine? rulesEngine,
        WorkspaceStore? workspaceStore,
        GitRepoInspector? inspector,
        KnowledgePathRuleService? pathRules,
        string workspaceKey,
        string workflowName,
        RuleCallerContext caller,
        AgentTask? task,
        RuleTaskContext? taskOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (rulesEngine is null || workspaceStore is null || task is null)
        {
            return;
        }

        var workspace = await workspaceStore.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return;
        }

        var taskContext = taskOverride ?? RuleTaskContext.FromTask(task);
        var diffContext = await BuildDiffContextAsync(
            workspace,
            taskContext.WorktreePath ?? task.Worktree?.Path,
            task.Worktree?.BaseSha,
            taskContext.Branch ?? task.Worktree?.HeadSha ?? task.Worktree?.Branch,
            inspector,
            pathRules,
            cancellationToken);

        var evaluation = await rulesEngine.EvaluateGateAsync(
            workspace,
            workflowName,
            caller,
            taskContext,
            diffContext,
            cancellationToken);

        if (!evaluation.Allowed)
        {
            throw new InvalidOperationException(string.Join(" ", evaluation.Denials.Select(d => d.Message)));
        }
    }

    public static async Task<RuleDiffContext> BuildDiffContextAsync(
        WorkspaceRecord workspace,
        string? worktreePath,
        string? baseSha,
        string? headRef,
        GitRepoInspector? inspector,
        KnowledgePathRuleService? pathRules,
        CancellationToken cancellationToken = default)
    {
        if (inspector is null || string.IsNullOrWhiteSpace(workspace.RootPath))
        {
            return RuleDiffContext.Empty;
        }

        var resolvedWorktree = !string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath)
            ? worktreePath
            : null;
        if (resolvedWorktree is null && string.IsNullOrWhiteSpace(baseSha) && string.IsNullOrWhiteSpace(headRef))
        {
            return RuleDiffContext.Empty;
        }

        GitDiffResult diff;
        try
        {
            diff = await inspector.GetDiffAsync(
                workspace.RootPath,
                new GitDiffRequest(
                    BaseRef: baseSha,
                    HeadRef: headRef,
                    WorktreePath: resolvedWorktree,
                    IncludePatch: false),
                cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return RuleDiffContext.Empty;
        }

        if (!diff.Ok || diff.Files.Count == 0)
        {
            return RuleDiffContext.Empty;
        }

        var filePaths = diff.Files.Select(f => f.Path).ToArray();
        var matched = pathRules is null
            ? []
            : await pathRules.MatchFilesAsync(workspace, filePaths, cancellationToken);

        return new RuleDiffContext(
            filePaths,
            diff.TotalFiles,
            diff.TotalAdditions,
            diff.TotalDeletions,
            matched
                .Select(m => new RuleMatchedPathRule(
                    m.DocumentId,
                    m.Title,
                    m.ReviewPolicy,
                    m.AgentPrompt,
                    m.Patterns.ToArray(),
                    m.MatchedFiles.ToArray()))
                .ToArray());
    }
}
