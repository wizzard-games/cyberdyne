using System.Text;
using System.Text.RegularExpressions;
using Cyberdyne.Markdown;
using Cyberdyne.Storage;
using Microsoft.Data.Sqlite;

namespace Cyberdyne.Knowledge;

public sealed partial class KnowledgeQueryViewRenderer(KnowledgeIndexService knowledgeIndex)
{
    public const int MaxRows = 500;
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);
    private const int SqliteInterrupt = 9;

    public async Task<string> RenderByIdAsync(
        WorkspaceRecord workspace,
        string queryViewId,
        CancellationToken cancellationToken = default) =>
        await RenderAsync(workspace, "document_id", queryViewId, cancellationToken);

    public async Task<string> RenderByResourceAsync(
        WorkspaceRecord workspace,
        string resourceUri,
        CancellationToken cancellationToken = default) =>
        await RenderAsync(workspace, "resource_uri", resourceUri, cancellationToken);

    private async Task<string> RenderAsync(
        WorkspaceRecord workspace,
        string lookupColumn,
        string lookupValue,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(lookupValue);

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        if (summary.State != "indexed" || string.IsNullOrWhiteSpace(summary.IndexPath))
        {
            return $"# Query view unavailable\n\nKnowledge index is {summary.State}: {summary.Reason}";
        }

        var queryView = await knowledgeIndex.ReadQueryViewAsync(summary.IndexPath, lookupColumn, lookupValue, cancellationToken);
        if (queryView is null)
        {
            return $"# Query view not found\n\nNo query view matched `{lookupValue}`.";
        }

        if (string.IsNullOrWhiteSpace(queryView.Query))
        {
            return $"# {queryView.Title ?? queryView.DocumentId}\n\nQuery view has no `cyberdyne_query`.";
        }

        if (!IsReadOnlySelect(queryView.Query))
        {
            return $"# {queryView.Title ?? queryView.DocumentId}\n\nQuery view was rejected because only one read-only SELECT/CTE statement is allowed.";
        }

        IReadOnlyList<Dictionary<string, string>> rows;
        try
        {
            // Read one row past the cap so a full result can be told apart from a cut one.
            rows = await knowledgeIndex.ExecuteReadOnlyQueryAsync(
                summary.IndexPath, queryView.Query, MaxRows + 1, QueryTimeout, cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == SqliteInterrupt && !cancellationToken.IsCancellationRequested)
        {
            return $"# {queryView.Title ?? queryView.DocumentId}\n\nQuery view was stopped after {QueryTimeout.TotalSeconds:0} seconds.";
        }

        var truncated = rows.Count > MaxRows;
        if (truncated)
        {
            rows = rows.Take(MaxRows).ToArray();
        }
        var template = string.IsNullOrWhiteSpace(queryView.RowTemplate)
            ? "## {{document_id}}\n\n{{content}}"
            : queryView.RowTemplate!;
        var builder = new StringBuilder();
        builder.AppendLine($"# {queryView.Title ?? queryView.DocumentId}");
        builder.AppendLine();

        foreach (var row in rows)
        {
            row["content"] = await ResolveContentAsync(workspace, row, cancellationToken);
            builder.AppendLine(RenderTemplate(template, row).TrimEnd());
            builder.AppendLine();
        }

        if (rows.Count == 0)
        {
            builder.AppendLine("_No rows matched._");
        }

        if (truncated)
        {
            builder.AppendLine($"_Showing the first {MaxRows} rows._");
        }

        return builder.ToString().TrimEnd();
    }

    private async Task<string> ResolveContentAsync(
        WorkspaceRecord workspace,
        Dictionary<string, string> row,
        CancellationToken cancellationToken)
    {
        var selector = Value(row, "selector");
        if (string.Equals(selector, "none", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        var documentId = Value(row, "document_id");
        if (string.IsNullOrWhiteSpace(documentId))
        {
            return "";
        }

        var detail = await knowledgeIndex.GetDocumentDetailAsync(workspace, documentId, cancellationToken);
        if (detail is null)
        {
            return "";
        }

        if (string.Equals(selector, "preview", StringComparison.OrdinalIgnoreCase))
        {
            return detail.Preview;
        }

        if (string.Equals(selector, "section", StringComparison.OrdinalIgnoreCase))
        {
            var sectionName = Value(row, "heading");
            if (string.IsNullOrWhiteSpace(sectionName))
            {
                sectionName = Value(row, "block_id");
            }

            return string.IsNullOrWhiteSpace(sectionName)
                ? ""
                : MarkdownSectionExtractor.ExtractSection(detail.Content, sectionName) ?? "";
        }

        if (selector.StartsWith("section:", StringComparison.OrdinalIgnoreCase))
        {
            var sectionName = selector["section:".Length..].Trim();
            return string.IsNullOrWhiteSpace(sectionName)
                ? ""
                : MarkdownSectionExtractor.ExtractSection(detail.Content, sectionName) ?? "";
        }

        return string.Equals(selector, "document", StringComparison.OrdinalIgnoreCase)
            ? detail.Content
            : "";
    }

    private static bool IsReadOnlySelect(string query)
    {
        var trimmed = query.Trim();
        while (trimmed.EndsWith(";", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1].TrimEnd();
        }

        return !trimmed.Contains(';', StringComparison.Ordinal)
            && (trimmed.StartsWith("select", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("with", StringComparison.OrdinalIgnoreCase));
    }

    private static string RenderTemplate(string template, IReadOnlyDictionary<string, string> row) =>
        PlaceholderRegex().Replace(template, match => Value(row, match.Groups["name"].Value));

    private static string Value(IReadOnlyDictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var value) ? value : "";

    [GeneratedRegex(@"\{\{\s*(?<name>[A-Za-z0-9_.-]+)\s*\}\}")]
    private static partial Regex PlaceholderRegex();
}
