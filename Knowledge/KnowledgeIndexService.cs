using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;

namespace Cyberdyne.Knowledge;

public sealed class KnowledgeIndexService
{
    private readonly string _dataRoot;
    private readonly string _globalKbRoot;
    private readonly CyberdyneRulesEngine? _rulesEngine;
    private readonly KnowledgeMarkdownParser _parser = new();
    private readonly KnowledgeIndexStore _store = new();

    public KnowledgeIndexService(CyberdyneStorageOptions options, CyberdyneRulesEngine? rulesEngine = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _dataRoot = options.DataRoot;
        _globalKbRoot = options.GlobalKbRoot;
        _rulesEngine = rulesEngine;
    }

    public string GlobalKbRoot => _globalKbRoot;

    public KnowledgeValidationResult ValidateMarkdown(string markdown, string? target = null, bool strict = true)
    {
        var relativePath = string.IsNullOrWhiteSpace(target)
            ? "document.md"
            : $"{target.Trim().Replace('\\', '/').Trim('/')}.md";
        return _parser.ValidateMarkdown(markdown, relativePath: relativePath, strict: strict);
    }

    public KnowledgeValidationResult ValidateWorkspace(WorkspaceRecord workspace, bool strict = true)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var load = LoadDocuments(workspace, strictOverride: strict);
        if (!string.Equals(load.Status, "ok", StringComparison.Ordinal))
        {
            var reason = load.Reason ?? "Knowledge is not configured.";
            var diagnostic = new KnowledgeDiagnostic(
                "KNOWLEDGE_NOT_CONFIGURED",
                "fatal",
                reason,
                WorkspaceKnowledgeRoots.FallbackRootKey,
                null,
                null,
                null,
                null,
                "knowledge",
                null);
            return new KnowledgeValidationResult("fatal", 1, 0, 0, 0, [diagnostic]);
        }

