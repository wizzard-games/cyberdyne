using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Workspaces;

public sealed record WorkspaceTaskCounts(
    int TotalTasks,
    int OpenCount,
    int InProgressCount,
    int AwaitingReviewCount,
    int ChangesRequestedCount,
    int ActiveLeaseCount,
    int ExpiredLeaseCount,
    int OpenRequestCount,
    int WorktreeCount)
{
    public static WorkspaceTaskCounts From(IReadOnlyList<AgentTask> tasks, int worktreeCount)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var open = 0;
        var inProgress = 0;
        var awaitingReview = 0;
        var changesRequested = 0;
        var activeLeases = 0;
        var expiredLeases = 0;
        var openRequests = 0;

        foreach (var task in tasks)
        {
            switch (task.State)
            {
                case TaskLeaseStates.Open:
                    open++;
                    break;
                case TaskLeaseStates.InProgress:
                    inProgress++;
                    break;
                case TaskLeaseStates.AwaitingReview:
                    awaitingReview++;
                    break;
                case TaskLeaseStates.ChangesRequested:
                    changesRequested++;
                    break;
            }

            if (task.HasActiveLease)
            {
                activeLeases++;
            }

            if (task.HasExpiredLease)
            {
                expiredLeases++;
            }

            openRequests += task.OpenRequestCount;
        }

        return new WorkspaceTaskCounts(
            TotalTasks: tasks.Count,
            OpenCount: open,
            InProgressCount: inProgress,
            AwaitingReviewCount: awaitingReview,
            ChangesRequestedCount: changesRequested,
            ActiveLeaseCount: activeLeases,
            ExpiredLeaseCount: expiredLeases,
            OpenRequestCount: openRequests,
            WorktreeCount: worktreeCount);
    }
}

public sealed record WorkspaceRollupItem(
    WorkspaceRecord Workspace,
    IReadOnlyList<AgentTask> Tasks,
    IReadOnlyList<WorktreeTaskSummary> Worktrees,
    WorkspaceTaskCounts Counts);

public sealed record AttentionTaskItem(
    WorkspaceRecord Workspace,
    AgentTask Task);

public sealed record WorkspacePortfolioRollup(
    IReadOnlyList<WorkspaceRollupItem> Workspaces,
    IReadOnlyList<AttentionTaskItem> AttentionTasks,
    int TotalOpenCount,
    int TotalInProgressCount,
    int TotalAwaitingReviewCount,
    int TotalActiveLeaseCount,
    int TotalOpenRequestCount,
    int TotalWorktreeCount);

public sealed class WorkspaceRollupService(WorkspaceStore store, TaskLeaseStore tasks)
{
    public const int DefaultTaskTake = 200;

    public async Task<WorkspaceRollupItem?> GetWorkspaceRollupAsync(
        string workspaceKey,
        CancellationToken cancellationToken = default)
    {
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        return workspace is null
            ? null
            : await GetWorkspaceRollupAsync(workspace, cancellationToken);
    }

    public async Task<WorkspaceRollupItem> GetWorkspaceRollupAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var workspaceTasks = await tasks.ListTasksAsync(workspace.Key, take: DefaultTaskTake, cancellationToken: cancellationToken);
        var worktrees = await tasks.ListWorktreesAsync(workspace.Key, cancellationToken);
        var counts = WorkspaceTaskCounts.From(workspaceTasks, worktrees.Count);

        return new WorkspaceRollupItem(workspace, workspaceTasks, worktrees, counts);
    }

    public async Task<WorkspacePortfolioRollup> GetPortfolioRollupAsync(
        int attentionLimit = 8,
        CancellationToken cancellationToken = default)
    {
        var workspaces = await store.ListWorkspacesAsync(cancellationToken);
        var items = new List<WorkspaceRollupItem>(workspaces.Count);

        foreach (var workspace in workspaces)
        {
            items.Add(await GetWorkspaceRollupAsync(workspace, cancellationToken));
        }

        return BuildPortfolio(items, attentionLimit);
    }

    public static WorkspacePortfolioRollup BuildPortfolio(
        IReadOnlyList<WorkspaceRollupItem> items,
        int attentionLimit = 8)
    {
        ArgumentNullException.ThrowIfNull(items);

        var totalOpen = 0;
        var totalInProgress = 0;
        var totalAwaitingReview = 0;
        var totalActiveLeases = 0;
        var totalOpenRequests = 0;
        var totalWorktrees = 0;
        var attention = new List<AttentionTaskItem>();

        foreach (var item in items)
        {
            totalOpen += item.Counts.OpenCount;
            totalInProgress += item.Counts.InProgressCount;
            totalAwaitingReview += item.Counts.AwaitingReviewCount;
            totalActiveLeases += item.Counts.ActiveLeaseCount;
            totalOpenRequests += item.Counts.OpenRequestCount;
            totalWorktrees += item.Counts.WorktreeCount;

            foreach (var task in item.Tasks)
            {
                if (NeedsAttention(task))
                {
                    attention.Add(new AttentionTaskItem(item.Workspace, task));
                }
            }
        }

        var orderedAttention = attention
            .OrderByDescending(item => item.Task.State == TaskLeaseStates.AwaitingReview)
            .ThenByDescending(item => item.Task.HasExpiredLease)
            .ThenByDescending(item => item.Task.UpdatedAt)
            .Take(Math.Max(0, attentionLimit))
            .ToArray();

        return new WorkspacePortfolioRollup(
            items,
            orderedAttention,
            totalOpen,
            totalInProgress,
            totalAwaitingReview,
            totalActiveLeases,
            totalOpenRequests,
            totalWorktrees);
    }

    public static bool NeedsAttention(AgentTask task) =>
        task.NeedsInput
        || task.State == TaskLeaseStates.AwaitingReview
        || task.State == TaskLeaseStates.ChangesRequested
        || task.HasExpiredLease;
}
