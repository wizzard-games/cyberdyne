using Cyberdyne.Workflows;

namespace Cyberdyne.Mcp;

/// <summary>
/// Shared task state transition dispatcher used by both <see cref="TaskWorkflowTools"/>
/// and <see cref="McpAppUiTools"/> so review, completion, lease release, and input answers
/// follow one implementation.
/// </summary>
internal static class TaskActionDispatcher
{
    public static Task<TaskActionResult> ReviewAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string reviewerId,
        bool accept,
        string? note,
        CancellationToken cancellationToken,
        string? projectLeaseToken = null)
    {
        if (!accept && string.IsNullOrWhiteSpace(note))
        {
            throw new ArgumentException("Feedback is required when requesting changes.");
        }

        return tasks.ReviewTaskAsync(
            workspaceKey,
            taskId,
            reviewerId,
            accept,
            note,
            projectLeaseToken,
            cancellationToken);
    }

    public static Task<TaskActionResult> CompleteAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string actorId,
        string? mergeCommit,
        string? note,
        CancellationToken cancellationToken) =>
        tasks.CompleteTaskAsync(
            workspaceKey,
            taskId,
            actorId,
            mergeCommit,
            note,
            cancellationToken);

    public static Task<TaskActionResult> ReleaseLeaseAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string? leaseToken,
        string? reason,
        bool force,
        string? actorId,
        string? handoffNote,
        CancellationToken cancellationToken) =>
        tasks.ReleaseLeaseAsync(
            workspaceKey,
            taskId,
            leaseToken,
            reason,
            force,
            actorId,
            handoffNote,
            cancellationToken);

    public static Task<TaskInputRequest> AnswerInputRequestAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string requestId,
        IReadOnlyDictionary<string, string> values,
        string actorId,
        bool fromMcp,
        CancellationToken cancellationToken) =>
        tasks.AnswerInputRequestAsync(
            workspaceKey,
            taskId,
            requestId,
            values,
            actorId,
            fromMcp,
            cancellationToken);

    public static async Task<string> DispatchUiActionAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string action,
        string actorId,
        string? note,
        string? mergeCommit,
        CancellationToken cancellationToken)
    {
        var normalizedAction = action.Trim().ToLowerInvariant();
        return normalizedAction switch
        {
            "refresh" => "",
            "approve" => (await ReviewAsync(
                tasks, workspaceKey, taskId, actorId, accept: true, note, cancellationToken)).Message,
            "reject" => (await ReviewAsync(
                tasks, workspaceKey, taskId, actorId, accept: false, note, cancellationToken)).Message,
            "complete" => (await CompleteAsync(
                tasks, workspaceKey, taskId, actorId, mergeCommit, note, cancellationToken)).Message,
            "release_lease" => (await ReleaseLeaseAsync(
                tasks, workspaceKey, taskId, leaseToken: null, note ?? "Released from MCP UI", force: true, actorId, handoffNote: null, cancellationToken)).Message,
            _ => throw new ArgumentException($"Unknown UI task action '{action}'.")
        };
    }
}
