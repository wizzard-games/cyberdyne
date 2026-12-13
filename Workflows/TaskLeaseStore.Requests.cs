using System.Text.Json;
using Cyberdyne.Storage;
using Microsoft.Data.Sqlite;

namespace Cyberdyne.Workflows;

/// <summary>
/// Generic Input Requests on Tasks (wiki/specs/design-sign-off.md): an agent holding the task lease
/// asks a structured question with typed fields and optional attachments, and the user (or another
/// actor when not human-only) submits a final answer.
/// </summary>
public sealed partial class TaskLeaseStore
{
    public async Task<TaskInputRequest> CreateInputRequestAsync(
        string workspaceKey,
        string taskId,
        string leaseToken,
        string prompt,
        IReadOnlyList<TaskInputField> fields,
        IReadOnlyList<string>? attachmentIds = null,
        bool humanOnly = false,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        leaseToken = TaskLeaseValidation.RequireText(leaseToken, "Lease token is required.");
        prompt = TaskLeaseValidation.RequireText(prompt, "Prompt is required.");

        var normalizedFields = TaskLeaseValidation.NormalizeFields(fields);
        var normalizedAttachmentIds = (attachmentIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var now = _timeProvider.GetUtcNow();
        var requestId = $"req-{Guid.NewGuid():N}"[..16];

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        TaskLeaseValidation.RequireActiveLease(existing, leaseToken);

        if (normalizedAttachmentIds.Length > 0)
        {
            var known = existing.Attachments.Select(a => a.AttachmentId).ToHashSet(StringComparer.Ordinal);
            var unknown = normalizedAttachmentIds.FirstOrDefault(id => !known.Contains(id));
            if (unknown is not null)
            {
                throw new ArgumentException($"Unknown attachmentId '{unknown}' on task '{taskId}'.");
            }
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText =
                """
                insert into agent_task_requests(
                    workspace_key, task_id, request_id, prompt, fields_json, attachment_ids_json,
                    human_only, state, asked_by, agent_key, created_at)
                values (
                    $workspace_key, $task_id, $request_id, $prompt, $fields_json, $attachment_ids_json,
                    $human_only, $state, $asked_by, $agent_key, $created_at);
                """;
            insert.Parameters.AddWithValue("$workspace_key", workspaceKey);
            insert.Parameters.AddWithValue("$task_id", existing.TaskId);
            insert.Parameters.AddWithValue("$request_id", requestId);
            insert.Parameters.AddWithValue("$prompt", prompt);
            insert.Parameters.AddWithValue("$fields_json", JsonSerializer.Serialize(normalizedFields, CyberdyneJson.Compact));
            insert.Parameters.AddWithValue("$attachment_ids_json", JsonSerializer.Serialize(normalizedAttachmentIds, CyberdyneJson.Compact));
            insert.Parameters.AddWithValue("$human_only", humanOnly ? 1 : 0);
            insert.Parameters.AddWithValue("$state", TaskInputRequestStates.Open);
            insert.Parameters.AddWithValue("$asked_by", (object?)existing.Lease?.Holder ?? DBNull.Value);
            insert.Parameters.AddWithValue("$agent_key", (object?)existing.Lease?.AgentKey ?? DBNull.Value);
            insert.Parameters.AddWithValue("$created_at", now.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await TouchTaskAsync(connection, tx, workspaceKey, existing.TaskId, now, cancellationToken);
        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            existing.TaskId,
            "input_ask",
            existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            existing.State,
            existing.State,
            JsonSerializer.SerializeToElement(
                new
                {
                    requestId,
                    prompt,
                    fieldCount = normalizedFields.Count,
                    attachmentIds = normalizedAttachmentIds,
                    humanOnly
                },
                CyberdyneJson.Compact),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, existing.TaskId);
        return new TaskInputRequest(
            requestId,
            existing.TaskId,
            prompt,
            normalizedFields,
            normalizedAttachmentIds,
            humanOnly,
            TaskInputRequestStates.Open,
            existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            now);
    }

    public async Task<TaskInputRequest> AnswerInputRequestAsync(
        string workspaceKey,
        string taskId,
        string requestId,
        IReadOnlyDictionary<string, string> values,
        string actorId,
        bool fromMcp = false,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        requestId = TaskLeaseValidation.RequireText(requestId, "Request id is required.");
        actorId = TaskLeaseValidation.RequireText(actorId, "Actor id is required.");
        ArgumentNullException.ThrowIfNull(values);

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        var request = existing.Requests.FirstOrDefault(r => string.Equals(r.RequestId, requestId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Input request '{requestId}' was not found on task '{taskId}'.");

        if (!request.IsOpen)
        {
            throw new InvalidOperationException($"Input request '{requestId}' is '{request.State}' and cannot be answered.");
        }

        if (fromMcp && request.HumanOnly)
        {
            throw new InvalidOperationException($"Input request '{requestId}' is human-only and must be answered in the UI.");
        }

        var normalizedValues = TaskLeaseValidation.ValidateAnswerValues(request.Fields, values);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText =
                """
                update agent_task_requests
                set state = $state,
                    answer_values_json = $answer_values_json,
                    answered_by = $answered_by,
                    answered_at = $answered_at
                where workspace_key = $workspace_key
                  and task_id = $task_id
                  and request_id = $request_id
                  and state = 'open';
                """;
            update.Parameters.AddWithValue("$state", TaskInputRequestStates.Answered);
            update.Parameters.AddWithValue("$answer_values_json", JsonSerializer.Serialize(normalizedValues, CyberdyneJson.Compact));
            update.Parameters.AddWithValue("$answered_by", actorId);
            update.Parameters.AddWithValue("$answered_at", now.ToString("O"));
            update.Parameters.AddWithValue("$workspace_key", workspaceKey);
            update.Parameters.AddWithValue("$task_id", existing.TaskId);
            update.Parameters.AddWithValue("$request_id", requestId);

            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Input request '{requestId}' was already answered.");
            }
        }

        await TouchTaskAsync(connection, tx, workspaceKey, existing.TaskId, now, cancellationToken);
        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            existing.TaskId,
            "input_answer",
            actorId,
            agentKey: null,
            existing.State,
            existing.State,
            JsonSerializer.SerializeToElement(
                new { requestId, values = normalizedValues },
                CyberdyneJson.Compact),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, request.TaskId);
        return request with
        {
            State = TaskInputRequestStates.Answered,
            Answer = new TaskInputAnswer(normalizedValues, actorId, now)
        };
    }

    public async Task<TaskInputRequest> WithdrawInputRequestAsync(
        string workspaceKey,
        string taskId,
        string requestId,
        string leaseToken,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        requestId = TaskLeaseValidation.RequireText(requestId, "Request id is required.");
        leaseToken = TaskLeaseValidation.RequireText(leaseToken, "Lease token is required.");

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        TaskLeaseValidation.RequireActiveLease(existing, leaseToken);

        var request = existing.Requests.FirstOrDefault(r => string.Equals(r.RequestId, requestId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Input request '{requestId}' was not found on task '{taskId}'.");

        if (!request.IsOpen)
        {
            throw new InvalidOperationException($"Input request '{requestId}' is '{request.State}' and cannot be withdrawn.");
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText =
                """
                update agent_task_requests
                set state = $state
                where workspace_key = $workspace_key
                  and task_id = $task_id
                  and request_id = $request_id
                  and state = 'open';
                """;
            update.Parameters.AddWithValue("$state", TaskInputRequestStates.Withdrawn);
            update.Parameters.AddWithValue("$workspace_key", workspaceKey);
            update.Parameters.AddWithValue("$task_id", existing.TaskId);
            update.Parameters.AddWithValue("$request_id", requestId);

            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Input request '{requestId}' is no longer open and cannot be withdrawn.");
            }
        }

        await TouchTaskAsync(connection, tx, workspaceKey, existing.TaskId, now, cancellationToken);
        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            existing.TaskId,
            "input_withdraw",
            existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            existing.State,
            existing.State,
            JsonSerializer.SerializeToElement(new { requestId }, CyberdyneJson.Compact),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, request.TaskId);
        return request with { State = TaskInputRequestStates.Withdrawn };
    }

    private static async Task<IReadOnlyList<TaskInputRequest>> ReadRequestsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            select request_id, prompt, fields_json, attachment_ids_json, human_only,
                   state, asked_by, agent_key, answer_values_json, answered_by, answered_at, created_at
            from agent_task_requests
            where workspace_key = $workspace_key and task_id = $task_id
            order by created_at desc, rowid desc;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);

