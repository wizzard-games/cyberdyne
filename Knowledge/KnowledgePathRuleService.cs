using Cyberdyne.Mcp;
using Cyberdyne.Storage;

namespace Cyberdyne.Knowledge;

public sealed record KnowledgePathRule(
    string DocumentId,
    string LibraryKey,
    string ConceptPath,
    string Title,
    string ResourceUri,
    string? AgentPrompt,
    string? ReviewPolicy,
    IReadOnlyList<string> Patterns);

public sealed record MatchedKnowledgePathRule(
    string DocumentId,
    string LibraryKey,
    string ConceptPath,
    string Title,
    string ResourceUri,
    string? AgentPrompt,
    string? ReviewPolicy,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<string> MatchedFiles);

/// <summary>
/// Matches changed git file paths against OKF Knowledge documents that declare <c>paths:</c>
/// (and optional <c>agent_prompt:</c> / <c>review:</c>) in frontmatter ("Agent CODEOWNERS").
/// </summary>
public sealed class KnowledgePathRuleService(KnowledgeIndexService index)
{
    private const string RulesQuery = """
        select
          c.concept as concept,
          c.library as library,
          c.path as path,
          coalesce(c.title, c.path) as title,
          p.name as prop_name,
          p.value as prop_value,
          p.ordinal as prop_ordinal
        from concepts c
        join properties p on p.concept = c.concept
        where p.name in ('paths', 'agent_prompt', 'review')
          and c.concept in (select concept from properties where name = 'paths')
        order by c.concept, p.name, p.ordinal
        """;

    public async Task<IReadOnlyList<KnowledgePathRule>> ListRulesAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        var summary = await index.RebuildWorkspaceAsync(workspace, cancellationToken);
        if (summary.State != "indexed" || string.IsNullOrWhiteSpace(summary.IndexPath))
        {
            return [];
        }

        var rows = await index.ExecuteReadOnlyQueryAsync(
            summary.IndexPath,
            RulesQuery,
            2000,
            TimeSpan.FromSeconds(5),
            cancellationToken);

        var grouped = new Dictionary<string, RuleBuilder>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var concept = row["concept"];
            if (!grouped.TryGetValue(concept, out var builder))
            {
                var library = row["library"];
                var virtualPath = row["path"];
                var conceptId = StripLeadingSlashAndExtension(virtualPath);
                var resourceUri = McpCatalog.Resources.KnowledgeConcept(library, conceptId);
                builder = new RuleBuilder(concept, library, virtualPath, row["title"], resourceUri);
                grouped[concept] = builder;
            }

            var propName = row["prop_name"];
            var propValue = row["prop_value"]?.Trim();
            if (string.IsNullOrWhiteSpace(propValue))
            {
                continue;
            }

            if (string.Equals(propName, "paths", StringComparison.OrdinalIgnoreCase))
            {
                builder.Patterns.Add(propValue);
            }
            else if (string.Equals(propName, "agent_prompt", StringComparison.OrdinalIgnoreCase) && builder.AgentPrompt is null)
            {
                builder.AgentPrompt = propValue;
            }
            else if (string.Equals(propName, "review", StringComparison.OrdinalIgnoreCase) && builder.ReviewPolicy is null)
            {
                builder.ReviewPolicy = propValue;
            }
        }

        return grouped.Values
            .Where(b => b.Patterns.Count > 0)
            .Select(b => new KnowledgePathRule(
                b.DocumentId,
                b.LibraryKey,
                b.ConceptPath,
                b.Title,
                b.ResourceUri,
                b.AgentPrompt,
                b.ReviewPolicy,
                b.Patterns.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<IReadOnlyList<MatchedKnowledgePathRule>> MatchFilesAsync(
        WorkspaceRecord workspace,
        IEnumerable<string> changedFilePaths,
        CancellationToken cancellationToken = default)
    {
        var files = changedFilePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length == 0)
        {
            return [];
        }

        var rules = await ListRulesAsync(workspace, cancellationToken);
        if (rules.Count == 0)
        {
            return [];
        }

        var matched = new List<MatchedKnowledgePathRule>();
        foreach (var rule in rules)
        {
            var filter = string.Join(", ", rule.Patterns);
            var hitFiles = files
                .Where(file => GitRepoInspector.MatchesFilter(file, filter))
                .ToArray();
            if (hitFiles.Length == 0)
            {
                continue;
            }

            matched.Add(new MatchedKnowledgePathRule(
                rule.DocumentId,
                rule.LibraryKey,
                rule.ConceptPath,
                rule.Title,
                rule.ResourceUri,
                rule.AgentPrompt,
                rule.ReviewPolicy,
                rule.Patterns,
                hitFiles));
        }

        return matched;
    }

    private static string StripLeadingSlashAndExtension(string virtualPath)
    {
        var trimmed = virtualPath.TrimStart('/');
        return trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^3]
            : trimmed;
    }

    private sealed class RuleBuilder(string documentId, string libraryKey, string conceptPath, string title, string resourceUri)
    {
        public string DocumentId { get; } = documentId;
        public string LibraryKey { get; } = libraryKey;
        public string ConceptPath { get; } = conceptPath;
        public string Title { get; } = title;
        public string ResourceUri { get; } = resourceUri;
        public string? AgentPrompt { get; set; }
        public string? ReviewPolicy { get; set; }
        public List<string> Patterns { get; } = [];
    }
}
