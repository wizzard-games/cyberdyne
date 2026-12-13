namespace Cyberdyne.Knowledge;

public static class KnowledgeSuggestionStatuses
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
}

public static class KnowledgeSuggestionKinds
{
    public const string Write = "write";
    public const string Patch = "patch";
    public const string Delete = "delete";
}

public sealed record KnowledgeSuggestion(
    string SuggestionId,
    string WorkspaceKey,
    string LibraryKey,
    string RelativePath,
    string Kind,
    string? Summary,
    string? Author,
    string? Markdown,
    IReadOnlyList<KnowledgePatchEdit> Edits,
    string? BaseHash,
    string Status,
    string? ResolutionNote,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ResolvedUtc);

public sealed record KnowledgeSuggestionCreateResult(
    bool Created,
    KnowledgeSuggestion? Suggestion = null,
    string? Error = null,
    KnowledgeValidationResult? Validation = null);

public sealed record KnowledgeSuggestionPreview(
    KnowledgeSuggestion Suggestion,
    bool CanApply,
    string? ApplyError,
    bool IsStale,
    bool FileExists,
    KnowledgeValidationResult? Validation,
    IReadOnlyList<KnowledgeDiffHunk> DiffHunks);

public sealed record KnowledgeSuggestionAcceptResult(
    bool Accepted,
    KnowledgeSuggestion? Suggestion = null,
    KnowledgeMutationResult? Mutation = null,
    string? Error = null);
