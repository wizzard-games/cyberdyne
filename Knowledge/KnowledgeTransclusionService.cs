using System.Text;
using System.Text.RegularExpressions;
using Cyberdyne.Markdown;
using Cyberdyne.Mcp;
using Cyberdyne.Rules;
using Cyberdyne.Storage;

namespace Cyberdyne.Knowledge;

/// <summary>
/// Expands inline Markdown transclusions (<c>![[doc#Heading]]</c> and <c>![](/doc.md#heading)</c>)
/// across Knowledge concepts, Query Snapshot Views, and <c>views/rules</c>, with cycle and depth guards.
/// </summary>
public sealed partial class KnowledgeTransclusionService(
    KnowledgeIndexService knowledgeIndex,
    KnowledgeQueryViewRenderer queryViewRenderer,
    RulesViewRenderer? rulesViewRenderer = null)
{
    public const int MaxDepth = 5;

    private static readonly Regex WikiEmbedRegex = WikiEmbedPattern();
    private static readonly Regex MarkdownEmbedRegex = MarkdownEmbedPattern();

    public static bool ContainsEmbedSyntax(string? markdown) =>
        !string.IsNullOrEmpty(markdown)
        && (markdown.Contains("![[", StringComparison.Ordinal) || markdown.Contains("![", StringComparison.Ordinal));

    public async Task<string> ExpandAsync(
        WorkspaceRecord workspace,
        string markdown,
        string? sourceVirtualPath = null,
        bool preserveFrontMatter = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(markdown);

        if (!ContainsEmbedSyntax(markdown))
        {
            return markdown;
        }

        var prefix = "";
        var body = markdown;
        if (preserveFrontMatter)
        {
            SplitFrontMatterPrefix(markdown, out prefix, out body);
        }

        var context = new ExpansionContext(workspace);
        var expandedBody = await ExpandInternalAsync(
            context,
            body,
            sourceVirtualPath,
            depth: 0,
            cancellationToken);
        return string.IsNullOrEmpty(prefix)
            ? expandedBody
            : string.Concat(prefix, expandedBody);
    }

    private async Task<string> ExpandInternalAsync(
        ExpansionContext context,
        string markdown,
        string? sourceVirtualPath,
        int depth,
        CancellationToken cancellationToken)
    {
        if (!ContainsEmbedSyntax(markdown))
        {
            return markdown;
        }

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var output = new List<string>(lines.Length);

        char? fenceChar = null;
        var fenceLength = 0;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (fenceChar is not null)
            {
                output.Add(line);
                if (IsClosingFence(trimmed, fenceChar.Value, fenceLength))
                {
                    fenceChar = null;
                    fenceLength = 0;
                }

                continue;
            }

            if (TryGetOpeningFence(trimmed, out var ch, out var len))
            {
                fenceChar = ch;
                fenceLength = len;
                output.Add(line);
                continue;
            }

            var expandedLine = await ExpandLineAsync(context, line, sourceVirtualPath, depth, cancellationToken);
            output.Add(expandedLine);
        }

        return string.Join('\n', output);
    }

    private async Task<string> ExpandLineAsync(
        ExpansionContext context,
        string line,
        string? sourceVirtualPath,
        int depth,
        CancellationToken cancellationToken)
    {
        if (!ContainsEmbedSyntax(line))
        {
            return line;
        }

        var sb = new StringBuilder(line.Length);
        var index = 0;

        while (index < line.Length)
        {
            if (line[index] == '`')
            {
                var tickCount = 0;
                while (index + tickCount < line.Length && line[index + tickCount] == '`')
                {
                    tickCount++;
                }

                var closeIndex = FindClosingBackticks(line, index + tickCount, tickCount);
                if (closeIndex >= 0)
                {
                    var spanEnd = closeIndex + tickCount;
                    sb.Append(line, index, spanEnd - index);
                    index = spanEnd;
                    continue;
                }

                sb.Append(line, index, tickCount);
                index += tickCount;
                continue;
            }

            if (index + 2 < line.Length && line[index] == '!' && line[index + 1] == '[')
            {
                if (line[index + 2] == '[')
                {
                    var wikiMatch = WikiEmbedRegex.Match(line, index);
                    if (wikiMatch.Success && wikiMatch.Index == index)
                    {
                        var target = wikiMatch.Groups["target"].Value.Trim();
                        var resolved = await ResolveTargetAsync(
                            context,
                            target,
                            wikiMatch.Value,
                            sourceVirtualPath,
                            depth,
                            cancellationToken);
                        sb.Append(resolved);
                        index += wikiMatch.Length;
                        continue;
                    }
                }
                else
                {
                    var mdMatch = MarkdownEmbedRegex.Match(line, index);
                    if (mdMatch.Success && mdMatch.Index == index)
                    {
                        var target = mdMatch.Groups["target"].Value.Trim();
                        if (IsMarkdownOrViewEmbedTarget(target))
                        {
                            var resolved = await ResolveTargetAsync(
                                context,
                                target,
                                mdMatch.Value,
                                sourceVirtualPath,
                                depth,
                                cancellationToken);
                            sb.Append(resolved);
                            index += mdMatch.Length;
                            continue;
                        }
                    }
                }
            }

            sb.Append(line[index]);
            index++;
        }

        return sb.ToString();
    }

    private async Task<string> ResolveTargetAsync(
        ExpansionContext context,
        string rawTarget,
        string originalSyntax,
        string? sourceVirtualPath,
        int depth,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return originalSyntax;
        }

        if (depth >= MaxDepth)
        {
            return $"> _Transclusion max depth ({MaxDepth}) reached: `{rawTarget}`_";
        }

        SplitFragment(rawTarget, out var pathPart, out var fragment);

        if (TryExtractViewName(pathPart, out var viewName))
        {
            var viewCanonical = $"view:{viewName.ToLowerInvariant()}#{(fragment ?? "").ToLowerInvariant()}";
            if (!context.ActiveStack.Add(viewCanonical))
            {
                return $"> _Transclusion cycle detected: `{rawTarget}`_";
            }

            try
            {
                var rendered = await RenderViewAsync(context.Workspace, viewName, cancellationToken);
                if (rendered is null)
                {
                    return $"> _Unresolved transclusion: `{rawTarget}`_";
                }

                var content = string.IsNullOrWhiteSpace(fragment)
                    ? rendered.Trim()
                    : MarkdownSectionExtractor.ExtractSection(rendered, fragment);
                if (content is null)
                {
                    return $"> _Transclusion section not found: `{rawTarget}`_";
                }

                return await ExpandInternalAsync(context, content, $"views/{viewName}.md", depth + 1, cancellationToken);
            }
            finally
            {
                context.ActiveStack.Remove(viewCanonical);
            }
        }

        var summary = await context.GetIndexSummaryAsync(knowledgeIndex, cancellationToken);
        var match = ResolveDocument(summary, pathPart, sourceVirtualPath);
        if (match is null)
        {
            return $"> _Unresolved transclusion: `{rawTarget}`_";
        }

        var docCanonical = $"concept:{match.Id.ToLowerInvariant()}#{(fragment ?? "").ToLowerInvariant()}";
        if (!context.ActiveStack.Add(docCanonical))
        {
            return $"> _Transclusion cycle detected: `{rawTarget}`_";
        }

        try
        {
            var detail = await knowledgeIndex.GetDocumentDetailAsync(context.Workspace, match.Id, cancellationToken);
            if (detail is null)
            {
                return $"> _Unresolved transclusion: `{rawTarget}`_";
            }

            var content = string.IsNullOrWhiteSpace(fragment)
                ? MarkdownSectionExtractor.StripFrontMatter(detail.Content)
                : MarkdownSectionExtractor.ExtractSection(detail.Content, fragment);
            if (content is null)
            {
                return $"> _Transclusion section not found: `{rawTarget}`_";
            }

            return await ExpandInternalAsync(context, content, match.VirtualPath, depth + 1, cancellationToken);
        }
        finally
        {
            context.ActiveStack.Remove(docCanonical);
        }
    }

    private async Task<string?> RenderViewAsync(
        WorkspaceRecord workspace,
        string viewName,
        CancellationToken cancellationToken)
    {
        var resourceUri = McpCatalog.Resources.QueryView(viewName);
        var rendered = await queryViewRenderer.RenderByResourceAsync(workspace, resourceUri, cancellationToken);
        if (!rendered.StartsWith("# Query view not found", StringComparison.Ordinal))
        {
            return rendered;
        }

        if (string.Equals(viewName, "rules", StringComparison.OrdinalIgnoreCase) && rulesViewRenderer is not null)
        {
            return rulesViewRenderer.Render(workspace);
        }

        return null;
    }

    private static KnowledgeDocumentSummary? ResolveDocument(
        KnowledgeIndexSummary summary,
        string pathPart,
        string? sourceVirtualPath)
    {
        if (string.IsNullOrWhiteSpace(pathPart) || summary.Documents.Count == 0)
        {
            return null;
        }

        var normalized = pathPart.Trim().Replace('\\', '/');
        string? explicitLibrary = null;
        string candidate = normalized;

        if (normalized.StartsWith("cyberdyne://knowledge/concepts/", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = normalized["cyberdyne://knowledge/concepts/".Length..].TrimStart('/');
            var slash = remainder.IndexOf('/');
            if (slash > 0 && slash < remainder.Length - 1)
            {
                explicitLibrary = Uri.UnescapeDataString(remainder[..slash]);
                candidate = Uri.UnescapeDataString(remainder[(slash + 1)..]);
            }
        }
        else if (TrySplitLibraryColon(normalized, summary, out var lib, out var rest))
        {
            explicitLibrary = lib;
            candidate = rest;
        }

        var hasRelativePrefix = candidate.StartsWith("./", StringComparison.Ordinal)
            || candidate.StartsWith("../", StringComparison.Ordinal);

        if (explicitLibrary is null && !candidate.StartsWith('/') && !string.IsNullOrWhiteSpace(sourceVirtualPath)
            && (hasRelativePrefix || !candidate.Contains('/', StringComparison.Ordinal)))
        {
            var resolvedRelative = ResolveRelativePath(sourceVirtualPath, candidate);
            if (resolvedRelative is not null)
            {
                var relMatch = FindBestMatch(summary.Documents, resolvedRelative, explicitLibrary: null);
                if (relMatch is not null)
                {
                    return relMatch;
                }
            }
        }

        return FindBestMatch(summary.Documents, candidate, explicitLibrary);
    }

    private static KnowledgeDocumentSummary? FindBestMatch(
        IReadOnlyList<KnowledgeDocumentSummary> documents,
        string candidate,
        string? explicitLibrary)
    {
        var stem = StripExtensionAndLeadingSlash(candidate);
        var filtered = explicitLibrary is null
            ? documents
            : documents.Where(d => string.Equals(d.LibraryKey, explicitLibrary, StringComparison.OrdinalIgnoreCase));

        // Prefer workspace/non-global libraries before global per ADR 0003.
        var ordered = filtered
            .OrderBy(d => string.Equals(d.LibraryKey, "global", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(d => d.LibraryKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return ordered.FirstOrDefault(d => string.Equals(d.ConceptId, stem, StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault(d => string.Equals(d.Id, candidate.TrimStart('/'), StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault(d => string.Equals(d.Id, stem, StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault(d => string.Equals(StripExtensionAndLeadingSlash(d.RelativePath), stem, StringComparison.OrdinalIgnoreCase))
            ?? (!stem.Contains('/', StringComparison.Ordinal)
                ? ordered.FirstOrDefault(d => string.Equals(Path.GetFileNameWithoutExtension(d.RelativePath), stem, StringComparison.OrdinalIgnoreCase))
                : null);
    }

    private static bool TrySplitLibraryColon(
        string input,
        KnowledgeIndexSummary summary,
        out string libraryKey,
        out string rest)
    {
        libraryKey = "";
        rest = "";
        var colon = input.IndexOf(':');
        if (colon <= 0 || input.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        var prefix = input[..colon];
        if (!summary.Roots.Any(r => string.Equals(r.LibraryKey, prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        libraryKey = prefix;
        rest = input[(colon + 1)..];
        return !string.IsNullOrWhiteSpace(rest);
    }

    private static string? ResolveRelativePath(string sourceVirtualPath, string relative)
    {
        var baseDir = Path.GetDirectoryName(sourceVirtualPath.Replace('\\', '/').TrimStart('/'))?.Replace('\\', '/') ?? "";
        var combined = string.IsNullOrEmpty(baseDir) ? relative : $"{baseDir}/{relative}";
        var stack = new List<string>();
        foreach (var segment in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count == 0)
                {
                    return null;
                }

                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
        }

        return stack.Count == 0 ? null : string.Join('/', stack);
    }

    private static string StripExtensionAndLeadingSlash(string value)
    {
        var trimmed = value.Trim().Replace('\\', '/').TrimStart('/');
        return trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^3]
            : trimmed;
    }

    private static void SplitFragment(string target, out string pathPart, out string? fragment)
    {
        var hashIndex = target.IndexOf('#');
        if (hashIndex < 0)
        {
            pathPart = target.Trim();
            fragment = null;
            return;
        }

        pathPart = target[..hashIndex].Trim();
        var rawFrag = target[(hashIndex + 1)..].Trim();
        fragment = string.IsNullOrWhiteSpace(rawFrag) ? null : Uri.UnescapeDataString(rawFrag);
    }

    private static bool TryExtractViewName(string pathPart, out string viewName)
    {
        viewName = "";
        if (pathPart.StartsWith("cyberdyne://views/", StringComparison.OrdinalIgnoreCase))
        {
            viewName = Uri.UnescapeDataString(pathPart["cyberdyne://views/".Length..]).Trim('/');
            return !string.IsNullOrWhiteSpace(viewName);
        }

        var trimmed = pathPart.Replace('\\', '/').TrimStart('/');
        if (trimmed.StartsWith("views/", StringComparison.OrdinalIgnoreCase))
        {
            var name = trimmed["views/".Length..].Trim('/');
            if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^3];
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                viewName = name;
                return true;
            }
        }

        return false;
    }

    internal static bool IsMarkdownOrViewEmbedTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        SplitFragment(target, out var pathPart, out _);
        if (pathPart.StartsWith("cyberdyne://views/", StringComparison.OrdinalIgnoreCase)
            || pathPart.StartsWith("cyberdyne://knowledge/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (KnowledgeMarkdownParser.IsExternalTarget(pathPart))
        {
            return false;
        }

        if (pathPart.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var trimmed = pathPart.Replace('\\', '/').TrimStart('/');
        return trimmed.StartsWith("views/", StringComparison.OrdinalIgnoreCase)
            && !Path.HasExtension(trimmed);
    }

    private static void SplitFrontMatterPrefix(string markdown, out string prefix, out string body)
    {
        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length == 0 || lines[0].TrimStart('\uFEFF').Trim() != "---")
        {
            prefix = "";
            body = markdown;
            return;
        }

        var end = Array.FindIndex(lines, 1, line => line.Trim() is "---" or "...");
        if (end < 0)
        {
            prefix = "";
            body = markdown;
            return;
        }

        prefix = string.Join('\n', lines[..(end + 1)]) + "\n";
        body = end + 1 < lines.Length ? string.Join('\n', lines[(end + 1)..]) : "";
    }

    private static int FindClosingBackticks(string line, int startIndex, int tickCount)
    {
        var i = startIndex;
        while (i < line.Length)
        {
            if (line[i] != '`')
            {
                i++;
                continue;
            }

            var run = 0;
            while (i + run < line.Length && line[i + run] == '`')
            {
                run++;
            }

            if (run == tickCount)
            {
                return i;
            }

            i += run;
        }

        return -1;
    }

    private static bool TryGetOpeningFence(string trimmedLine, out char fenceChar, out int fenceLength)
    {
        fenceChar = default;
        fenceLength = 0;
        if (trimmedLine.Length < 3 || trimmedLine[0] is not ('`' or '~'))
        {
            return false;
        }

        var ch = trimmedLine[0];
        var len = 0;
        while (len < trimmedLine.Length && trimmedLine[len] == ch)
        {
            len++;
        }

        if (len < 3)
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = len;
        return true;
    }

    private static bool IsClosingFence(string trimmedLine, char fenceChar, int openingLength)
    {
        if (trimmedLine.Length < openingLength || trimmedLine[0] != fenceChar)
        {
            return false;
        }

        var len = 0;
        while (len < trimmedLine.Length && trimmedLine[len] == fenceChar)
        {
            len++;
        }

        return len >= openingLength && string.IsNullOrWhiteSpace(trimmedLine[len..]);
    }

    private sealed class ExpansionContext(WorkspaceRecord workspace)
    {
        private KnowledgeIndexSummary? _summary;

        public WorkspaceRecord Workspace { get; } = workspace;

        public HashSet<string> ActiveStack { get; } = new(StringComparer.OrdinalIgnoreCase);

        public async Task<KnowledgeIndexSummary> GetIndexSummaryAsync(
            KnowledgeIndexService knowledgeIndex,
            CancellationToken cancellationToken) =>
            _summary ??= await knowledgeIndex.RebuildWorkspaceAsync(Workspace, cancellationToken);
    }

    [GeneratedRegex(@"!\[\[(?<target>[^\]|]+)(?:\|(?<alias>[^\]]*))?\]\]")]
    private static partial Regex WikiEmbedPattern();

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<target>[^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MarkdownEmbedPattern();
}
