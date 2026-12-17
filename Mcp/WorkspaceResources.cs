using System.ComponentModel;
using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

[McpServerResourceType]
public sealed class WorkspaceResources
{
    [McpServerResource(UriTemplate = McpCatalog.Resources.Workspace, Name = "Workspace", MimeType = "application/json")]
    [Description("Returns metadata for the workspace backing this MCP endpoint.")]
    public static async Task<TextResourceContents> Workspace(
        WorkspaceStore store,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        return TextResource(McpCatalog.Resources.Workspace, "application/json", JsonSerializer.Serialize(workspace, CyberdyneJson.Indented));
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.WorkspacePlan, Name = "Workspace Plan", MimeType = "text/markdown")]
    [Description("Returns the workspace plan, .cyberdyne/PLAN.md, when present.")]
    public static async Task<TextResourceContents> Plan(
        WorkspaceStore store,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        var text = await ReadWorkspaceMarkdownAsync(workspace, "PLAN.md", "PLAN", cancellationToken);
        return TextResource(McpCatalog.Resources.WorkspacePlan, "text/markdown", text);
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.KnowledgeIndex, Name = "Knowledge Index", MimeType = "application/json")]
    [Description("Returns the rebuildable Markdown knowledge graph index for this workspace: every document, query views, libraries, and diagnostic counts. Info diagnostics are counted here and listed in cyberdyne://knowledge/diagnostics.")]
    public static async Task<TextResourceContents> KnowledgeIndex(
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var summary = await GetKnowledgeSummaryAsync(store, knowledgeIndex, workspaceContext, cancellationToken);
        summary = summary with { DiagnosticPreview = DiagnosticCountsBrief.WithoutInfo(summary.DiagnosticPreview).ToArray() };
        return TextResource(McpCatalog.Resources.KnowledgeIndex, "application/json", JsonSerializer.Serialize(summary, CyberdyneJson.Compact));
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.KnowledgeTodo, Name = "Workspace TODO", MimeType = "text/markdown")]
    [Description("Returns the workspace open work, .cyberdyne/TODO.md, when present.")]
    public static async Task<TextResourceContents> Todo(
        WorkspaceStore store,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        var text = await ReadWorkspaceMarkdownAsync(workspace, "TODO.md", "TODO", cancellationToken);
        return TextResource(McpCatalog.Resources.KnowledgeTodo, "text/markdown", text);
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.KnowledgeConceptTemplate, Name = "Knowledge Concept", MimeType = "text/markdown")]
    [Description("Returns a Knowledge concept by mounted library key and kb path without '.md' (wiki/dev-loop). A URI-escaped id also works.")]
    public static async Task<TextResourceContents> KnowledgeConcept(
        string libraryKey,
        string conceptId,
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        if (workspace is null)
        {
            return TextResource(McpCatalog.Resources.KnowledgeConceptBase, "text/markdown", "# Concept\n\nWorkspace was not found.");
        }

        var decodedLibraryKey = Uri.UnescapeDataString(libraryKey);
        var decodedConceptId = Uri.UnescapeDataString(conceptId);
        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        var document = summary.Documents.FirstOrDefault(candidate =>
            string.Equals(candidate.LibraryKey, decodedLibraryKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.ConceptId, decodedConceptId, StringComparison.OrdinalIgnoreCase));
        var conceptUri = McpCatalog.Resources.KnowledgeConcept(libraryKey, conceptId);
        if (document is null)
        {
            return TextResource(
                conceptUri,
                "text/markdown",
                $"# Concept not found\n\nNo concept matched `{decodedLibraryKey}:{decodedConceptId}`.");
        }

        var detail = await knowledgeIndex.GetDocumentDetailAsync(workspace, document.Id, cancellationToken);
        if (detail is null)
        {
            return TextResource(conceptUri, "text/markdown", "# Concept\n\nContent was not found.");
        }

        var content = workspaceContext.GetService<KnowledgeTransclusionService>() is { } transclusion
            ? await transclusion.ExpandAsync(workspace, detail.Content, detail.VirtualPath, preserveFrontMatter: true, cancellationToken)
            : detail.Content;
        return TextResource(conceptUri, "text/markdown", content);
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.KnowledgeDiagnostics, Name = "Knowledge Diagnostics", MimeType = "application/json")]
    [Description("Returns OKF parser, format, and link diagnostics for this workspace.")]
    public static async Task<TextResourceContents> KnowledgeDiagnostics(
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        var diagnostics = workspace is null
            ? []
            : await knowledgeIndex.GetDiagnosticsAsync(workspace, limit: 200, cancellationToken: cancellationToken);
        return TextResource(
            McpCatalog.Resources.KnowledgeDiagnostics,
            "application/json",
            JsonSerializer.Serialize(diagnostics, CyberdyneJson.Indented));
    }

    [McpServerResource(UriTemplate = McpCatalog.Resources.QueryViewTemplate, Name = "Workspace Query View", MimeType = "text/markdown")]
    [Description("Renders a query snapshot view by its configured cyberdyne://views/... alias.")]
    public static async Task<TextResourceContents> WorkspaceQueryView(
        string viewName,
        WorkspaceStore store,
        KnowledgeQueryViewRenderer renderer,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspace = await GetWorkspaceAsync(store, workspaceContext, cancellationToken);
        var unescapedViewName = Uri.UnescapeDataString(viewName);
        var resource = McpCatalog.Resources.QueryView(unescapedViewName);
        string text;
        if (workspace is null)
        {
            text = "# Query view\n\nWorkspace was not found.";
        }
        else
        {
            text = await renderer.RenderByResourceAsync(workspace, resource, cancellationToken);
            if (string.Equals(unescapedViewName.Trim(), "rules", StringComparison.OrdinalIgnoreCase)
                && text.StartsWith("# Query view not found", StringComparison.Ordinal)
                && workspaceContext.GetService<RulesViewRenderer>() is { } rulesViewRenderer)
            {
                text = rulesViewRenderer.Render(workspace);
            }
        }
        return TextResource(resource, "text/markdown", text);
    }

    [McpServerResource(UriTemplate = McpAppAssets.TaskAppUri, Name = "Cyberdyne Task UI", MimeType = McpAppAssets.MimeType)]
    [McpMeta("ui", JsonValue = """{"prefersBorder":true}""")]
    [Description("Interactive MCP App UI for viewing and acting on Cyberdyne tasks.")]
    public static TextResourceContents TaskApp() =>
        TextResource(McpAppAssets.TaskAppUri, McpAppAssets.MimeType, McpAppAssetLoader.LoadTaskHtml());

    [McpServerResource(UriTemplate = McpAppAssets.AssetAppUri, Name = "Cyberdyne Asset UI", MimeType = McpAppAssets.MimeType)]
    [McpMeta("ui", JsonValue = """{"prefersBorder":true}""")]
    [Description("Interactive MCP App UI for previewing and reviewing Cyberdyne task assets and attachments.")]
    public static TextResourceContents AssetApp() =>
        TextResource(McpAppAssets.AssetAppUri, McpAppAssets.MimeType, McpAppAssetLoader.LoadAssetHtml());

    private static Task<WorkspaceRecord?> GetWorkspaceAsync(
        WorkspaceStore store,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken) =>
        store.GetWorkspaceAsync(workspaceContext.GetWorkspaceKey(), cancellationToken);

    private static async Task<KnowledgeIndexSummary> GetKnowledgeSummaryAsync(
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        return workspace is null
            ? KnowledgeIndexSummary.NotConfigured(null, $"Workspace '{workspaceKey}' was not found.")
            : await knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
    }

    private static TextResourceContents TextResource(string uri, string mimeType, string text) =>
        new()
        {
            Uri = uri,
            MimeType = mimeType,
            Text = text
        };

    private static async Task<string> ReadWorkspaceMarkdownAsync(
        WorkspaceRecord? workspace,
        string fileName,
        string fallbackTitle,
        CancellationToken cancellationToken)
    {
        if (workspace is null)
        {
            return $"# {fallbackTitle}\n\nWorkspace was not found.";
        }

        var reference = fileName.Equals("PLAN.md", StringComparison.OrdinalIgnoreCase)
            ? workspace.Knowledge?.Plan
            : workspace.Knowledge?.Todo;
        var path = WorkspaceKnowledgeRoots.ResolveDocumentPath(workspace, reference, $".cyberdyne/{fileName}");
        if (!File.Exists(path))
        {
            // A workspace from before the move to .cyberdyne/ keeps the file at the library root.
            path = WorkspaceKnowledgeRoots.ResolveDocumentPath(workspace, reference, fileName);
        }

        if (path is null)
        {
            return $"# {fallbackTitle}\n\nWorkspace knowledge root is not set.";
        }

        if (!File.Exists(path))
        {
            return $"# {fallbackTitle}\n\n{fileName} was not found in the workspace knowledge root.";
        }

        return await File.ReadAllTextAsync(path, cancellationToken);
    }
}
