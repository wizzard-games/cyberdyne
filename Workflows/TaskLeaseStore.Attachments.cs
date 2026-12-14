using System.Security.Cryptography;
using System.Text.Json;
using Cyberdyne.Storage;
using Microsoft.Data.Sqlite;

namespace Cyberdyne.Workflows;

/// <summary>
/// Task attachments: screenshots, logs, and other files attached to a task. Metadata rows live in
/// <c>agent_task_attachments</c> next to the task; the bytes live at
/// <c>{dataRoot}/workspaces/{workspaceKey}/attachments/{taskId}/{attachmentId}</c>. Every add and
/// remove appends an audit event, like any other task change.
/// </summary>
public sealed partial class TaskLeaseStore
{
    public const long MaxAttachmentBytes = 20L * 1024 * 1024;
    public const int MaxAttachmentFileNameLength = 200;

    public async Task<TaskAttachment> AddAttachmentAsync(
        string workspaceKey,
        string taskId,
        string fileName,
        Stream content,
        string? contentType = null,
        string? description = null,
        string? actorId = null,
        string? role = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        role = TaskAttachmentRoles.Normalize(role);
        fileName = TaskLeaseValidation.NormalizeAttachmentFileName(fileName);
        var resolvedContentType = TaskAttachmentContentTypes.Resolve(fileName, contentType);
        description = TaskLeaseValidation.Clean(description);
        actorId = TaskLeaseValidation.Clean(actorId);

        var attachmentId = $"att-{Guid.NewGuid():N}"[..16];
        var path = AttachmentPath(workspaceKey, taskId, attachmentId);
        var taskDir = Path.GetDirectoryName(path)!;

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);

        // Verify the task exists before creating directories or writing bytes to disk.
        if (!await TaskExistsAsync(connection, workspaceKey, taskId, cancellationToken))
        {
            throw new InvalidOperationException($"Task '{taskId}' was not found.");
        }

        Directory.CreateDirectory(taskDir);
        var tempPath = Path.Combine(taskDir, $".{attachmentId}.{Guid.NewGuid():N}.tmp");
        var committed = false;
        try
        {
            var (sizeBytes, sha256) = await CopyWithLimitAsync(content, tempPath, cancellationToken);
            File.Move(tempPath, path, overwrite: false);

            var now = _timeProvider.GetUtcNow();
            await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

            var task = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
                ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText =
                    """
                    insert into agent_task_attachments(
                        workspace_key, task_id, attachment_id, file_name, content_type, size_bytes, sha256,
                        description, added_by, created_at, role)
                    values (
                        $workspace_key, $task_id, $attachment_id, $file_name, $content_type, $size_bytes, $sha256,
                        $description, $added_by, $created_at, $role);
                    """;
                insert.Parameters.AddWithValue("$workspace_key", workspaceKey);
                insert.Parameters.AddWithValue("$task_id", task.TaskId);
                insert.Parameters.AddWithValue("$attachment_id", attachmentId);
                insert.Parameters.AddWithValue("$file_name", fileName);
                insert.Parameters.AddWithValue("$content_type", resolvedContentType);
                insert.Parameters.AddWithValue("$size_bytes", sizeBytes);
                insert.Parameters.AddWithValue("$sha256", sha256);
                insert.Parameters.AddWithValue("$description", (object?)description ?? DBNull.Value);
                insert.Parameters.AddWithValue("$added_by", (object?)actorId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$created_at", now.ToString("O"));
                insert.Parameters.AddWithValue("$role", role);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await TouchTaskAsync(connection, tx, workspaceKey, task.TaskId, now, cancellationToken);
            await AppendEventAsync(
                connection,
                tx,
                workspaceKey,
                task.TaskId,
                "attachment_add",
                actorId,
                agentKey: null,
                task.State,
                task.State,
                JsonSerializer.SerializeToElement(
                    new { attachmentId, fileName, contentType = resolvedContentType, sizeBytes, sha256, role },
                    CyberdyneJson.Indented),
                now,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            committed = true;
            _notifier?.NotifyTaskChanged(workspaceKey, taskId);
            return new TaskAttachment(
                attachmentId,
                task.TaskId,
                fileName,
                resolvedContentType,
                sizeBytes,
                sha256,
                description,
                actorId,
                now,
                role);
        }
        finally
        {
            if (!committed)
            {
                TryDeleteFile(tempPath);
                TryDeleteFile(path);
                TryDeleteEmptyDirectory(taskDir);
            }
        }
    }

    public async Task<TaskAttachment?> GetAttachmentAsync(
        string workspaceKey,
        string taskId,
        string attachmentId,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey) || string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(attachmentId))
        {
            return null;
        }

        await using var connection = await TryOpenForReadAsync(workspaceKey, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        var attachments = await ReadAttachmentsAsync(
            connection,
            transaction: null,
            workspaceKey,
            taskId.Trim(),
            cancellationToken,
            attachmentId.Trim());
        return attachments.Count == 0 ? null : attachments[0];
    }

