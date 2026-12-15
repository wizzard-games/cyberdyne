using System.Text.Json;
using Cyberdyne.Mcp;

namespace Cyberdyne.Workflows;

/// <summary>
/// Canonical dotted event types emitted by Cyberdyne's workspace event stream.
/// Subscribers can match exact names or wildcard prefixes (for example <c>task.*</c>,
/// <c>task.review.*</c>, or <c>*</c>), so new event domains can be added without breaking clients.
/// </summary>
public static class WorkspaceEventTypes
{
    public const string TaskCreated = "task.created";
    public const string TaskClaimed = "task.claimed";
    public const string TaskCompleted = "task.completed";
    public const string TaskReviewSubmitted = "task.review.submitted";
    public const string TaskReviewAccepted = "task.review.accepted";
    public const string TaskReviewRejected = "task.review.rejected";
    public const string TaskAskCreated = "task.ask.created";
    public const string TaskAskAnswered = "task.ask.answered";
    public const string TaskAskWithdrawn = "task.ask.withdrawn";
    public const string TaskLeaseRenewed = "task.lease.renewed";
    public const string TaskLeaseReleased = "task.lease.released";
    public const string TaskLeaseForceReleased = "task.lease.force_released";
    public const string TaskLeaseTakenOver = "task.lease.taken_over";
    public const string TaskAttachmentAdded = "task.attachment.added";
    public const string TaskAttachmentRemoved = "task.attachment.removed";

    /// <summary>Maps an <c>agent_task_events.action</c> value to its dotted workspace event type.</summary>
    public static string FromTaskAction(string action) =>
        (action ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "task_create" => TaskCreated,
            "task_claim" => TaskClaimed,
            "task_complete" => TaskCompleted,
            "review_submit" => TaskReviewSubmitted,
            "review_accept" => TaskReviewAccepted,
            "review_reject" => TaskReviewRejected,
            "input_ask" => TaskAskCreated,
            "input_answer" => TaskAskAnswered,
            "input_withdraw" => TaskAskWithdrawn,
            "lease_renew" => TaskLeaseRenewed,
            "lease_release" => TaskLeaseReleased,
            "lease_force_release" => TaskLeaseForceReleased,
            "lease_takeover" => TaskLeaseTakenOver,
            "attachment_add" => TaskAttachmentAdded,
            "attachment_remove" => TaskAttachmentRemoved,
            var other when !string.IsNullOrEmpty(other) => $"task.{other}",
            _ => "task.unknown"
        };

    /// <summary>
    /// Matches a dotted event type against a pattern supporting <c>*</c> wildcards
    /// (for example <c>*</c>, <c>task.*</c>, <c>task.review.*</c>, or an exact name).
    /// </summary>
    public static bool MatchesPattern(string eventType, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var trimmed = pattern.Trim();
        if (trimmed == "*")
        {
            return true;
        }

        if (trimmed.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = trimmed[..^1]; // keep trailing dot
            return eventType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        if (trimmed.EndsWith('*'))
        {
            var prefix = trimmed[..^1];
            return eventType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(eventType, trimmed, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>One durable event emitted from a Cyberdyne workspace.</summary>
public sealed record WorkspaceEvent(
    long Cursor,
    string Type,
    string WorkspaceKey,
    string ResourceUri,
    string? TaskId,
    string? TaskTitle,
    string? TaskState,
    string? RequiredAgentKey,
    string? ActorId,
    string? AgentKey,
    string? FromState,
    string? ToState,
    JsonElement Payload,
    DateTimeOffset OccurredAt)
{
    public static WorkspaceEvent FromTaskEventRow(
        string workspaceKey,
        string taskId,
        string? taskTitle,
        string? taskState,
        string? requiredAgentKey,
        AgentTaskEvent taskEvent) =>
        new(
            taskEvent.EventId,
            WorkspaceEventTypes.FromTaskAction(taskEvent.Action),
            workspaceKey,
            ResourceChangeNotifier.TaskUri(taskId),
            taskId,
            taskTitle,
            taskState ?? taskEvent.ToState,
            requiredAgentKey,
            taskEvent.ActorId,
            taskEvent.AgentKey,
            taskEvent.FromState,
            taskEvent.ToState,
            taskEvent.Payload,
            taskEvent.CreatedAt);
}

/// <summary>Filter applied to workspace event waits and streams.</summary>
public sealed record WorkspaceEventFilter(
    IReadOnlyList<string>? EventPatterns = null,
    string? TaskId = null,
    string? State = null,
    string? AgentKey = null,
    string? ExcludeActor = null)
{
    public static WorkspaceEventFilter Empty { get; } = new();

    public bool Matches(WorkspaceEvent ev)
    {
        if (EventPatterns is { Count: > 0 } patterns)
        {
            var matched = false;
            foreach (var pattern in patterns)
            {
                if (WorkspaceEventTypes.MatchesPattern(ev.Type, pattern))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(TaskId)
            && !string.Equals(ev.TaskId, TaskId.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(State))
        {
            var expectedState = State.Trim();
            var matchesTo = string.Equals(ev.ToState, expectedState, StringComparison.OrdinalIgnoreCase);
            var matchesCurrent = string.Equals(ev.TaskState, expectedState, StringComparison.OrdinalIgnoreCase);
            if (!matchesTo && !matchesCurrent)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(AgentKey))
        {
            var expectedKey = AgentKey.Trim();
            var matchesRequired = string.Equals(ev.RequiredAgentKey, expectedKey, StringComparison.OrdinalIgnoreCase);
            var matchesEvent = string.Equals(ev.AgentKey, expectedKey, StringComparison.OrdinalIgnoreCase);
            if (!matchesRequired && !matchesEvent)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(ExcludeActor)
            && string.Equals(ev.ActorId, ExcludeActor.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>Parses a comma-separated list of event patterns into a normalized list.</summary>
    public static IReadOnlyList<string>? ParsePatterns(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var list = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return list.Length == 0 ? null : list;
    }
}

/// <summary>
/// Result of one long-poll <c>/events/wait</c> call. <see cref="Cursor"/> always advances to the
/// latest inspected event id so the caller can pass it back as <c>after</c> on the next poll.
/// </summary>
public sealed record WorkspaceEventBatch(
    long Cursor,
    bool Matched,
    IReadOnlyList<WorkspaceEvent> Events);
