using Cyberdyne.Knowledge;
using Cyberdyne.Workspaces;

namespace Cyberdyne.Mcp;

/// <summary>
/// The compact shapes inside <c>workspace_index</c>. Every agent calls it first, so it carries counts
/// and pointers, never full lists: the size must not grow with the Knowledge document count.
/// Full detail stays behind the advertised resources (<c>cyberdyne://knowledge/index</c>,
/// <c>cyberdyne://knowledge/diagnostics</c>).
/// </summary>
public static class WorkspaceIndexPayload
{
    public const int DiagnosticLimit = 5;
}

public sealed record KnowledgeIndexBrief(
    string State,
    string? Reason,
    string ValidationState,
    int DocumentCount,
    int EdgeCount,
    int QueryViewCount,
    IReadOnlyDictionary<string, int> Kinds,
    IReadOnlyDictionary<string, int> Statuses,
    DiagnosticCountsBrief Diagnostics)
{
    public static KnowledgeIndexBrief Create(KnowledgeIndexSummary summary) =>
        new(
            summary.State,
            summary.Reason,
            summary.ValidationState,
            summary.DocumentCount,
            summary.EdgeCount,
            summary.QueryViewCount,
            CountBy(summary.Documents, document => document.Kind),
            CountBy(summary.Documents, document => document.Status ?? "none"),
            DiagnosticCountsBrief.Create(summary));

    private static SortedDictionary<string, int> CountBy(
        IEnumerable<KnowledgeDocumentSummary> documents,
        Func<KnowledgeDocumentSummary, string> key) =>
        new(documents
                .GroupBy(key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
}

/// <summary>Diagnostic counts by severity plus the first few warning, error, or fatal diagnostics. Info is counted, never listed.</summary>
public sealed record DiagnosticCountsBrief(
    int Fatal,
    int Error,
    int Warning,
    int Info,
    IReadOnlyList<DiagnosticBrief> Preview)
{
    public static DiagnosticCountsBrief Create(KnowledgeIndexSummary summary) =>
        new(
            summary.FatalCount,
            summary.ErrorCount,
            summary.WarningCount,
            summary.InfoCount,
            WithoutInfo(summary.DiagnosticPreview)
                .Take(WorkspaceIndexPayload.DiagnosticLimit)
                .Select(diagnostic => new DiagnosticBrief(
                    diagnostic.Code,
                    diagnostic.Severity,
                    diagnostic.Message,
                    diagnostic.RelativePath))
                .ToArray());

    public static IEnumerable<KnowledgeDiagnostic> WithoutInfo(IEnumerable<KnowledgeDiagnostic> diagnostics) =>
        diagnostics.Where(diagnostic => !string.Equals(diagnostic.Severity, "info", StringComparison.OrdinalIgnoreCase));
}

public sealed record DiagnosticBrief(
    string Code,
    string Severity,
    string Message,
    string? RelativePath);