    /// <summary>Opens the stored bytes of an attachment, or returns null when the attachment or its file is missing.</summary>
    public async Task<(TaskAttachment Attachment, Stream Content)?> OpenAttachmentAsync(
        string workspaceKey,
        string taskId,
        string attachmentId,
        CancellationToken cancellationToken = default)
    {
        var attachment = await GetAttachmentAsync(workspaceKey, taskId, attachmentId, cancellationToken);
        if (attachment is null)
        {
            return null;
        }

        var path = AttachmentPath(workspaceKey, attachment.TaskId, attachment.AttachmentId);
        if (!File.Exists(path))
        {
            return null;
        }

        Stream stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            81920,
            useAsync: true);
        return (attachment, stream);
    }

    public async Task<bool> RemoveAttachmentAsync(
        string workspaceKey,
        string taskId,
        string attachmentId,
        string? actorId = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        attachmentId = TaskLeaseValidation.RequireText(attachmentId, "Attachment id is required.");
        actorId = TaskLeaseValidation.Clean(actorId);

        var now = _timeProvider.GetUtcNow();
        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var task = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken);
        var attachment = task?.Attachments.FirstOrDefault(a => a.AttachmentId == attachmentId);
        if (task is null || attachment is null)
        {
            return false;
        }

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText =
                """
                delete from agent_task_attachments
                where workspace_key = $workspace_key and task_id = $task_id and attachment_id = $attachment_id;
                """;
            delete.Parameters.AddWithValue("$workspace_key", workspaceKey);
            delete.Parameters.AddWithValue("$task_id", taskId);
            delete.Parameters.AddWithValue("$attachment_id", attachmentId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await TouchTaskAsync(connection, tx, workspaceKey, taskId, now, cancellationToken);
        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            "attachment_remove",
            actorId,
            agentKey: null,
            task.State,
            task.State,
            JsonSerializer.SerializeToElement(new { attachmentId, attachment.FileName }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        var path = AttachmentPath(workspaceKey, taskId, attachmentId);
        TryDeleteFile(path);
        TryDeleteEmptyDirectory(Path.GetDirectoryName(path)!);
        return true;
    }

    private static async Task<bool> TaskExistsAsync(
        SqliteConnection connection,
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select 1
            from agent_tasks
            where workspace_key = $workspace_key and task_id = $task_id
            limit 1;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<IReadOnlyList<TaskAttachment>> ReadAttachmentsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken,
        string? attachmentId = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            select attachment_id, task_id, file_name, content_type, size_bytes, sha256, description, added_by, created_at, role
            from agent_task_attachments
            where workspace_key = $workspace_key
              and task_id = $task_id
              and ($attachment_id is null or attachment_id = $attachment_id)
            order by created_at, attachment_id;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$attachment_id", (object?)attachmentId ?? DBNull.Value);

        var attachments = new List<TaskAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            attachments.Add(ReadAttachmentFromReader(reader));
        }

        return attachments;
    }

    private static async Task<Dictionary<string, List<TaskAttachment>>> ReadAttachmentsBatchAsync(
        SqliteConnection connection,
        string workspaceKey,
        IReadOnlyList<string> taskIds,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var inClause = AddTaskIdInClause(command, taskIds);
        command.CommandText =
            $"""
            select attachment_id, task_id, file_name, content_type, size_bytes, sha256, description, added_by, created_at, role
            from agent_task_attachments
            where workspace_key = $workspace_key
              and task_id in {inClause}
            order by created_at, attachment_id;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);

        var byTask = new Dictionary<string, List<TaskAttachment>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var attachment = ReadAttachmentFromReader(reader);
            if (!byTask.TryGetValue(attachment.TaskId, out var list))
            {
                list = [];
                byTask[attachment.TaskId] = list;
            }

            list.Add(attachment);
        }

        return byTask;
    }

    private static TaskAttachment ReadAttachmentFromReader(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            TaskLeaseValidation.ParseTimestamp(reader.GetString(8)),
            reader.GetString(9));

    private static async Task TouchTaskAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workspaceKey,
        string taskId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "update agent_tasks set updated_at = $updated_at where workspace_key = $workspace_key and task_id = $task_id;";
        command.Parameters.AddWithValue("$updated_at", now.ToString("O"));
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<(long SizeBytes, string Sha256)> CopyWithLimitAsync(
        Stream content,
        string path,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > MaxAttachmentBytes)
                {
                    throw new ArgumentException($"Attachment exceeds the {MaxAttachmentBytes / (1024 * 1024)} MB limit.");
                }

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }

        if (total == 0)
        {
            TryDeleteFile(path);
            throw new ArgumentException("Attachment is empty.");
        }

        return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private string AttachmentPath(string workspaceKey, string taskId, string attachmentId)
    {
        // Both ids are slugs; checking here keeps a caller-supplied id from leaving the folder.
        if (!WorkspaceKeys.IsValid(taskId) || !WorkspaceKeys.IsValid(attachmentId))
        {
            throw new ArgumentException("Task or attachment id is invalid.");
        }

        return Path.Combine(_dataRoot, "workspaces", workspaceKey, "attachments", taskId, attachmentId);
    }

    private void TryDeleteAttachmentDirectory(string workspaceKey, string taskId)
    {
        // A task id that is not a slug cannot have attachments, and must not name a path.
        if (!WorkspaceKeys.IsValid(taskId))
        {
            return;
        }

        try
        {
            var directory = Path.Combine(_dataRoot, "workspaces", workspaceKey, "attachments", taskId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteEmptyDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