        var diagnostics = load.Diagnostics;
        var fatal = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "fatal"));
        var errors = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "error"));
        var warnings = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "warning"));
        var info = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "info"));
        var state = fatal > 0 ? "fatal" : errors > 0 ? "errors" : warnings > 0 ? "warnings" : "ok";
        return new KnowledgeValidationResult(state, fatal, errors, warnings, info, diagnostics);
    }

    public async Task<KnowledgeIndexSummary> RebuildWorkspaceAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var load = LoadDocuments(workspace);
        if (string.Equals(load.Status, "not_configured", StringComparison.Ordinal))
        {
            return KnowledgeIndexSummary.NotConfigured(load.SourceRoot, load.Reason ?? "Knowledge is not configured.");
        }

        if (string.Equals(load.Status, "invalid", StringComparison.Ordinal))
        {
            return KnowledgeIndexSummary.Invalid(load.SourceRoot, load.IndexPath, load.Reason ?? "Knowledge has fatal diagnostics.");
        }

        var roots = load.Roots;
        var sourceRoot = load.SourceRoot;
        var indexPath = load.IndexPath!;
        var documents = load.Documents;
        var diagnostics = load.Diagnostics;
        var parseFatalCount = load.ParseFatalCount;

        await _store.WriteAsync(indexPath, roots, documents, diagnostics, cancellationToken);
        var errorCount = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "error"));
        var warningCount = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "warning"));
        var infoCount = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "info"));
        var firstFatal = diagnostics
            .OrderBy(diagnostic => SeverityRank(diagnostic.Severity))
            .FirstOrDefault(diagnostic => IsSeverity(diagnostic, "fatal"));

        return new KnowledgeIndexSummary(
            sourceRoot,
            indexPath,
            parseFatalCount > 0 ? "invalid" : "indexed",
            parseFatalCount > 0 ? firstFatal?.Message ?? "Knowledge has fatal diagnostics." : null,
            documents.Count,
            documents.Sum(document => document.Edges.Count),
            documents.Count(document => IsKind(document, "view")),
            documents.Count(document => document.QueryView is not null),
            documents
                .Select(document => new KnowledgeDocumentSummary(
                    document.Id,
                    document.RootKey,
                    document.RelativePath,
                    document.Kind,
                    document.Title,
                    document.Status)
                {
                    ModifiedUtc = document.ModifiedUtc,
                    LibraryKey = document.LibraryKey,
                    ConceptId = document.ConceptId,
                    VirtualPath = document.VirtualPath
                })
                .OrderBy(document => document.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            documents
                .Where(document => document.QueryView is not null)
                .Select(document => new KnowledgeQueryViewSummary(
                    document.Id,
                    document.Title,
                    document.QueryView!.Description,
                    document.QueryView.Sources,
                    document.QueryView.ResourceUri))
                .OrderBy(queryView => queryView.DocumentId, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            roots
                .Select(root => new KnowledgeRootSummary(root.Key, root.Path, root.Visibility, root.MountPath)
                {
                    Access = root.Access,
                    SourceUri = root.SourceUri,
                    Version = root.Version,
                    Title = root.Title
                })
                .ToArray())
        {
            ValidationState = parseFatalCount > 0 ? "fatal" : errorCount > 0 ? "errors" : warningCount > 0 ? "warnings" : "ok",
            FatalCount = parseFatalCount,
            ErrorCount = errorCount,
            WarningCount = warningCount,
            InfoCount = infoCount,
            DiagnosticPreview = diagnostics
                .OrderBy(diagnostic => SeverityRank(diagnostic.Severity))
                .ThenBy(diagnostic => diagnostic.RelativePath, StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToArray()
        };
    }

    public string GetIndexPath(string workspaceKey) =>
        Path.Combine(_dataRoot, "workspaces", workspaceKey, "knowledge.sqlite");

    public async Task<KnowledgeDocumentDetail?> GetDocumentDetailAsync(
        WorkspaceRecord workspace,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        var detail = await _store.ReadDocumentDetailAsync(GetIndexPath(workspace.Key), documentId, cancellationToken);
        if (detail is null)
        {
            return null;
        }

        return detail with { Content = await ReadDocumentContentAsync(workspace, detail, cancellationToken) };
    }

    internal Task<IReadOnlyDictionary<string, KnowledgeDocumentPreview>> GetDocumentPreviewsAsync(
        WorkspaceRecord workspace,
        IReadOnlyCollection<string> documentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _store.GetDocumentPreviewsAsync(GetIndexPath(workspace.Key), documentIds, cancellationToken);
    }

    internal Task<KnowledgeQueryViewDefinition?> ReadQueryViewAsync(
        string indexPath,
        string lookupColumn,
        string lookupValue,
        CancellationToken cancellationToken = default) =>
        _store.ReadQueryViewAsync(indexPath, lookupColumn, lookupValue, cancellationToken);

    internal Task<IReadOnlyList<Dictionary<string, string>>> ExecuteReadOnlyQueryAsync(
        string indexPath,
        string sql,
        int maxRows,
        TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        _store.ExecuteReadOnlyQueryAsync(indexPath, sql, maxRows, timeout, cancellationToken);

    /// <summary>Returns the workspace's indexed type:skill concepts (mounted /skills, repo-local .claude/skills, any SKILL.md).</summary>
    public async Task<IReadOnlyList<KnowledgeSkillRecord>> ListSkillsAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var summary = await RebuildWorkspaceAsync(workspace, cancellationToken);
        if (!string.Equals(summary.State, "indexed", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(summary.IndexPath))
        {
            return [];
        }

        return await _store.ReadSkillsAsync(summary.IndexPath, cancellationToken);
    }

    public Task<IReadOnlyList<KnowledgeDeadLink>> GetDeadLinksAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return _store.ReadDeadLinksAsync(GetIndexPath(workspace.Key), cancellationToken);
    }

    public Task<KnowledgeTagModel> GetTagModelAsync(
        WorkspaceRecord workspace,
        KnowledgeTagSort sort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var load = LoadDocuments(workspace);
        var model = string.Equals(load.Status, "ok", StringComparison.Ordinal) && load.ParseFatalCount == 0
            ? KnowledgeTagGraph.Build(load.Documents, sort)
            : KnowledgeTagModel.Empty(sort);
        return Task.FromResult(model);
    }

    public async Task<IReadOnlyList<KnowledgeDiagnostic>> GetDiagnosticsAsync(
        WorkspaceRecord workspace,
        string? severity = null,
        string? code = null,
        string? pathPrefix = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        await RebuildWorkspaceAsync(workspace, cancellationToken);
        return await _store.ReadDiagnosticsAsync(GetIndexPath(workspace.Key), severity, code, pathPrefix, limit, cancellationToken);
    }

    private DocumentLoad LoadDocuments(WorkspaceRecord workspace, bool? strictOverride = null)
    {
        var configuredRoots = WorkspaceKnowledgeRoots.Resolve(workspace, _globalKbRoot);
        if (configuredRoots.Count == 0)
        {
            return DocumentLoad.NotConfigured(null, "Knowledge roots are not configured.");
        }

        var roots = configuredRoots.Where(root => Directory.Exists(root.Path)).ToArray();
        if (roots.Length == 0)
        {
            return DocumentLoad.NotConfigured(configuredRoots[0].Path, "No configured Knowledge library exists on disk.");
        }

        var missingDiagnostics = configuredRoots
            .Where(root => !Directory.Exists(root.Path))
            .Select(root => new KnowledgeDiagnostic(
                "KNOWLEDGE_LIBRARY_MISSING",
                "warning",
                $"Knowledge library '{root.Key}' was skipped because its path does not exist: {root.Path}.",
                root.Key,
                null,
                null,
                null,
                null,
                "knowledge",
                null))
            .ToArray();

        var sourceRoot = roots.Length == 1 ? roots[0].Path : string.Join(";", roots.Select(root => $"{root.Key}={root.Path}"));
        var indexPath = GetIndexPath(workspace.Key);
        var strict = strictOverride ?? (workspace.Knowledge?.StrictValidation ?? false);
        try
        {
            var sourceResult = _parser.ParseRootsWithDiagnostics(roots, strict);
            var diagnostics = sourceResult.Diagnostics
                .Concat(missingDiagnostics)
                .Concat(CheckCombinedInstructions(workspace))
                .ToArray();
            var parseFatalCount = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "fatal"));
            IReadOnlyList<KnowledgeDocument> resolved = parseFatalCount > 0
                ? sourceResult.Documents
                    .GroupBy(document => document.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToArray()
                : sourceResult.Documents;

            if (parseFatalCount == 0 && _rulesEngine is not null)
            {
                var ruleResult = _rulesEngine.ApplyKnowledgeIndexRules(workspace, resolved);
                resolved = ruleResult.Documents;
                if (ruleResult.Diagnostics.Count > 0)
                {
                    diagnostics = diagnostics.Concat(ruleResult.Diagnostics).ToArray();
                }
            }

            return DocumentLoad.Ok(sourceRoot, indexPath, roots, resolved, diagnostics, parseFatalCount);
        }
        catch (KnowledgeIndexException exception)
        {
            return DocumentLoad.Invalid(sourceRoot, indexPath, exception.Message);
        }
    }

    /// <summary>Each file can fit on its own while the workspace and Global rules together are cut.</summary>
    private IEnumerable<KnowledgeDiagnostic> CheckCombinedInstructions(WorkspaceRecord workspace)
    {
        var globalInstructions = WorkspaceOnboardingProfile.ReadGlobalInstructions(_globalKbRoot, workspace);
        if (globalInstructions is null)
        {
            yield break;
        }

        var instructions = WorkspaceOnboardingProfile.ReadInstructionsFile(WorkspaceOnboardingProfile.ProfilePath(workspace));
        var length = WorkspaceOnboardingProfile.ComposeServerInstructions(instructions, globalInstructions).Length;
        if (length > WorkspaceOnboardingProfile.ServerInstructionsLimit)
        {
            yield return new KnowledgeDiagnostic(
                "COMBINED_INSTRUCTIONS_TOO_LONG",
                "warning",
                $"The workspace and Global rules together are {length} characters with the built-in text. Claude Code cuts them after {WorkspaceOnboardingProfile.ServerInstructionsLimit}, so agents do not see the last Global rules.",
                WorkspaceKnowledgeRoots.GlobalRootKey,
                WorkspaceOnboardingProfile.GlobalRelativePath,
                null,
                null,
                null,
                "frontmatter",
                "Shorten the 'instructions' field in the Global kb or the workspace.");
        }
    }

    private async Task<string> ReadDocumentContentAsync(
        WorkspaceRecord workspace,
        KnowledgeDocumentDetail detail,
        CancellationToken cancellationToken)
    {
        try
        {
            if (WorkspaceKnowledgeRoots.FindRoot(workspace, detail.RootKey, _globalKbRoot) is { } root)
            {
                var fullPath = Path.GetFullPath(Path.Combine(root.Path, detail.RelativePath));
                if (WorkspaceKnowledgeRoots.IsWithinRoot(root.Path, fullPath) && File.Exists(fullPath))
                {
                    return await File.ReadAllTextAsync(fullPath, cancellationToken);
                }
            }
        }
        catch
        {
            return "(Unable to read content file)";
        }

        return "";
    }

    private static bool IsKind(KnowledgeDocument document, string kind) =>
        string.Equals(document.Kind, kind, StringComparison.OrdinalIgnoreCase);

    private static bool IsSeverity(KnowledgeDiagnostic diagnostic, string severity) =>
        string.Equals(diagnostic.Severity, severity, StringComparison.OrdinalIgnoreCase);

    private static int SeverityRank(string severity) =>
        severity.ToLowerInvariant() switch
        {
            "fatal" => 0,
            "error" => 1,
            "warning" => 2,
            _ => 3
        };

    private sealed record DocumentLoad(
        string Status,
        string? SourceRoot,
        string? IndexPath,
        string? Reason,
        IReadOnlyList<ResolvedKnowledgeRoot> Roots,
        IReadOnlyList<KnowledgeDocument> Documents,
        IReadOnlyList<KnowledgeDiagnostic> Diagnostics,
        int ParseFatalCount)
    {
        public static DocumentLoad NotConfigured(string? sourceRoot, string reason) =>
            new("not_configured", sourceRoot, null, reason, [], [], [], 0);

        public static DocumentLoad Invalid(string? sourceRoot, string? indexPath, string reason) =>
            new("invalid", sourceRoot, indexPath, reason, [], [], [], 1);

        public static DocumentLoad Ok(
            string sourceRoot,
            string indexPath,
            IReadOnlyList<ResolvedKnowledgeRoot> roots,
            IReadOnlyList<KnowledgeDocument> documents,
            IReadOnlyList<KnowledgeDiagnostic> diagnostics,
            int parseFatalCount) =>
            new("ok", sourceRoot, indexPath, null, roots, documents, diagnostics, parseFatalCount);
    }
}
