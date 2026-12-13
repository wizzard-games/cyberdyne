using Cyberdyne.Mcp;

namespace Cyberdyne.Workflows;

/// <summary>
/// Long-poll wait on a Task until no human gate holds it: the review is decided and every open
/// Input Request is answered. <c>task_wait</c> (MCP) and <c>cyberdyne task wait</c> (CLI, over
/// <c>GET /workspaces/{workspaceKey}/tasks/{taskId}/wait</c>) both call it.
/// </summary>
public sealed partial class TaskLeaseStore
{
    /// <summary>The wait of one long-poll call, under the 60 s tool timeout some clients use.</summary>
    public const int DefaultWaitSeconds = 50;

    public const int MaxWaitSeconds = 86400;

    private static readonly TimeSpan PollIntervalWithoutNotifier = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Returns when no human gate holds the task (<see cref="TaskWaitResult.Settled"/> is true),
    /// or when <paramref name="timeout"/> runs out (<see cref="TaskWaitResult.Settled"/> is false).
    /// A task that no gate holds returns at once.
    /// </summary>
    public async Task<TaskWaitResult> WaitForHumanAsync(
        string workspaceKey,
        string taskId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");

        // Subscribe before the first read, so a decision between the read and the wait is not lost.
        using var subscription = _notifier?.Subscribe(workspaceKey, [ResourceChangeNotifier.TaskUri(taskId)]);
        using var timeoutCts = new CancellationTokenSource(ClampWait(timeout), _timeProvider);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var task = await RequireTaskAsync(workspaceKey, taskId, cancellationToken);
        var openAtStart = task.Requests.Where(r => r.IsOpen).Select(r => r.RequestId).ToHashSet(StringComparer.Ordinal);

        while (TaskWaitResult.GateOf(task) is not null)
        {
            try
            {
                if (subscription is null)
                {
                    await Task.Delay(PollIntervalWithoutNotifier, _timeProvider, waitCts.Token);
                }
                else
                {
                    await subscription.Reader.ReadAsync(waitCts.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                task = await RequireTaskAsync(workspaceKey, taskId, cancellationToken);
                return TaskWaitResult.Create(task, openAtStart);
            }

            task = await RequireTaskAsync(workspaceKey, taskId, cancellationToken);
        }

        return TaskWaitResult.Create(task, openAtStart);
    }

    private static TimeSpan ClampWait(TimeSpan timeout) =>
        TimeSpan.FromSeconds(Math.Clamp(timeout.TotalSeconds, 1, MaxWaitSeconds));

    private async Task<AgentTask> RequireTaskAsync(string workspaceKey, string taskId, CancellationToken cancellationToken) =>
        await GetTaskAsync(workspaceKey, taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
}

public static class TaskWaitGates
{
    /// <summary>The task is <c>awaiting_review</c>: a reviewer must accept or reject it.</summary>
    public const string Review = "review";

    /// <summary>The task has an open Input Request: someone must answer it.</summary>
    public const string Input = "input";
}

/// <summary>
/// The outcome of a wait. <see cref="Settled"/> false means the wait timed out and
/// <see cref="WaitingOn"/> names the gate that still holds the task: call the wait again.
/// </summary>
public sealed record TaskWaitResult(
    string TaskId,
    string State,
    bool Settled,
    string? WaitingOn,
    string? Feedback,
    string? ReviewedBy,
    IReadOnlyList<TaskWaitAnswer> Answers,
    string Next)
{
    public string Resource => TaskLeaseValidation.TaskResourceUri(TaskId);

    public static string? GateOf(AgentTask task) =>
        task.State == TaskLeaseStates.AwaitingReview ? TaskWaitGates.Review
        : task.NeedsInput ? TaskWaitGates.Input
        : null;

    /// <param name="openAtStart">Input Requests open when the wait began: the answers to these are returned.</param>
    public static TaskWaitResult Create(AgentTask task, IReadOnlySet<string> openAtStart)
    {
        var gate = GateOf(task);
        var answers = task.Requests
            .Where(r => openAtStart.Contains(r.RequestId) && !r.IsOpen)
            .Select(r => new TaskWaitAnswer(r.RequestId, r.State, r.Answer?.Values, r.Answer?.AnsweredBy))
            .ToList();

        return new TaskWaitResult(
            task.TaskId,
            task.State,
            Settled: gate is null,
            WaitingOn: gate,
            task.Review?.Feedback,
            task.Review?.ReviewedBy,
            answers,
            NextStep(task.State, gate));
    }

    private static string NextStep(string state, string? gate) => gate switch
    {
        TaskWaitGates.Review => "Still awaiting review. Call the wait again.",
        TaskWaitGates.Input => "An Input Request is still open. Call the wait again.",
        _ => state switch
        {
            TaskLeaseStates.Approved => "Approved. Act on the feedback, if any, then finish the task.",
            TaskLeaseStates.ChangesRequested => "Changes requested. Re-claim the task with task_claim and act on the feedback.",
            _ => "Nothing waits for a human. Continue the task."
        }
    };
}

/// <summary>An Input Request that was open when the wait began and is now answered or withdrawn.</summary>
public sealed record TaskWaitAnswer(
    string RequestId,
    string State,
    IReadOnlyDictionary<string, string>? Values,
    string? AnsweredBy);
