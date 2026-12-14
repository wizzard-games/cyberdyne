using System.Globalization;
using System.Text.Json;
using Cyberdyne.Storage;
using Microsoft.Data.Sqlite;

namespace Cyberdyne.Knowledge;

public sealed class KnowledgeSuggestionStore
{
    private readonly CyberdyneStorageOptions _storageOptions;
    private readonly KnowledgeMutationService _mutations;
    private readonly TimeProvider _timeProvider;

    public KnowledgeSuggestionStore(
        CyberdyneStorageOptions storageOptions,
        KnowledgeMutationService mutations,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentNullException.ThrowIfNull(mutations);
        _storageOptions = storageOptions;
        _mutations = mutations;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string GetDatabasePath(string workspaceKey) =>
        Path.Combine(_storageOptions.DataRoot, "workspaces", workspaceKey, "knowledge-suggestions.sqlite");

    public async Task<KnowledgeSuggestionCreateResult> CreateAsync(
        WorkspaceRecord workspace,
        string libraryKey,
        string relativePath,
        string? markdown = null,
        IReadOnlyList<KnowledgePatchEdit>? edits = null,
        bool delete = false,
        string? summary = null,
        string? author = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var modeCount = (markdown is not null ? 1 : 0)
            + (edits is { Count: > 0 } ? 1 : 0)
            + (delete ? 1 : 0);
        if (modeCount != 1)
        {
            return new KnowledgeSuggestionCreateResult(
                false,
                Error: "Provide exactly one of: markdown (write), edits (patch), or delete=true.");
        }

        if (!_mutations.TryResolveWritableTarget(workspace, libraryKey, relativePath, out var target, out var error))
        {
            return new KnowledgeSuggestionCreateResult(false, Error: error);
        }

        var fileExists = File.Exists(target!.FullPath);
        var currentContent = fileExists
            ? await File.ReadAllTextAsync(target.FullPath, cancellationToken)
            : null;
        var baseHash = currentContent is not null ? KnowledgeHasher.HashText(currentContent) : null;

        string kind;
        KnowledgeValidationResult? validation = null;
        IReadOnlyList<KnowledgePatchEdit> storedEdits = [];
        string? storedMarkdown = null;

        if (delete)
        {
            if (!fileExists)
            {
                return new KnowledgeSuggestionCreateResult(
                    false,
                    Error: $"Document '{target.Root.LibraryKey}:{target.RelativePath}' does not exist.");
            }

            kind = KnowledgeSuggestionKinds.Delete;
        }
        else if (edits is { Count: > 0 })
        {
            if (!fileExists || currentContent is null)
            {
                return new KnowledgeSuggestionCreateResult(
                    false,
                    Error: $"Document '{target.Root.LibraryKey}:{target.RelativePath}' does not exist; use markdown (write) to suggest a new file.");
            }

            var patched = KnowledgePatchEngine.Apply(currentContent, edits);
            if (!patched.Applied || patched.Content is null)
            {
                return new KnowledgeSuggestionCreateResult(false, Error: patched.Error ?? "Patch failed to apply.");
            }

            validation = _mutations.ValidateForTarget(patched.Content, target, workspace.Knowledge?.StrictValidation ?? false);
            if (KnowledgeMutationService.HasBlockingValidationErrors(validation))
            {
                return new KnowledgeSuggestionCreateResult(
                    false,
                    Error: KnowledgeMutationService.FormatValidationError(validation),
                    Validation: validation);
            }

            kind = KnowledgeSuggestionKinds.Patch;
            storedEdits = edits.ToArray();
        }
        else
        {
            validation = _mutations.ValidateForTarget(markdown!, target, workspace.Knowledge?.StrictValidation ?? false);
            if (KnowledgeMutationService.HasBlockingValidationErrors(validation))
            {
                return new KnowledgeSuggestionCreateResult(
                    false,
                    Error: KnowledgeMutationService.FormatValidationError(validation),
                    Validation: validation);
            }

            kind = KnowledgeSuggestionKinds.Write;
            storedMarkdown = markdown;
        }

        var now = _timeProvider.GetUtcNow();
        var suggestion = new KnowledgeSuggestion(
            SuggestionId: $"sug-{Guid.NewGuid():N}"[..12],
            WorkspaceKey: workspace.Key,
            LibraryKey: target.Root.LibraryKey,
            RelativePath: target.RelativePath,
            Kind: kind,
            Summary: string.IsNullOrWhiteSpace(summary) ? null : summary.Trim(),
            Author: string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            Markdown: storedMarkdown,
            Edits: storedEdits,
            BaseHash: baseHash,
            Status: KnowledgeSuggestionStatuses.Pending,
            ResolutionNote: null,
            CreatedUtc: now,
            ResolvedUtc: null);

        await using var connection = await OpenConnectionAsync(workspace.Key, cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO knowledge_suggestions (
                suggestion_id, workspace_key, library_key, relative_path, kind,
                summary, author, markdown, edits_json, base_hash,
                status, resolution_note, created_utc, resolved_utc
            ) VALUES (
                $id, $workspaceKey, $libraryKey, $relativePath, $kind,
                $summary, $author, $markdown, $editsJson, $baseHash,
                $status, $resolutionNote, $createdUtc, $resolvedUtc
            );
            """;
        cmd.Parameters.AddWithValue("$id", suggestion.SuggestionId);
        cmd.Parameters.AddWithValue("$workspaceKey", suggestion.WorkspaceKey);
        cmd.Parameters.AddWithValue("$libraryKey", suggestion.LibraryKey);
        cmd.Parameters.AddWithValue("$relativePath", suggestion.RelativePath);
        cmd.Parameters.AddWithValue("$kind", suggestion.Kind);
        cmd.Parameters.AddWithValue("$summary", (object?)suggestion.Summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$author", (object?)suggestion.Author ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$markdown", (object?)suggestion.Markdown ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$editsJson", storedEdits.Count == 0
            ? DBNull.Value
            : JsonSerializer.Serialize(storedEdits, CyberdyneJson.Compact));
        cmd.Parameters.AddWithValue("$baseHash", (object?)suggestion.BaseHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", suggestion.Status);
        cmd.Parameters.AddWithValue("$resolutionNote", DBNull.Value);
        cmd.Parameters.AddWithValue("$createdUtc", suggestion.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$resolvedUtc", DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        return new KnowledgeSuggestionCreateResult(true, Suggestion: suggestion, Validation: validation);
    }

    public async Task<IReadOnlyList<KnowledgeSuggestion>> ListAsync(
        string workspaceKey,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var dbPath = GetDatabasePath(workspaceKey);
        if (!File.Exists(dbPath))
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(workspaceKey, cancellationToken);
        await using var cmd = connection.CreateCommand();
        if (string.IsNullOrWhiteSpace(status))
        {
            cmd.CommandText =
                """
                SELECT suggestion_id, workspace_key, library_key, relative_path, kind,
                       summary, author, markdown, edits_json, base_hash,
                       status, resolution_note, created_utc, resolved_utc
                FROM knowledge_suggestions
                ORDER BY
                    CASE status WHEN 'pending' THEN 0 ELSE 1 END,
                    created_utc DESC;
                """;
        }
        else
        {
            cmd.CommandText =
                """
                SELECT suggestion_id, workspace_key, library_key, relative_path, kind,
                       summary, author, markdown, edits_json, base_hash,
                       status, resolution_note, created_utc, resolved_utc
                FROM knowledge_suggestions
                WHERE status = $status
                ORDER BY created_utc DESC;
                """;
            cmd.Parameters.AddWithValue("$status", status.Trim().ToLowerInvariant());
        }

        var results = new List<KnowledgeSuggestion>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(ReadSuggestion(reader));
        }

        return results;
    }

    public async Task<KnowledgeSuggestion?> GetAsync(
        string workspaceKey,
        string suggestionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(suggestionId))
        {
            return null;
        }

        var dbPath = GetDatabasePath(workspaceKey);
        if (!File.Exists(dbPath))
        {
            return null;
        }

        await using var connection = await OpenConnectionAsync(workspaceKey, cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            SELECT suggestion_id, workspace_key, library_key, relative_path, kind,
                   summary, author, markdown, edits_json, base_hash,
                   status, resolution_note, created_utc, resolved_utc
            FROM knowledge_suggestions
            WHERE suggestion_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", suggestionId.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSuggestion(reader) : null;
    }

    public async Task<KnowledgeSuggestionPreview?> PreviewAsync(
        WorkspaceRecord workspace,
        string suggestionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var suggestion = await GetAsync(workspace.Key, suggestionId, cancellationToken);
        if (suggestion is null)
        {
            return null;
        }

        if (!_mutations.TryResolveWritableTarget(workspace, suggestion.LibraryKey, suggestion.RelativePath, out var target, out var resolveError))
        {
            return new KnowledgeSuggestionPreview(
                suggestion,
                CanApply: false,
                ApplyError: resolveError,
                IsStale: false,
                FileExists: false,
                Validation: null,
                DiffHunks: []);
        }

        var fileExists = File.Exists(target!.FullPath);
        var currentContent = fileExists
            ? await File.ReadAllTextAsync(target.FullPath, cancellationToken)
            : null;
        var currentHash = currentContent is not null ? KnowledgeHasher.HashText(currentContent) : null;
        var isStale = !string.Equals(suggestion.BaseHash, currentHash, StringComparison.Ordinal);

        if (suggestion.Kind == KnowledgeSuggestionKinds.Delete)
        {
            if (!fileExists)
            {
                return new KnowledgeSuggestionPreview(
                    suggestion,
                    CanApply: false,
                    ApplyError: "Target file no longer exists on disk.",
                    IsStale: isStale,
                    FileExists: false,
                    Validation: null,
                    DiffHunks: []);
            }

            var deleteDiff = KnowledgePatchEngine.BuildDiff(currentContent, null);
            return new KnowledgeSuggestionPreview(
                suggestion,
                CanApply: suggestion.Status == KnowledgeSuggestionStatuses.Pending,
                ApplyError: null,
                IsStale: isStale,
                FileExists: true,
                Validation: null,
                DiffHunks: deleteDiff);
        }

        if (suggestion.Kind == KnowledgeSuggestionKinds.Patch)
        {
            if (!fileExists || currentContent is null)
            {
                return new KnowledgeSuggestionPreview(
                    suggestion,
                    CanApply: false,
                    ApplyError: "Target file no longer exists on disk.",
                    IsStale: true,
                    FileExists: false,
                    Validation: null,
                    DiffHunks: []);
            }

            var patched = KnowledgePatchEngine.Apply(currentContent, suggestion.Edits);
            if (!patched.Applied || patched.Content is null)
            {
                return new KnowledgeSuggestionPreview(
                    suggestion,
                    CanApply: false,
                    ApplyError: patched.Error ?? "Patch no longer matches the current file.",
                    IsStale: true,
                    FileExists: true,
                    Validation: null,
                    DiffHunks: []);
            }

            var validation = _mutations.ValidateForTarget(patched.Content, target, workspace.Knowledge?.StrictValidation ?? false);
            var hasBlocking = KnowledgeMutationService.HasBlockingValidationErrors(validation);
            var diff = KnowledgePatchEngine.BuildDiff(currentContent, patched.Content);
            return new KnowledgeSuggestionPreview(
                suggestion,
                CanApply: suggestion.Status == KnowledgeSuggestionStatuses.Pending && !hasBlocking,
                ApplyError: hasBlocking ? KnowledgeMutationService.FormatValidationError(validation) : null,
                IsStale: isStale,
                FileExists: true,
                Validation: validation,
                DiffHunks: diff);
        }

        // Write
        var proposed = suggestion.Markdown ?? string.Empty;
        var writeValidation = _mutations.ValidateForTarget(proposed, target, workspace.Knowledge?.StrictValidation ?? false);
        var writeBlocking = KnowledgeMutationService.HasBlockingValidationErrors(writeValidation);
        var writeDiff = KnowledgePatchEngine.BuildDiff(currentContent, proposed);
        return new KnowledgeSuggestionPreview(
            suggestion,
            CanApply: suggestion.Status == KnowledgeSuggestionStatuses.Pending && !writeBlocking,
            ApplyError: writeBlocking ? KnowledgeMutationService.FormatValidationError(writeValidation) : null,
            IsStale: isStale,
            FileExists: fileExists,
            Validation: writeValidation,
            DiffHunks: writeDiff);
    }

    public async Task<KnowledgeSuggestionAcceptResult> AcceptAsync(
        WorkspaceRecord workspace,
        string suggestionId,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var suggestion = await GetAsync(workspace.Key, suggestionId, cancellationToken);
        if (suggestion is null)
        {
            return new KnowledgeSuggestionAcceptResult(false, Error: $"Suggestion '{suggestionId}' was not found.");
        }

        if (!string.Equals(suggestion.Status, KnowledgeSuggestionStatuses.Pending, StringComparison.Ordinal))
        {
            return new KnowledgeSuggestionAcceptResult(
                false,
                Suggestion: suggestion,
                Error: $"Suggestion '{suggestion.SuggestionId}' is already '{suggestion.Status}'.");
        }

        KnowledgeMutationResult mutation = suggestion.Kind switch
        {
            KnowledgeSuggestionKinds.Write => await _mutations.WriteAsync(
                workspace,
                suggestion.LibraryKey,
                suggestion.RelativePath,
                suggestion.Markdown ?? string.Empty,
                cancellationToken),
            KnowledgeSuggestionKinds.Patch => await _mutations.PatchAsync(
                workspace,
                suggestion.LibraryKey,
                suggestion.RelativePath,
                suggestion.Edits,
                cancellationToken),
            KnowledgeSuggestionKinds.Delete => await _mutations.DeleteAsync(
                workspace,
                suggestion.LibraryKey,
                suggestion.RelativePath,
                cancellationToken),
            _ => new KnowledgeMutationResult(false, suggestion.LibraryKey, suggestion.RelativePath, Error: $"Unknown suggestion kind '{suggestion.Kind}'.")
        };

        if (!mutation.Applied)
        {
            return new KnowledgeSuggestionAcceptResult(
                false,
                Suggestion: suggestion,
                Mutation: mutation,
                Error: mutation.Error ?? "Failed to apply suggestion.");
        }

        var updated = await UpdateStatusAsync(
            workspace.Key,
            suggestion.SuggestionId,
            KnowledgeSuggestionStatuses.Accepted,
            note,
            cancellationToken);

        return new KnowledgeSuggestionAcceptResult(true, Suggestion: updated ?? suggestion, Mutation: mutation);
    }

    public async Task<KnowledgeSuggestion?> RejectAsync(
        string workspaceKey,
        string suggestionId,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var suggestion = await GetAsync(workspaceKey, suggestionId, cancellationToken);
        if (suggestion is null)
        {
            return null;
        }

        if (!string.Equals(suggestion.Status, KnowledgeSuggestionStatuses.Pending, StringComparison.Ordinal))
        {
            return suggestion;
        }

        return await UpdateStatusAsync(
            workspaceKey,
            suggestion.SuggestionId,
            KnowledgeSuggestionStatuses.Rejected,
            note,
            cancellationToken);
    }

    private async Task<KnowledgeSuggestion?> UpdateStatusAsync(
        string workspaceKey,
        string suggestionId,
        string status,
        string? note,
        CancellationToken cancellationToken)
    {
        var resolvedUtc = _timeProvider.GetUtcNow();
        await using var connection = await OpenConnectionAsync(workspaceKey, cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            UPDATE knowledge_suggestions
            SET status = $status,
                resolution_note = $note,
                resolved_utc = $resolvedUtc
            WHERE suggestion_id = $id;
            """;
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$note", string.IsNullOrWhiteSpace(note) ? DBNull.Value : note.Trim());
        cmd.Parameters.AddWithValue("$resolvedUtc", resolvedUtc.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$id", suggestionId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        return await GetAsync(workspaceKey, suggestionId, cancellationToken);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(string workspaceKey, CancellationToken cancellationToken)
    {
        var dbPath = GetDatabasePath(workspaceKey);
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await connection.OpenAsync(cancellationToken);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS knowledge_suggestions (
                suggestion_id TEXT PRIMARY KEY,
                workspace_key TEXT NOT NULL,
                library_key TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                kind TEXT NOT NULL,
                summary TEXT NULL,
                author TEXT NULL,
                markdown TEXT NULL,
                edits_json TEXT NULL,
                base_hash TEXT NULL,
                status TEXT NOT NULL,
                resolution_note TEXT NULL,
                created_utc TEXT NOT NULL,
                resolved_utc TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_knowledge_suggestions_status_created
                ON knowledge_suggestions (status, created_utc DESC);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static KnowledgeSuggestion ReadSuggestion(SqliteDataReader reader)
    {
        var editsJson = reader.IsDBNull(8) ? null : reader.GetString(8);
        var edits = string.IsNullOrWhiteSpace(editsJson)
            ? Array.Empty<KnowledgePatchEdit>()
            : JsonSerializer.Deserialize<KnowledgePatchEdit[]>(editsJson, CyberdyneJson.Compact)
                ?? Array.Empty<KnowledgePatchEdit>();

        return new KnowledgeSuggestion(
            SuggestionId: reader.GetString(0),
            WorkspaceKey: reader.GetString(1),
            LibraryKey: reader.GetString(2),
            RelativePath: reader.GetString(3),
            Kind: reader.GetString(4),
            Summary: reader.IsDBNull(5) ? null : reader.GetString(5),
            Author: reader.IsDBNull(6) ? null : reader.GetString(6),
            Markdown: reader.IsDBNull(7) ? null : reader.GetString(7),
            Edits: edits,
            BaseHash: reader.IsDBNull(9) ? null : reader.GetString(9),
            Status: reader.GetString(10),
            ResolutionNote: reader.IsDBNull(11) ? null : reader.GetString(11),
            CreatedUtc: DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            ResolvedUtc: reader.IsDBNull(13)
                ? null
                : DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }
}
