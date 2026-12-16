using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Cyberdyne.Markdown;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdigMarkdown = Markdig.Markdown;

namespace Cyberdyne.Knowledge;

public sealed partial class KnowledgeDocumentContentService
{
    private static readonly MarkdownPipeline Pipeline = BuildPipeline();

    // GenericAttributes turns `{onerror=...}` into a live attribute; DisableHtml does not stop it.
    private static MarkdownPipeline BuildPipeline()
    {
        var builder = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .DisableHtml();
        builder.Extensions.RemoveAll(extension => extension is Markdig.Extensions.GenericAttributes.GenericAttributesExtension);
        return builder.Build();
    }

    private readonly KnowledgeIndexService _knowledgeIndex;
    private readonly KnowledgeTransclusionService? _transclusion;

    public KnowledgeDocumentContentService(
        KnowledgeIndexService knowledgeIndex,
        KnowledgeTransclusionService? transclusion = null)
    {
        ArgumentNullException.ThrowIfNull(knowledgeIndex);
        _knowledgeIndex = knowledgeIndex;
        _transclusion = transclusion;
    }

    public Task<KnowledgeDocumentContentView?> ReadAsync(
        WorkspaceRecord workspace,
        string documentId,
        string workspaceKey,
        string searchQuery,
        string selectedKind,
        CancellationToken cancellationToken = default) =>
        ReadAsync(
            workspace,
            documentId,
            targetId => DocumentUrl(workspaceKey, searchQuery, selectedKind, targetId),
            cancellationToken);

    public async Task<KnowledgeDocumentContentView?> ReadAsync(
        WorkspaceRecord workspace,
        string documentId,
        Func<string, string> resolveDocumentUrl,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(resolveDocumentUrl);

        var detail = await _knowledgeIndex.GetDocumentDetailAsync(workspace, documentId, cancellationToken);
        if (detail is null)
        {
            return null;
        }

        var linkPreviews = await BuildLinkPreviewsAsync(workspace, detail, cancellationToken);
        var markdownForRender = _transclusion is null
            ? detail.Content
            : await _transclusion.ExpandAsync(
                workspace,
                detail.Content,
                detail.VirtualPath,
                preserveFrontMatter: true,
                cancellationToken);
        var rendered = RenderMarkdown(workspace, detail, markdownForRender, linkPreviews, resolveDocumentUrl);

        return new KnowledgeDocumentContentView(
            detail,
            detail.Content,
            rendered,
            linkPreviews);
    }

