using Cyberdyne.Mcp;

namespace Cyberdyne.Workflows;

/// <summary>
/// Durable cursor reads and real-time wait over <c>agent_task_events</c>.
/// Backs <c>GET /workspaces/{workspaceKey}/events/wait</c>, <c>GET /workspaces/{workspaceKey}/events</c> (SSE),
/// <c>cyberdyne wait</c>, and <c>cyberdyne watch</c>.
/// </summary>
public sealed partial class TaskLeaseStore
{
    public const int DefaultEventBatchSize = 50;
    public const int MaxEventBatchSize = 500;

    /// <summary>Returns the highest durable <c>event_id</c> recorded in this workspace, or 0 when empty.</summary>
    public async Task<long> GetLatestEventCursorAsync(string workspaceKey, CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);

        await using var connection = await TryOpenForReadAsync(workspaceKey, cancellationToken);
        if (connection is null)
        {
            return 0;
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select coalesce(max(event_id), 0)
            from agent_task_events
            where workspace_key = $workspace_key;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        var scalar = await command.ExecuteScalarAsync(cancellationToken);
        return scalar is null or DBNull ? 0 : Convert.ToInt64(scalar);
    }

    /// <summary>Reads durable task events strictly after <paramref name="afterCursor"/> in ascending cursor order.</summary>
    public async Task<IReadOnlyList<WorkspaceEvent>> ListEventsAfterAsync(
        string workspaceKey,
        long afterCursor,
        int limit = DefaultEventBatchSize,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        var clampedLimit = Math.Clamp(limit, 1, MaxEventBatchSize);

        await using var connection = await TryOpenForReadAsync(workspaceKey, cancellationToken);
        if (connection is null)
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select
                e.task_id,
                t.title,
                t.state,
                t.required_agent_key,
                e.event_id,
                e.action,
                e.actor_id,
                e.agent_key,
                e.from_state,
                e.to_state,
                e.payload_json,
                e.created_at
            from agent_task_events e
            left join agent_tasks t
                on t.workspace_key = e.workspace_key and t.task_id = e.task_id
            where e.workspace_key = $workspace_key and e.event_id > $after_cursor
            order by e.event_id asc
            limit $limit;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$after_cursor", Math.Max(0, afterCursor));
        command.Parameters.AddWithValue("$limit", clampedLimit);

        var events = new List<WorkspaceEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var taskId = reader.GetString(0);
            var taskTitle = reader.IsDBNull(1) ? null : reader.GetString(1);
            var taskState = reader.IsDBNull(2) ? null : reader.GetString(2);
            var requiredAgentKey = reader.IsDBNull(3) ? null : reader.GetString(3);
            var taskEvent = ReadEventFromReader(reader, offset: 4);
            events.Add(WorkspaceEvent.FromTaskEventRow(
                workspaceKey,
                taskId,
                taskTitle,
                taskState,
                requiredAgentKey,
                taskEvent));
        }

        return events;
    }

    /// <summary>
    /// Waits until at least one workspace event matching <paramref name="filter"/> occurs after
    /// <paramref name="afterCursor"/>, or until <paramref name="timeout"/> elapses.
    /// When <paramref name="afterCursor"/> is null, waiting begins from the current latest cursor.
    /// </summary>
    public async Task<WorkspaceEventBatch> WaitForEventsAsync(
        string workspaceKey,
        WorkspaceEventFilter? filter,
        long? afterCursor,
        TimeSpan timeout,
        int maxEvents = DefaultEventBatchSize,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        var effectiveFilter = filter ?? WorkspaceEventFilter.Empty;
        var clampedMax = Math.Clamp(maxEvents, 1, MaxEventBatchSize);

        var watchedUri = string.IsNullOrWhiteSpace(effectiveFilter.TaskId)
            ? ResourceChangeNotifier.TasksBoardUri
            : ResourceChangeNotifier.TaskUri(effectiveFilter.TaskId.Trim());

        // Subscribe before reading cursor/events so no event between read and wait is ever missed.
        using var subscription = _notifier?.Subscribe(workspaceKey, [watchedUri]);
        using var timeoutCts = new CancellationTokenSource(ClampWait(timeout), _timeProvider);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var cursor = afterCursor is long explicitCursor
            ? Math.Max(0, explicitCursor)
            : await GetLatestEventCursorAsync(workspaceKey, cancellationToken);

        while (true)
        {
            var matched = new List<WorkspaceEvent>();
            while (matched.Count < clampedMax)
            {
                var raw = await ListEventsAfterAsync(workspaceKey, cursor, clampedMax, cancellationToken);
                if (raw.Count == 0)
                {
                    break;
                }

                cursor = raw[^1].Cursor;
                foreach (var ev in raw)
                {
                    if (effectiveFilter.Matches(ev))
                    {
                        matched.Add(ev);
                        if (matched.Count >= clampedMax)
                        {
                            break;
                        }
                    }
                }

                if (raw.Count < clampedMax)
                {
                    break;
                }
            }

            if (matched.Count > 0)
            {
                return new WorkspaceEventBatch(cursor, Matched: true, matched);
            }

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
                return new WorkspaceEventBatch(cursor, Matched: false, []);
            }
        }
    }
}
