using Microsoft.Data.Sqlite;

namespace Cyberdyne.Knowledge;

/// <summary>A type:skill concept as indexed in Knowledge, with its description metadata, for skill discovery.</summary>
public sealed record KnowledgeSkillRecord(
    string DocumentId,
    string LibraryKey,
    string ConceptId,
    string? Title,
    string Path,
    string Description);

internal sealed record KnowledgeDocumentPreview(
    string Id,
    string? Title,
    string RelativePath,
    string? Status,
    string Preview);

internal sealed record KnowledgeQueryViewDefinition(
    string DocumentId,
    string? Title,
    string? ResourceUri,
    string? Query,
    string? RowTemplate);

internal sealed class KnowledgeIndexStore
{
    public async Task WriteAsync(
        string indexPath,
        IReadOnlyList<ResolvedKnowledgeRoot> roots,
        IReadOnlyList<KnowledgeDocument> documents,
        IReadOnlyList<KnowledgeDiagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);

        await using var connection = await OpenAsync(indexPath, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, ResetSchemaSql, cancellationToken, transaction);
        await ExecuteAsync(connection, SchemaSql, cancellationToken, transaction);

        foreach (var root in roots)
        {
            await InsertLibraryAsync(connection, transaction, root, cancellationToken);
        }

        foreach (var document in documents)
        {
            await InsertDocumentAsync(connection, transaction, document, cancellationToken);
            foreach (var alias in document.Aliases)
            {
                await InsertDocumentAliasAsync(connection, transaction, document.Id, alias, cancellationToken);
            }

            foreach (var item in document.Metadata)
            {
                await InsertDocumentMetadataAsync(connection, transaction, document.Id, item.Key, item.Value, cancellationToken);
                await InsertDocumentPropertyAsync(connection, transaction, document.Id, item.Key, item.Value, 0, cancellationToken);
            }

            foreach (var item in document.ListMetadata)
            {
                for (var ordinal = 0; ordinal < item.Value.Count; ordinal++)
                {
                    await InsertDocumentPropertyAsync(connection, transaction, document.Id, item.Key, item.Value[ordinal], ordinal, cancellationToken);
                }
            }

            await InsertSearchTextAsync(connection, transaction, document, cancellationToken);

            foreach (var edge in document.Edges)
            {
                await InsertEdgeAsync(connection, transaction, edge, cancellationToken);
            }

            if (document.QueryView is not null)
            {
                await InsertQueryViewAsync(connection, transaction, document, cancellationToken);
            }
        }