    private async Task<IReadOnlyList<KnowledgeLinkPreview>> BuildLinkPreviewsAsync(
        WorkspaceRecord workspace,
        KnowledgeDocumentDetail detail,
        CancellationToken cancellationToken)
    {
        var linkEdges = detail.OutgoingEdges
            .Where(edge => string.Equals(edge.Kind, "links_to", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var targetIds = linkEdges
            .Where(edge => !string.IsNullOrWhiteSpace(edge.ToDocumentId))
            .Select(edge => edge.ToDocumentId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var targetPreviews = targetIds.Length == 0
            ? new Dictionary<string, KnowledgeDocumentPreview>(StringComparer.OrdinalIgnoreCase)
            : await _knowledgeIndex.GetDocumentPreviewsAsync(workspace, targetIds, cancellationToken);

        var previews = new List<KnowledgeLinkPreview>(linkEdges.Length);
        var ordinal = 0;
        foreach (var edge in linkEdges)
        {
            KnowledgeDocumentPreview? targetDocument = null;
            if (!string.IsNullOrWhiteSpace(edge.ToDocumentId))
            {
                targetPreviews.TryGetValue(edge.ToDocumentId, out targetDocument);
            }

            previews.Add(new KnowledgeLinkPreview(
                $"link-{ordinal++}",
                edge.Target,
                targetDocument is not null,
                targetDocument?.Id,
                targetDocument?.Title ?? targetDocument?.Id,
                targetDocument?.RelativePath,
                targetDocument?.Status,
                targetDocument?.Preview));
        }

        return previews;
    }

    internal static string RenderBody(string body)
    {
        var document = MarkdigMarkdown.Parse(body, Pipeline);
        NeutralizeUnsafeLinks(document);
        return document.ToHtml(Pipeline);
    }

    internal static string RenderMarkdown(
        WorkspaceRecord workspace,
        KnowledgeDocumentDetail detail,
        string markdown,
        IReadOnlyList<KnowledgeLinkPreview> previews,
        Func<string, string> resolveDocumentUrl)
    {
        _ = FrontMatter.Parse(markdown, out var body);
        var html = RenderBody(body);
        var previewByTarget = previews
            .GroupBy(preview => preview.Target, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        return AnchorRegex().Replace(html, match =>
        {
            var href = WebUtility.HtmlDecode(match.Groups["href"].Value);
            var inner = match.Groups["inner"].Value;
            if (KnowledgeMarkdownParser.IsExternalTarget(href))
            {
                var externalTitle = HtmlAttributeEncode(href);
                return $"""<a href="{HtmlAttributeEncode(href)}" class="knowledge-link external" title="{externalTitle}" target="_blank" rel="noopener noreferrer">{inner}<span class="link-popover"><strong>External link</strong><span>{HtmlEncode(href)}</span></span></a>""";
            }

            if (WorkspacePageFiles.FindLinked(workspace, detail, href) is { } page)
            {
                return $"""<a href="{HtmlAttributeEncode(WorkspacePageFiles.TabUrl(workspace.Key, page.Path))}" class="knowledge-link resolved">{inner}<span class="link-popover"><strong>Page</strong><span>.cyberdyne/pages/{HtmlEncode(page.Path)}</span><span>Opens in Pages.</span></span></a>""";
            }

            if (!previewByTarget.TryGetValue(href, out var preview) || !preview.IsResolved || string.IsNullOrWhiteSpace(preview.DocumentId))
            {
                var unresolved = HtmlAttributeEncode(href);
                return $"""<a href="{HtmlAttributeEncode(href)}" class="knowledge-link unresolved" title="Unresolved: {unresolved}">{inner}<span class="link-popover"><strong>Unresolved link</strong><span>{HtmlEncode(href)}</span></span></a>""";
            }

            var url = resolveDocumentUrl(preview.DocumentId);
            return $"""<a href="{HtmlAttributeEncode(url)}" class="knowledge-link resolved" title="{HtmlAttributeEncode(preview.Title ?? preview.DocumentId)}">{inner}<span class="link-popover"><strong>{HtmlEncode(preview.Title ?? preview.DocumentId)}</strong><span>{HtmlEncode(preview.Path ?? "")}</span><span>{HtmlEncode(preview.Preview ?? "No preview available.")}</span></span></a>""";
        });
    }

    // Markdig does not sanitize URLs, and the HTML is rendered raw into the app's origin, so a
    // `javascript:` or `data:` link in a knowledge doc would run script when clicked. Every link
    // and autolink is checked on the syntax tree, before any HTML exists to pattern-match.
    private static void NeutralizeUnsafeLinks(MarkdownDocument document)
    {
        foreach (var link in document.Descendants<LinkInline>())
        {
            if (!IsSafeUrl(link.Url))
            {
                link.Url = "#";
            }
        }

        foreach (var autolink in document.Descendants<AutolinkInline>())
        {
            if (!IsSafeUrl(autolink.Url))
            {
                autolink.Url = "#";
            }
        }
    }

    private static bool IsSafeUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return true;
        }

        // Browsers drop whitespace and control characters inside a scheme ("java\tscript:").
        var compact = new string(url.Where(c => c > ' ').ToArray());
        var colon = compact.IndexOf(':');
        if (colon < 0)
        {
            return true;
        }

        var pathStart = compact.IndexOfAny(['/', '?', '#']);
        if (pathStart >= 0 && pathStart < colon)
        {
            return true;
        }

        var scheme = compact[..colon].ToLowerInvariant();
        return scheme.Length == 1 // a Windows drive letter, such as C:/notes.md
            || scheme is "http" or "https" or "mailto" or "file" or "cyberdyne";
    }

    private static string DocumentUrl(string workspaceKey, string searchQuery, string selectedKind, string documentId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=documents&search={Uri.EscapeDataString(searchQuery)}&kind={Uri.EscapeDataString(selectedKind)}&docId={Uri.EscapeDataString(documentId)}";

    private static string HtmlEncode(string value) =>
        HtmlEncoder.Default.Encode(value);

    private static string HtmlAttributeEncode(string value) =>
        HtmlEncoder.Default.Encode(value);

    [GeneratedRegex(@"<a href=""(?<href>[^""]+)"">(?<inner>.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();
}
