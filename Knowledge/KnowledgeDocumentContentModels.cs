namespace Cyberdyne.Knowledge;

public sealed record KnowledgeDocumentContentView(
    KnowledgeDocumentDetail Detail,
    string Markdown,
    string RenderedHtml,
    IReadOnlyList<KnowledgeLinkPreview> LinkPreviews);

public sealed record KnowledgeLinkPreview(
    string Key,
    string Target,
    bool IsResolved,
    string? DocumentId,
    string? Title,
    string? Path,
    string? Status,
    string? Preview);