        var requests = new List<TaskInputRequest>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            requests.Add(ReadRequestFromReader(reader, taskId, offset: 0));
        }

        return requests;
    }

    private static async Task<Dictionary<string, List<TaskInputRequest>>> ReadRequestsBatchAsync(
        SqliteConnection connection,
        string workspaceKey,
        IReadOnlyList<string> taskIds,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var inClause = AddTaskIdInClause(command, taskIds);
        command.CommandText =
            $"""
            select task_id, request_id, prompt, fields_json, attachment_ids_json, human_only,
                   state, asked_by, agent_key, answer_values_json, answered_by, answered_at, created_at
            from agent_task_requests
            where workspace_key = $workspace_key and task_id in {inClause}
            order by created_at desc, rowid desc;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);

        var byTask = new Dictionary<string, List<TaskInputRequest>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            if (!byTask.TryGetValue(id, out var list))
            {
                list = [];
                byTask[id] = list;
            }

            list.Add(ReadRequestFromReader(reader, id, offset: 1));
        }

        return byTask;
    }

    private static TaskInputRequest ReadRequestFromReader(SqliteDataReader reader, string taskId, int offset)
    {
        var fields = JsonSerializer.Deserialize<List<TaskInputField>>(reader.GetString(offset + 2), CyberdyneJson.Compact) ?? [];
        var attachmentIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(offset + 3), CyberdyneJson.Compact) ?? [];

        TaskInputAnswer? answer = null;
        if (!reader.IsDBNull(offset + 8) && !reader.IsDBNull(offset + 9) && !reader.IsDBNull(offset + 10))
        {
            var answerValues = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(offset + 8), CyberdyneJson.Compact)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            answer = new TaskInputAnswer(
                answerValues,
                reader.GetString(offset + 9),
                TaskLeaseValidation.ParseTimestamp(reader.GetString(offset + 10)));
        }

        return new TaskInputRequest(
            reader.GetString(offset),
            taskId,
            reader.GetString(offset + 1),
            fields,
            attachmentIds,
            reader.GetInt32(offset + 4) != 0,
            reader.GetString(offset + 5),
            reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
            reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
            TaskLeaseValidation.ParseTimestamp(reader.GetString(offset + 11)),
            answer);
    }
}
