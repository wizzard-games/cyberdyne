using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Rules;

public static class RulesWorkflows
{
    public const string TaskReviewAccept = "task.review.accept";
    public const string TaskSubmitReview = "task.submit_review";
    public const string KnowledgeIndex = "knowledge.index";
}

public sealed record RuleCallerContext(
    string Channel,
    string? ActorId,
    string? Harness);

public sealed record RuleAttachmentContext(
    string AttachmentId,
    string FileName,
    string Role,
    string ContentType,
    long SizeBytes);

public sealed record RuleTaskContext(
    string TaskId,
    string Title,
    string Description,
    string State,
    int Priority,
    string? RequiredAgentKey,
    string? Branch,
    string? WorktreePath,
    RuleAttachmentContext[] Attachments,
    string? ReviewSummary,
    string? DiffSummary,
    string? TestsRun,
    string[] Artifacts,
    int OpenRequestCount,
    string? CreatedByHarness,
    string? ClaimedByHarness)
{
    public bool HasAttachmentRole(string role) =>
        Attachments.Any(a => string.Equals(a.Role, role, StringComparison.OrdinalIgnoreCase));

    public static RuleTaskContext FromTask(AgentTask task) =>
        new(
            task.TaskId,
            task.Title,
            task.Description,
            task.State,
            task.Priority,
            task.RequiredAgentKey,
            task.Worktree?.Branch,
            task.Worktree?.Path,
            task.Attachments
                .Select(a => new RuleAttachmentContext(a.AttachmentId, a.FileName, a.Role, a.ContentType, a.SizeBytes))
                .ToArray(),
            task.Review?.Summary,
            task.Review?.DiffSummary,
            task.Review?.TestsRun,
            task.Review?.Artifacts.ToArray() ?? [],
            task.OpenRequestCount,
            task.CreatedBy?.Harness,
            task.ClaimedBy?.Harness);
}

public sealed record RuleMatchedPathRule(
    string DocumentId,
    string Title,
    string? ReviewPolicy,
    string? AgentPrompt,
    string[] Patterns,
    string[] MatchedFiles);

public sealed record RuleDiffContext(
    string[] Files,
    int TotalFiles,
    int TotalAdditions,
    int TotalDeletions,
    RuleMatchedPathRule[] MatchedRules)
{
    public static readonly RuleDiffContext Empty = new([], 0, 0, 0, []);

    public bool HasReviewPolicy(string policy) =>
        MatchedRules.Any(r => string.Equals(r.ReviewPolicy, policy, StringComparison.OrdinalIgnoreCase));

    public bool TouchesGlob(string globFilter) =>
        Files.Any(file => GitRepoInspector.MatchesFilter(file, globFilter));
}

public sealed record RuleDocumentContext(
    string Id,
    string LibraryKey,
    string ConceptId,
    string RelativePath,
    string VirtualPath,
    string Kind,
    string Title,
    string Status,
    string Preview,
    string BodyText,
    string[] Tags,
    IReadOnlyDictionary<string, string> Metadata,
    int OutLinkCount)
{
    public bool HasTag(string tag) =>
        Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

    public bool HasMetadata(string key) =>
        Metadata.ContainsKey(key);

    public string GetMetadata(string key) =>
        Metadata.TryGetValue(key, out var value) ? value : "";

    public static RuleDocumentContext FromDocument(KnowledgeDocument document) =>
        new(
            document.Id,
            document.LibraryKey,
            document.ConceptId,
            document.RelativePath,
            document.VirtualPath,
            document.Kind,
            document.Title ?? "",
            document.Status ?? "",
            document.Preview,
            document.BodyText,
            document.Tags.ToArray(),
            document.Metadata,
            document.Edges.Count);
}

/// <summary>Stateless helper methods exposed to RulesEngine expressions.</summary>
public static class RuleHelpers
{
    public static bool MatchesGlob(string? path, string? filter) =>
        !string.IsNullOrWhiteSpace(path)
        && !string.IsNullOrWhiteSpace(filter)
        && GitRepoInspector.MatchesFilter(path, filter);

    public static bool AnyMatchesGlob(IEnumerable<string>? paths, string? filter) =>
        paths is not null
        && !string.IsNullOrWhiteSpace(filter)
        && paths.Any(path => GitRepoInspector.MatchesFilter(path, filter));

    public static bool ContainsIgnoreCase(IEnumerable<string>? items, string? value) =>
        items is not null
        && value is not null
        && items.Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));

    public static bool ContainsIgnoreCase(string? text, string? value) =>
        text is not null
        && value is not null
        && text.Contains(value, StringComparison.OrdinalIgnoreCase);

    public static bool StartsWithIgnoreCase(string? text, string? prefix) =>
        text is not null
        && prefix is not null
        && text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
