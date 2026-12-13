namespace Cyberdyne.Knowledge;

public sealed class KnowledgeIndexException : Exception
{
    public KnowledgeIndexException(string message)
        : base(message)
    {
    }
}

public sealed record KnowledgeDocument(
    string Id,
    string RootKey,
    string RelativePath,
    string Kind,
    string? Title,
    string? Status,
    string ContentHash,
    DateTimeOffset ModifiedUtc,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<KnowledgeEdge> Edges,
    KnowledgeQueryViewManifest? QueryView,
    string BodyText = "",
    string Preview = "")
{
    public string LibraryKey { get; init; } = RootKey;

    public string ConceptId { get; init; } = Id;

    public string VirtualPath { get; init; } = RelativePath;

    public string SourcePath { get; init; } = RelativePath;

    public string SourceHash { get; init; } = ContentHash;

    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>
    /// Tag names this document carries, merged from the <c>tags</c> (OKF canonical) and
    /// <c>topics</c> (legacy alias) front-matter lists, trimmed and de-duplicated.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The list-valued front-matter keys, one value per item, in file order.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ListMetadata { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();
}

public sealed record KnowledgeEdge(
    string FromDocumentId,
    string Target,
    string? ToDocumentId,
    string Kind,
    string Source,
    string? Label,
    double? Confidence);

public sealed record KnowledgeQueryViewManifest(
    string DocumentId,
    string? Description,
    IReadOnlyList<string> Sources,
    string? ResourceUri,
    string? Query,
    string? RowTemplate);

public sealed record KnowledgeDocumentSummary(
    string Id,
    string RootKey,
    string RelativePath,
    string Kind,
    string? Title,
    string? Status)
{
    public DateTimeOffset ModifiedUtc { get; init; }

    public string LibraryKey { get; init; } = RootKey;

    public string ConceptId { get; init; } = Id;

    public string VirtualPath { get; init; } = RelativePath;
}

public sealed record KnowledgeQueryViewSummary(
    string DocumentId,
    string? Title,
    string? Description,
    IReadOnlyList<string> Sources,
    string? ResourceUri);

public sealed record KnowledgeRootSummary(
    string Key,
    string Path,
    string Visibility,
    string? Mount)
{
    public string LibraryKey => Key;

    public string Access { get; init; } = "readwrite";

    public string? SourceUri { get; init; }

    public string? Version { get; init; }

    public string? Title { get; init; }
}

public sealed record KnowledgeDiagnostic(
    string Code,
    string Severity,
    string Message,
    string RootKey,
    string? RelativePath,
    string? DocumentId,
    string? Target,
    KnowledgeTextSpan? Span,
    string Source,
    string? Help);

public sealed record KnowledgeTextSpan(
    int StartLine,
    int StartColumn,
    int EndLine,
    int EndColumn);

public sealed record KnowledgeIndexSummary(
    string? SourceRoot,
    string? IndexPath,
    string State,
    string? Reason,
    int DocumentCount,
    int EdgeCount,
    int ViewCount,
    int QueryViewCount,
    IReadOnlyList<KnowledgeDocumentSummary> Documents,
    IReadOnlyList<KnowledgeQueryViewSummary> QueryViews,
    IReadOnlyList<KnowledgeRootSummary> Roots)
{
    public string ValidationState { get; init; } = "ok";

    public int FatalCount { get; init; }

    public int ErrorCount { get; init; }

    public int WarningCount { get; init; }

    public int InfoCount { get; init; }

    public IReadOnlyList<KnowledgeDiagnostic> DiagnosticPreview { get; init; } = [];

    public static KnowledgeIndexSummary Invalid(string? sourceRoot, string? indexPath, string reason) =>
        new(
            sourceRoot,
            indexPath,
            "invalid",
            reason,
            0,
            0,
            0,
            0,
            [],
            [],
            [])
        {
            ValidationState = "fatal",
            FatalCount = 1,
            DiagnosticPreview =
            [
                new KnowledgeDiagnostic(
                    "INDEX_INVALID",
                    "fatal",
                    reason,
                    WorkspaceKnowledgeRoots.FallbackRootKey,
                    null,
                    null,
                    null,
                    null,
                    "index",
                    null)
            ]
        };

    public static KnowledgeIndexSummary NotConfigured(string? sourceRoot, string reason) =>
        new(
            sourceRoot,
            null,
            "not_configured",
            reason,
            0,
            0,
            0,
            0,
            [],
            [],
            [])
        {
            ValidationState = "fatal",
            FatalCount = 1,
            DiagnosticPreview =
            [
                new KnowledgeDiagnostic(
                    "KNOWLEDGE_NOT_CONFIGURED",
                    "fatal",
                    reason,
                    WorkspaceKnowledgeRoots.FallbackRootKey,
                    null,
                    null,
                    null,
                    null,
                    "configuration",
                    null)
            ]
        };
}

public sealed record KnowledgeDocumentDetail(
    string Id,
    string RootKey,
    string RelativePath,
    string Kind,
    string? Title,
    string? Status,
    string ContentHash,
    DateTimeOffset ModifiedUtc,
    IReadOnlyList<KnowledgeEdge> IncomingEdges,
    IReadOnlyList<KnowledgeEdge> OutgoingEdges,
    string Content,
    string Preview = "")
{
    public string LibraryKey { get; init; } = RootKey;

    public string ConceptId { get; init; } = Id;

    public string VirtualPath { get; init; } = RelativePath;

    public string SourcePath { get; init; } = RelativePath;
}

public sealed record KnowledgeDeadLink(
    string FromDocumentId,
    string FromDocumentPath,
    string? FromDocumentTitle,
    string Target,
    string Source,
    string? Label);

public sealed record KnowledgeParseResult(
    IReadOnlyList<KnowledgeDocument> Documents,
    IReadOnlyList<KnowledgeDiagnostic> Diagnostics,
    bool CanWriteGraph);

public enum KnowledgeTagSort
{
    Name,
    Count,
    Order
}

/// <summary>A document that carries a tag, surfaced as an item under that tag.</summary>
public sealed record KnowledgeTagItem(
    string DocumentId,
    string Title,
    string RelativePath,
    string Kind);

/// <summary>
/// A single tag. Backed by a <c>type: tag</c> Knowledge document when <see cref="HasDocument"/>
/// is true; otherwise a default tag derived purely from item references.
/// </summary>
public sealed record KnowledgeTag(
    string Key,
    string Label,
    string? DocumentId,
    string? Description,
    string? ParentKey,
    int? Order,
    bool HasDocument,
    IReadOnlyList<KnowledgeTagItem> Items);

/// <summary>A tag positioned in the tag tree, with its children and rolled-up item count.</summary>
public sealed record KnowledgeTagNode(
    KnowledgeTag Tag,
    int Depth,
    int TotalItemCount,
    IReadOnlyList<KnowledgeTagNode> Children);

public sealed record KnowledgeTagModel(
    IReadOnlyList<KnowledgeTagNode> Roots,
    int TagCount,
    int TaggedItemCount,
    int DocumentedTagCount,
    int DefaultTagCount,
    KnowledgeTagSort Sort)
{
    public static KnowledgeTagModel Empty(KnowledgeTagSort sort) =>
        new([], 0, 0, 0, 0, sort);
}

public sealed record KnowledgeValidationResult(
    string ValidationState,
    int FatalCount,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    IReadOnlyList<KnowledgeDiagnostic> Diagnostics);
