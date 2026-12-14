namespace Cyberdyne.Storage;

public sealed record WorkspaceKnowledgeConfig
{
    public IReadOnlyList<WorkspaceKnowledgeLibrary> Libraries { get; init; } = [];

    public IReadOnlyList<WorkspaceKnowledgeRoot> Roots { get; init; } = [];

    public WorkspaceDocumentRef? Onboarding { get; init; }

    public WorkspaceDocumentRef? Plan { get; init; }

    public WorkspaceDocumentRef? Todo { get; init; }

    /// <summary>
    /// When true, missing OKF frontmatter, missing <c>type</c>, and reserved filenames are enforced
    /// during indexing and saves. Defaults to false so plain Markdown folders work out of the box.
    /// </summary>
    public bool StrictValidation { get; init; }
}

public sealed record WorkspaceKnowledgeRoot(
    string Key,
    string Path,
    string Visibility = "repo",
    string? Mount = null);

public sealed record WorkspaceKnowledgeLibrary(
    string Key,
    string Path,
    string Mount = "/",
    string Visibility = "repo",
    string Access = "readwrite",
    string? SourceUri = null,
    string? Version = null,
    string? Title = null);

public sealed record WorkspaceDocumentRef(
    string? RootKey = null,
    string? RelativePath = null,
    string? DocumentId = null);