        foreach (var (documentId, tag, parentTag) in TagRows(KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Name).Roots))
        {
            await ExecuteAsync(
                connection,
                "insert or ignore into document_tags (document_id, tag, parent_tag) values ($document_id, $tag, $parent_tag);",
                cancellationToken,
                transaction,
                ("$document_id", documentId),
                ("$tag", tag),
                ("$parent_tag", parentTag));
        }

        foreach (var diagnostic in diagnostics)
        {
            await InsertDiagnosticAsync(connection, transaction, diagnostic, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<KnowledgeDocumentDetail?> ReadDocumentDetailAsync(
        string indexPath,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(indexPath))
        {
            return null;
        }

        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var docCmd = connection.CreateCommand();
        docCmd.CommandText =
            """
            select d.id, d.root_key, d.path, d.kind, d.title, d.status, d.content_hash, d.modified_utc,
                   d.library_key, d.concept_id, d.virtual_path, d.source_path, d.preview
            from documents d
            where d.id = $id
            union all
            select d.id, d.root_key, d.path, d.kind, d.title, d.status, d.content_hash, d.modified_utc,
                   d.library_key, d.concept_id, d.virtual_path, d.source_path, d.preview
            from documents d
            join document_aliases a on a.document_id = d.id
            where a.alias = $id
            limit 1;
            """;
        docCmd.Parameters.AddWithValue("$id", documentId);

        string? id = null;
        string? rootKey = null;
        string? path = null;
        string? kind = null;
        string? title = null;
        string? status = null;
        string? contentHash = null;
        string? modifiedUtcText = null;
        string? libraryKey = null;
        string? conceptId = null;
        string? virtualPath = null;
        string? sourcePath = null;
        string? preview = null;

        await using (var reader = await docCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                id = reader.GetString(0);
                rootKey = reader.GetString(1);
                path = reader.GetString(2);
                kind = reader.GetString(3);
                title = reader.IsDBNull(4) ? null : reader.GetString(4);
                status = reader.IsDBNull(5) ? null : reader.GetString(5);
                contentHash = reader.GetString(6);
                modifiedUtcText = reader.GetString(7);
                libraryKey = reader.IsDBNull(8) ? null : reader.GetString(8);
                conceptId = reader.IsDBNull(9) ? null : reader.GetString(9);
                virtualPath = reader.IsDBNull(10) ? null : reader.GetString(10);
                sourcePath = reader.IsDBNull(11) ? null : reader.GetString(11);
                preview = reader.IsDBNull(12) ? "" : reader.GetString(12);
            }
        }

        if (id == null || rootKey == null || path == null)
        {
            return null;
        }

        var modifiedUtc = DateTimeOffset.TryParse(modifiedUtcText, out var parsed) ? parsed : DateTimeOffset.MinValue;
        var incomingEdges = await ReadEdgesAsync(connection, "to_document_id", id, cancellationToken);
        var outgoingEdges = await ReadEdgesAsync(connection, "from_document_id", id, cancellationToken);

        return new KnowledgeDocumentDetail(
            id,
            rootKey,
            path,
            kind ?? "wiki",
            title,
            status,
            contentHash ?? "",
            modifiedUtc,
            incomingEdges,
            outgoingEdges,
            "",
            preview ?? "")
        {
            LibraryKey = libraryKey ?? rootKey,
            ConceptId = conceptId ?? id,
            VirtualPath = virtualPath ?? path,
            SourcePath = sourcePath ?? path
        };
    }

    public async Task<IReadOnlyDictionary<string, KnowledgeDocumentPreview>> GetDocumentPreviewsAsync(
        string indexPath,
        IReadOnlyCollection<string> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var previews = new Dictionary<string, KnowledgeDocumentPreview>(StringComparer.OrdinalIgnoreCase);
        if (documentIds.Count == 0 || !File.Exists(indexPath))
        {
            return previews;
        }

        var distinctIds = documentIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctIds.Length == 0)
        {
            return previews;
        }

        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        const int batchSize = 500;
        for (var offset = 0; offset < distinctIds.Length; offset += batchSize)
        {
            var batch = distinctIds.AsSpan(offset, Math.Min(batchSize, distinctIds.Length - offset));
            await using var command = connection.CreateCommand();
            var placeholders = new string[batch.Length];
            for (var index = 0; index < batch.Length; index++)
            {
                var parameterName = $"$id{index}";
                placeholders[index] = parameterName;
                command.Parameters.AddWithValue(parameterName, batch[index]);
            }

            command.CommandText =
                $"""
                select id, title, path, status, preview
                from documents
                where id in ({string.Join(", ", placeholders)});
                """;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var preview = new KnowledgeDocumentPreview(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? "" : reader.GetString(4));
                previews[preview.Id] = preview;
            }
        }

        return previews;
    }

    public async Task<KnowledgeQueryViewDefinition?> ReadQueryViewAsync(
        string indexPath,
        string lookupColumn,
        string lookupValue,
        CancellationToken cancellationToken = default)
    {
        if (lookupColumn is not "document_id" and not "resource_uri")
        {
            throw new ArgumentException("Unsupported query view lookup column.", nameof(lookupColumn));
        }

        if (!File.Exists(indexPath))
        {
            return null;
        }

        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select document_id, title, resource_uri, query, row_template
            from query_views
            where {lookupColumn} = $value
            limit 1;
            """;
        command.Parameters.AddWithValue("$value", lookupValue);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new KnowledgeQueryViewDefinition(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    /// <summary>
    /// Runs a query view's SQL. The SQL comes from a Markdown doc, so it is bounded: at most
    /// <paramref name="maxRows"/> rows are read, and the statement is interrupted after
    /// <paramref name="timeout"/>, which raises a <see cref="SqliteException"/> (SQLITE_INTERRUPT).
    /// </summary>
    public async Task<IReadOnlyList<Dictionary<string, string>>> ExecuteReadOnlyQueryAsync(
        string indexPath,
        string sql,
        int maxRows,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        var rows = new List<Dictionary<string, string>>();
        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        // A row cap alone does not stop a statement that never yields a row (count(*) over an
        // unbounded recursive CTE), and cancellation is only checked between rows: interrupt SQLite.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var interrupt = deadline.Token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (rows.Count < maxRows && await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                row[reader.GetName(index)] = reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index)) ?? "";
            }

            rows.Add(row);
        }

        return rows;
    }

    public async Task<IReadOnlyList<KnowledgeDeadLink>> ReadDeadLinksAsync(
        string indexPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        var deadLinks = new List<KnowledgeDeadLink>();
        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select e.from_document_id, d.path, d.title, e.target, e.source, e.label
            from edges e
            join documents d on d.id = e.from_document_id
            where e.kind = 'links_to' and e.to_document_id is null
            order by d.path, e.target;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            deadLinks.Add(new KnowledgeDeadLink(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return deadLinks;
    }

    public async Task<IReadOnlyList<KnowledgeSkillRecord>> ReadSkillsAsync(
        string indexPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        var skills = new List<KnowledgeSkillRecord>();
        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select d.id, d.library_key, d.concept_id, d.title, d.path, coalesce(dm.value, '')
            from documents d
            left join document_metadata dm
              on dm.document_id = d.id and dm.key = 'description'
            where lower(d.kind) = 'skill'
            order by lower(coalesce(d.title, d.concept_id));
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            skills.Add(new KnowledgeSkillRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return skills;
    }

    public async Task<IReadOnlyList<KnowledgeDiagnostic>> ReadDiagnosticsAsync(
        string indexPath,
        string? severity = null,
        string? code = null,
        string? pathPrefix = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        var diagnostics = new List<KnowledgeDiagnostic>();
        await using var connection = await OpenReadOnlyAsync(indexPath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select code, severity, message, root_key, path, document_id, target,
                   start_line, start_column, end_line, end_column, source, help
            from diagnostics
            where ($severity is null or lower(severity) = lower($severity))
              and ($code is null or lower(code) = lower($code))
              and ($pathPrefix is null or lower(coalesce(path, '')) like lower($pathPrefix) || '%')
            order by case lower(severity) when 'fatal' then 0 when 'error' then 1 when 'warning' then 2 else 3 end, path, id
            limit $limit;
            """;
        command.Parameters.AddWithValue("$severity", (object?)severity ?? DBNull.Value);
        command.Parameters.AddWithValue("$code", (object?)code ?? DBNull.Value);
        command.Parameters.AddWithValue("$pathPrefix", (object?)pathPrefix ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            KnowledgeTextSpan? span = reader.IsDBNull(7)
                ? null
                : new KnowledgeTextSpan(
                    reader.GetInt32(7),
                    reader.IsDBNull(8) ? 1 : reader.GetInt32(8),
                    reader.IsDBNull(9) ? reader.GetInt32(7) : reader.GetInt32(9),
                    reader.IsDBNull(10) ? 1 : reader.GetInt32(10));
            diagnostics.Add(new KnowledgeDiagnostic(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                span,
                reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }

        return diagnostics;
    }

    private static async Task<List<KnowledgeEdge>> ReadEdgesAsync(
        SqliteConnection connection,
        string column,
        string documentId,
        CancellationToken cancellationToken)
    {
        var edges = new List<KnowledgeEdge>();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select from_document_id, target, to_document_id, kind, source, label, confidence from edges where {column} = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            edges.Add(new KnowledgeEdge(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetDouble(6)));
        }

        return edges;
    }

    private static async Task<SqliteConnection> OpenAsync(string indexPath, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = indexPath,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "pragma busy_timeout = 5000;", cancellationToken);
        return connection;
    }

    private static async Task<SqliteConnection> OpenReadOnlyAsync(string indexPath, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = indexPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, "pragma busy_timeout = 5000; pragma query_only = on;", cancellationToken);
        return connection;
    }

    private static Task InsertLibraryAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        ResolvedKnowledgeRoot root,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert into libraries (key, path, mount, visibility, access, source_uri, version, title)
            values ($key, $path, $mount, $visibility, $access, $source_uri, $version, $title);
            """,
            cancellationToken,
            transaction,
            ("$key", root.Key),
            ("$path", root.Path),
            ("$mount", root.MountPath),
            ("$visibility", root.Visibility),
            ("$access", root.Access),
            ("$source_uri", root.SourceUri),
            ("$version", root.Version),
            ("$title", root.Title));

    private static Task InsertDocumentAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        KnowledgeDocument document,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert into documents
                (id, root_key, path, kind, title, status, content_hash, modified_utc,
                 library_key, concept_id, virtual_path, source_path, source_hash, preview)
            values
                ($id, $root_key, $path, $kind, $title, $status, $content_hash, $modified_utc,
                 $library_key, $concept_id, $virtual_path, $source_path, $source_hash, $preview);
            """,
            cancellationToken,
            transaction,
            ("$id", document.Id),
            ("$root_key", document.RootKey),
            ("$path", document.RelativePath),
            ("$kind", document.Kind),
            ("$title", document.Title),
            ("$status", document.Status),
            ("$content_hash", document.ContentHash),
            ("$modified_utc", document.ModifiedUtc.ToString("O")),
            ("$library_key", document.LibraryKey),
            ("$concept_id", document.ConceptId),
            ("$virtual_path", document.VirtualPath),
            ("$source_path", document.SourcePath),
            ("$source_hash", document.SourceHash),
            ("$preview", document.Preview));

    private static Task InsertDocumentAliasAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        string documentId,
        string alias,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert or ignore into document_aliases (document_id, alias)
            values ($document_id, $alias);
            """,
            cancellationToken,
            transaction,
            ("$document_id", documentId),
            ("$alias", alias));

    private static Task InsertDocumentMetadataAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        string documentId,
        string key,
        string value,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert or replace into document_metadata (document_id, key, value)
            values ($document_id, $key, $value);
            """,
            cancellationToken,
            transaction,
            ("$document_id", documentId),
            ("$key", key),
            ("$value", value));

    private static IEnumerable<(string DocumentId, string Tag, string? ParentTag)> TagRows(IReadOnlyList<KnowledgeTagNode> nodes) =>
        nodes.SelectMany(node => node.Tag.Items
            .Select(item => (item.DocumentId, node.Tag.Key, node.Tag.ParentKey))
            .Concat(TagRows(node.Children)));

    private static Task InsertDocumentPropertyAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        string documentId,
        string name,
        string value,
        int ordinal,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert or replace into document_properties (document_id, name, ordinal, value)
            values ($document_id, $name, $ordinal, $value);
            """,
            cancellationToken,
            transaction,
            ("$document_id", documentId),
            ("$name", name),
            ("$ordinal", ordinal),
            ("$value", value));

    private static Task InsertEdgeAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        KnowledgeEdge edge,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert into edges (from_document_id, target, to_document_id, kind, source, label, confidence)
            values ($from_document_id, $target, $to_document_id, $kind, $source, $label, $confidence);
            """,
            cancellationToken,
            transaction,
            ("$from_document_id", edge.FromDocumentId),
            ("$target", edge.Target),
            ("$to_document_id", edge.ToDocumentId),
            ("$kind", edge.Kind),
            ("$source", edge.Source),
            ("$label", edge.Label),
            ("$confidence", edge.Confidence));

    private static Task InsertDiagnosticAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        KnowledgeDiagnostic diagnostic,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert into diagnostics
                (severity, code, message, root_key, path, document_id, target,
                 start_line, start_column, end_line, end_column, source, help, fingerprint)
            values
                ($severity, $code, $message, $root_key, $path, $document_id, $target,
                 $start_line, $start_column, $end_line, $end_column, $source, $help, $fingerprint);
            """,
            cancellationToken,
            transaction,
            ("$severity", diagnostic.Severity),
            ("$code", diagnostic.Code),
            ("$message", diagnostic.Message),
            ("$root_key", diagnostic.RootKey),
            ("$path", diagnostic.RelativePath),
            ("$document_id", diagnostic.DocumentId),
            ("$target", diagnostic.Target),
            ("$start_line", diagnostic.Span?.StartLine),
            ("$start_column", diagnostic.Span?.StartColumn),
            ("$end_line", diagnostic.Span?.EndLine),
            ("$end_column", diagnostic.Span?.EndColumn),
            ("$source", diagnostic.Source),
            ("$help", diagnostic.Help),
            ("$fingerprint", KnowledgeHasher.HashText($"{diagnostic.Code}|{diagnostic.RootKey}|{diagnostic.RelativePath}|{diagnostic.Target}|{diagnostic.Message}")));

    private static async Task InsertQueryViewAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        KnowledgeDocument document,
        CancellationToken cancellationToken)
    {
        var queryView = document.QueryView!;
        await ExecuteAsync(
            connection,
            """
            insert into query_views (document_id, title, description, resource_uri, query, row_template)
            values ($document_id, $title, $description, $resource_uri, $query, $row_template);
            """,
            cancellationToken,
            transaction,
            ("$document_id", document.Id),
            ("$title", document.Title),
            ("$description", queryView.Description),
            ("$resource_uri", queryView.ResourceUri),
            ("$query", queryView.Query),
            ("$row_template", queryView.RowTemplate));

        for (var index = 0; index < queryView.Sources.Count; index++)
        {
            await ExecuteAsync(
                connection,
                """
                insert into query_view_sources (query_view_document_id, ordinal, source)
                values ($query_view_document_id, $ordinal, $source);
                """,
                cancellationToken,
                transaction,
                ("$query_view_document_id", document.Id),
                ("$ordinal", index),
                ("$source", queryView.Sources[index]));
        }
    }

    private static Task InsertSearchTextAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        KnowledgeDocument document,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            connection,
            """
            insert into search_index (document_id, text)
            values ($document_id, $text);
            """,
            cancellationToken,
            transaction,
            ("$document_id", document.Id),
            ("$text", document.BodyText));

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = (SqliteTransaction?)transaction;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string ResetSchemaSql =
        """
        drop view if exists concepts;
        drop view if exists properties;
        drop view if exists links;
        drop view if exists tags;
        drop view if exists search;
        drop view if exists claims;
        drop view if exists comments;
        drop view if exists asks;
        drop table if exists search_index;
        drop table if exists document_tags;
        drop table if exists document_properties;
        drop table if exists query_view_sources;
        drop table if exists query_views;
        drop table if exists edges;
        drop table if exists diagnostics;
        drop table if exists document_aliases;
        drop table if exists document_metadata;
        drop table if exists documents;
        drop table if exists libraries;
        """;

    private const string SchemaSql =
        """
        create table libraries (
            key text primary key,
            path text not null,
            mount text not null,
            visibility text not null,
            access text not null,
            source_uri text,
            version text,
            title text
        );

        create table documents (
            id text primary key,
            root_key text not null,
            path text not null,
            kind text not null,
            title text,
            status text,
            content_hash text not null,
            modified_utc text not null,
            library_key text not null,
            concept_id text not null,
            virtual_path text not null,
            source_path text not null,
            source_hash text not null,
            preview text not null,
            unique (root_key, path)
        );

        create table document_aliases (
            document_id text not null,
            alias text not null,
            primary key (document_id, alias)
        );

        create table document_metadata (
            document_id text not null,
            key text not null,
            value text not null,
            primary key (document_id, key)
        );

        create table edges (
            id integer primary key,
            from_document_id text not null,
            target text not null,
            to_document_id text,
            kind text not null,
            source text not null,
            label text,
            confidence real
        );

        create table query_views (
            document_id text primary key,
            title text,
            description text,
            resource_uri text,
            query text,
            row_template text
        );

        create table query_view_sources (
            query_view_document_id text not null,
            ordinal integer not null,
            source text not null,
            primary key (query_view_document_id, ordinal)
        );

        create table document_properties (
            document_id text not null,
            name text not null,
            ordinal integer not null,
            value text not null,
            primary key (document_id, name, ordinal)
        );

        create index document_properties_name_value on document_properties(name, value);

        create table document_tags (
            document_id text not null,
            tag text not null,
            parent_tag text,
            primary key (document_id, tag)
        );

        create index document_tags_tag on document_tags(tag);

        create virtual table search_index using fts5(document_id unindexed, text);

        create table diagnostics (
            id integer primary key,
            severity text not null,
            code text not null,
            message text not null,
            root_key text not null,
            path text,
            document_id text,
            target text,
            start_line integer,
            start_column integer,
            end_line integer,
            end_column integer,
            source text not null,
            help text,
            fingerprint text not null
        );

        create index diagnostics_severity_path on diagnostics(severity, root_key, path);
        create index diagnostics_code on diagnostics(code);

        -- The query schema: the stable, public surface for view queries. The tables above are
        -- internal and can change in any release; these views keep their names and columns.
        create view concepts as
        select d.id as concept, d.library_key as library, d.virtual_path as path, d.kind as type, d.title,
               (select m.value from document_metadata m where m.document_id = d.id and m.key = 'description') as description,
               d.status, d.modified_utc as modified
        from documents d;

        create view properties as
        select document_id as concept, name, value, ordinal from document_properties;

        create view links as
        select from_document_id as from_concept, to_document_id as to_concept, target, kind, label,
               to_document_id is not null as resolved
        from edges;

        create view tags as
        select document_id as concept, tag, parent_tag from document_tags;

        create view search as
        select document_id as concept, text from search_index;

        -- Local memory is not built yet. These stay empty, so queries that use them still run.
        create view claims as
        select null as concept, null as holder, null as claimed_at, null as basis_hash, 0 as conflicted where 0;

        create view comments as
        select null as concept, null as author, null as body, null as created where 0;

        create view asks as
        select null as concept, null as ask_id, null as prompt, 0 as human_only, null as state,
               null as answered_by, null as answered_at where 0;
        """;
}
