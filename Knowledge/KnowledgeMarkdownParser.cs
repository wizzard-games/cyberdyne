using System.Text.RegularExpressions;
using Cyberdyne.Markdown;
using Cyberdyne.Workspaces;

namespace Cyberdyne.Knowledge;

public sealed partial class KnowledgeMarkdownParser
{
    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;

    public IReadOnlyList<KnowledgeDocument> ParseDirectory(string rootPath, bool strict = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        return ParseRoots([new ResolvedKnowledgeRoot(WorkspaceKnowledgeRoots.FallbackRootKey, rootPath, "repo", null)], strict);
    }

    public KnowledgeValidationResult ValidateMarkdown(
        string markdown,
        string libraryKey = WorkspaceKnowledgeRoots.FallbackRootKey,
        string relativePath = "document.md",
        bool strict = true)
    {
        var root = new ResolvedKnowledgeRoot(libraryKey, Directory.GetCurrentDirectory(), "repo", "/");
        var diagnostics = new List<KnowledgeDiagnostic>();
        _ = ParseText(root, relativePath.Replace('\\', '/'), markdown, DateTimeOffset.UtcNow, diagnostics, strict);
        return ValidationResult(diagnostics);
    }

    public IReadOnlyList<KnowledgeDocument> ParseRoots(IReadOnlyList<ResolvedKnowledgeRoot> roots, bool strict = false)
    {
        var result = ParseRootsWithDiagnostics(roots, strict);
        var fatal = result.Diagnostics.FirstOrDefault(diagnostic => IsSeverity(diagnostic, "fatal"));
        if (fatal is not null)
        {
            throw new KnowledgeIndexException(fatal.Message);
        }

        return result.Documents;
    }

    public KnowledgeParseResult ParseRootsWithDiagnostics(IReadOnlyList<ResolvedKnowledgeRoot> roots, bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var diagnostics = new List<KnowledgeDiagnostic>();
        var documents = new List<KnowledgeDocument>();
        foreach (var root in roots)
        {
            documents.AddRange(ParseRoot(root, diagnostics, strict));
        }

        // Decision 0003: a workspace doc overrides a Global one with the same id. Kept, the pair would be a fatal duplicate.
        var workspaceIds = documents.Where(document => !IsGlobal(document)).Select(document => document.Id).ToHashSet(IdComparer);
        documents.RemoveAll(document => IsGlobal(document) && workspaceIds.Contains(document.Id));

        var resolved = ResolveTargets(roots, documents, diagnostics);
        var canWriteGraph = !diagnostics.Any(diagnostic => IsSeverity(diagnostic, "fatal"));
        return new KnowledgeParseResult(resolved, diagnostics, canWriteGraph);
    }

    private static bool IsGlobal(KnowledgeDocument document) =>
        string.Equals(document.RootKey, WorkspaceKnowledgeRoots.GlobalRootKey, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<KnowledgeDocument> ParseRoot(
        ResolvedKnowledgeRoot sourceRoot,
        List<KnowledgeDiagnostic> diagnostics,
        bool strict)
    {
        var root = Path.GetFullPath(sourceRoot.Path);
        if (!Directory.Exists(root))
        {
            throw new KnowledgeIndexException($"Knowledge root '{sourceRoot.Key}' does not exist: {root}.");
        }

        return Directory
            .EnumerateFiles(root, "*.md", SearchOption.AllDirectories)
            .Where(file => !IsIgnored(root, file))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .Select(file => ParseFile(sourceRoot with { Path = root }, file, diagnostics, strict));
    }

    private static KnowledgeDocument ParseFile(
        ResolvedKnowledgeRoot sourceRoot,
        string file,
        List<KnowledgeDiagnostic> diagnostics,
        bool strict)
    {
        var text = File.ReadAllText(file);
        var relativePath = ToRelativePath(sourceRoot.Path, file);
        var modifiedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
        return ParseText(sourceRoot, relativePath, text, modifiedUtc, diagnostics, strict);
    }

    private static KnowledgeDocument ParseText(
        ResolvedKnowledgeRoot sourceRoot,
        string relativePath,
        string text,
        DateTimeOffset modifiedUtc,
        List<KnowledgeDiagnostic> diagnostics,
        bool strict)
    {
        var frontMatter = FrontMatter.Parse(text, out var body);
        AddFrontMatterDiagnostics(sourceRoot, relativePath, frontMatter, diagnostics, strict);
        var conceptId = ConceptId(sourceRoot, relativePath);
        var legacyId = frontMatter.GetScalar("id");
        var id = legacyId ?? InternalDocumentId(sourceRoot, conceptId);
        var isSkillManifest = IsSkillManifest(relativePath);
        var kind = frontMatter.GetScalar("type")
            ?? frontMatter.GetScalar("kind")
            ?? (isSkillManifest ? "skill" : "wiki");
        var title = frontMatter.GetScalar("title")
            ?? (isSkillManifest || string.Equals(kind, "skill", StringComparison.OrdinalIgnoreCase)
                ? frontMatter.GetScalar("name")
                : null)
            ?? ExtractFirstHeading(body);
        var status = frontMatter.GetScalar("status");
        var edges = ExtractLinkEdges(id, body).ToList();
        var queryView = ExtractQueryViewManifest(id, kind, frontMatter, body);
        var tags = ExtractTags(frontMatter);

        foreach (var source in frontMatter.GetList("sources"))
        {
            edges.Add(new KnowledgeEdge(id, source, null, "summarizes", "frontmatter", null, 1));
        }

        edges.AddRange(ExtractFrontMatterReferences(id, frontMatter));
        AddQueryViewDiagnostics(sourceRoot, relativePath, queryView, diagnostics);

        if (queryView is not null)
        {
            foreach (var source in queryView.Sources)
            {
                edges.Add(new KnowledgeEdge(id, source, null, "includes", "frontmatter", null, 1));
            }
        }

        AddOkfDiagnostics(sourceRoot, relativePath, frontMatter, conceptId, kind, diagnostics, strict);
        var aliases = new[]
            {
                conceptId,
                legacyId,
                PathId(relativePath),
                Path.GetFileNameWithoutExtension(relativePath)
            }
            .Where(alias => !string.IsNullOrWhiteSpace(alias) && !string.Equals(alias, id, StringComparison.OrdinalIgnoreCase))
            .Select(alias => alias!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var contentHash = KnowledgeHasher.HashText(text);
        var bodyTrimmed = body.Trim();
        return new KnowledgeDocument(
            id,
            sourceRoot.Key,
            relativePath,
            kind,
            title,
            status,
            contentHash,
            modifiedUtc,
            frontMatter.Scalars,
            edges,
            queryView,
            bodyTrimmed,
            Preview(bodyTrimmed))
        {
            LibraryKey = sourceRoot.Key,
            ConceptId = conceptId,
            VirtualPath = VirtualPath(sourceRoot, relativePath),
            SourcePath = relativePath,
            SourceHash = contentHash,
            Aliases = aliases,
            Tags = tags,
            ListMetadata = frontMatter.Lists
        };
    }

    /// <summary>
    /// A front-matter value that is a bundle-absolute concept path (<c>spec: /wiki/specs/x.md</c>)
    /// becomes a <c>references</c> edge labelled with its key, so queries can follow it.
    /// </summary>
    private static IEnumerable<KnowledgeEdge> ExtractFrontMatterReferences(string documentId, FrontMatter frontMatter)
    {
        var values = frontMatter.Scalars
            .Select(item => (item.Key, item.Value))
            .Concat(frontMatter.Lists
                .Where(item => !string.Equals(item.Key, "sources", StringComparison.OrdinalIgnoreCase))
                .SelectMany(item => item.Value.Select(value => (item.Key, value))));
        foreach (var (key, value) in values)
        {
            var target = value.Trim();
            if (IsConceptPath(target))
            {
                yield return new KnowledgeEdge(documentId, target, null, "references", "frontmatter", key, 1);
            }
        }
    }

    private static bool IsConceptPath(string value) =>
        value.StartsWith('/')
        && !value.Contains(' ', StringComparison.Ordinal)
        && value.Split('#', 2)[0].EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    private static void AddQueryViewDiagnostics(
        ResolvedKnowledgeRoot root,
        string relativePath,
        KnowledgeQueryViewManifest? queryView,
        List<KnowledgeDiagnostic> diagnostics)
    {
        var match = queryView?.Query is { } query ? RawIndexTableRegex().Match(query) : Match.Empty;
        if (match.Success)
        {
            diagnostics.Add(Diagnostic(
                "VIEW_RAW_TABLE",
                "warning",
                $"The view query reads the internal index table '{match.Value}'. Internal tables can change in any release.",
                root,
                relativePath,
                "view",
                "Query the query schema instead: concepts, properties, links, tags, search, claims, comments, asks."));
        }
    }

    [GeneratedRegex(
        @"\b(documents|document_metadata|document_aliases|document_properties|document_tags|edges|search_index|libraries|query_views|query_view_sources|diagnostics)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawIndexTableRegex();

    private static IReadOnlyList<string> ExtractTags(FrontMatter frontMatter)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new List<string>();
        foreach (var raw in frontMatter.GetList("tags").Concat(frontMatter.GetList("topics")))
        {
            var tag = raw.Trim();
            if (tag.Length == 0 || !seen.Add(tag))
            {
                continue;
            }

            tags.Add(tag);
        }

        return tags;
    }

    private static IEnumerable<KnowledgeEdge> ExtractLinkEdges(string documentId, string body)
    {
        var searchableText = StripFencedCodeBlocks(body);
        foreach (Match match in MarkdownLinkRegex().Matches(searchableText))
        {
            var target = match.Groups["target"].Value.Trim();
            if (IsExternalTarget(target))
            {
                yield return new KnowledgeEdge(
                    documentId,
                    target,
                    null,
                    "cites",
                    "markdown",
                    match.Groups["label"].Value.Trim(),
                    1);
                continue;
            }

            if (IsLocalAssetTarget(target))
            {
                continue;
            }

            yield return new KnowledgeEdge(
                documentId,
                target,
                null,
                "links_to",
                "markdown",
                match.Groups["label"].Value.Trim(),
                1);
        }

        foreach (Match match in WikiLinkRegex().Matches(searchableText))
        {
            var target = match.Groups["target"].Value.Trim();
            yield return new KnowledgeEdge(
                documentId,
                target,
                null,
                "links_to",
                "wiki",
                string.IsNullOrWhiteSpace(match.Groups["label"].Value) ? null : match.Groups["label"].Value.Trim(),
                1);
        }
    }

    private static string StripFencedCodeBlocks(string text)
    {
        var lines = SplitLines(text);
        var kept = new List<string>(lines.Length);
        char? fenceChar = null;
        var fenceLength = 0;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (fenceChar is null)
            {
                if (TryGetFence(trimmed, out var ch, out var len))
                {
                    fenceChar = ch;
                    fenceLength = len;
                    continue;
                }

                kept.Add(line);
            }
            else if (TryGetFence(trimmed, out var ch, out var len)
                && ch == fenceChar
                && len >= fenceLength
                && string.IsNullOrWhiteSpace(trimmed[len..]))
            {
                fenceChar = null;
                fenceLength = 0;
            }
        }

        return string.Join('\n', kept);
    }

    private static bool TryGetFence(string trimmedLine, out char fenceChar, out int fenceLength)
    {
        fenceChar = default;
        fenceLength = 0;
        if (trimmedLine.Length < 3 || (trimmedLine[0] != '`' && trimmedLine[0] != '~'))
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

    private static KnowledgeQueryViewManifest? ExtractQueryViewManifest(
        string documentId,
        string kind,
        FrontMatter frontMatter,
        string body)
    {
        if (!string.Equals(kind, "view", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(frontMatter.GetScalar("cyberdyne_view"), "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var query = frontMatter.GetScalar("cyberdyne_query");
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var sources = frontMatter.GetList("sources")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var rowTemplate = frontMatter.GetScalar("cyberdyne_row")
            ?? frontMatter.GetScalar("cyberdyne_row_template")
            ?? ExtractFence(body, "cyberdyne-row");

        return new KnowledgeQueryViewManifest(
            documentId,
            frontMatter.GetScalar("description"),
            sources,
            frontMatter.GetScalar("cyberdyne_resource"),
            query,
            rowTemplate);
    }

    private static IReadOnlyList<KnowledgeDocument> ResolveTargets(
        IReadOnlyList<ResolvedKnowledgeRoot> roots,
        IReadOnlyList<KnowledgeDocument> documents,
        List<KnowledgeDiagnostic> diagnostics)
    {
        var duplicateIds = documents
            .GroupBy(document => document.Id, IdComparer)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(document => document.RelativePath))}")
            .ToArray();
        foreach (var duplicate in duplicateIds)
        {
            diagnostics.Add(new KnowledgeDiagnostic(
                "DUPLICATE_DOCUMENT_ID",
                "fatal",
                $"Duplicate Markdown document id: {duplicate}.",
                WorkspaceKnowledgeRoots.FallbackRootKey,
                null,
                null,
                null,
                null,
                "okf",
                "Use unique frontmatter ids or remove legacy ids and address documents by libraryKey + conceptId."));
        }

        var conceptCollisions = documents
            .GroupBy(document => document.ConceptId, IdComparer)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(document => $"{document.LibraryKey}:{document.RelativePath}"))}")
            .ToArray();
        foreach (var collision in conceptCollisions)
        {
            diagnostics.Add(new KnowledgeDiagnostic(
                "OKF_CONCEPT_COLLISION",
                "warning",
                $"Multiple mounted libraries expose the same OKF concept id: {collision}.",
                WorkspaceKnowledgeRoots.FallbackRootKey,
                null,
                null,
                null,
                null,
                "okf",
                "Address ambiguous concepts with libraryKey + conceptId."));
        }

        var byId = documents
            .GroupBy(document => document.Id, IdComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), IdComparer);
        foreach (var document in documents)
        {
            foreach (var alias in document.Aliases)
            {
                if (!byId.ContainsKey(alias)
                    && documents.Count(candidate => candidate.Aliases.Contains(alias, IdComparer)
                        || string.Equals(candidate.Id, alias, StringComparison.OrdinalIgnoreCase)) == 1)
                {
                    byId[alias] = document;
                }
            }
        }

        var byPath = documents
            .GroupBy(document => $"{document.RootKey}:{document.RelativePath}", IdComparer)
            .ToDictionary(group => group.Key, group => group.First(), IdComparer);
        var byStem = documents
            .GroupBy(document => Path.GetFileNameWithoutExtension(document.RelativePath), IdComparer)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), IdComparer);

        return documents.Select(document =>
        {
            var edges = document.Edges
                .Select(edge => ResolveEdge(roots, document, edge, byId, byPath, byStem, diagnostics))
                .ToArray();
            return document with { Edges = edges };
        }).ToArray();
    }

    private static KnowledgeEdge ResolveEdge(
        IReadOnlyList<ResolvedKnowledgeRoot> roots,
        KnowledgeDocument fromDocument,
        KnowledgeEdge edge,
        IReadOnlyDictionary<string, KnowledgeDocument> byId,
        IReadOnlyDictionary<string, KnowledgeDocument> byPath,
        IReadOnlyDictionary<string, KnowledgeDocument> byStem,
        List<KnowledgeDiagnostic> diagnostics)
    {
        var resolved = ResolveReference(roots, fromDocument, edge.Target, byId, byPath, byStem);
        AddLinkDiagnostic(fromDocument, edge, resolved, diagnostics);
        return edge with { ToDocumentId = resolved.DocumentId };
    }

    private static ReferenceResolution ResolveReference(
        IReadOnlyList<ResolvedKnowledgeRoot> roots,
        KnowledgeDocument? fromDocument,
        string reference,
        IReadOnlyDictionary<string, KnowledgeDocument> byId,
        IReadOnlyDictionary<string, KnowledgeDocument> byPath,
        IReadOnlyDictionary<string, KnowledgeDocument> byStem)
    {
        var target = reference.Split('?', 2)[0].Trim();
        var documentPart = target.Split('#', 2)[0];
        KnowledgeDocument? document = null;
        var status = "not_found";

        if (string.IsNullOrWhiteSpace(documentPart) && fromDocument is not null)
        {
            document = fromDocument;
        }
        else if (byId.TryGetValue(documentPart, out var byIdDocument))
        {
            document = byIdDocument;
        }
        else if (documentPart.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            var path = NormalizeRelativeReference(roots, fromDocument, documentPart);
            if (path is not null)
            {
                byPath.TryGetValue($"{path.Value.RootKey}:{path.Value.RelativePath}", out document);
            }
            else
            {
                status = "escaped_root";
            }
        }
        else
        {
            byStem.TryGetValue(documentPart, out document);
            if (document is null && documentPart.Contains('/', StringComparison.Ordinal))
            {
                byId.TryGetValue(documentPart.TrimStart('/'), out document);
            }
        }

        return document is null
            ? new ReferenceResolution(null, status)
            : new ReferenceResolution(document.Id, "resolved");
    }

    private static bool IsIgnored(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment is ".git" or ".vs" or "bin" or "obj" or "node_modules" or "_mcpprobe"
                or ".obsidian" or ".trash" or ".venv" or "venv" or "dist" or ".docusaurus" or ".next"
                || segment.StartsWith(".tmpbuild", StringComparison.OrdinalIgnoreCase)
                || segment.StartsWith(".tmpsdk", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (segment == ".cyberdyne" && i < segments.Length - 1)
            {
                var nextSegment = segments[i + 1];
                if (nextSegment is "data" or "keys" or "logs" or "publish")
                {
                    return true;
                }
            }
            if (segment == ".claude" && i < segments.Length - 1 && segments[i + 1] is "worktrees")
            {
                return true;
            }
        }

        return false;
    }

    private static (string RootKey, string RelativePath)? NormalizeRelativeReference(
        IReadOnlyList<ResolvedKnowledgeRoot> roots,
        KnowledgeDocument? fromDocument,
        string reference)
    {
        var root = roots.FirstOrDefault(candidate => string.Equals(
            candidate.Key,
            fromDocument?.RootKey ?? roots.FirstOrDefault()?.Key,
            StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            return null;
        }

        var rootPath = Path.GetFullPath(root.Path);
        var baseDirectory = string.IsNullOrWhiteSpace(fromDocument?.RelativePath)
            ? ""
            : Path.GetDirectoryName(fromDocument.RelativePath.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        var normalizedReference = reference.Replace('\\', '/');
        var combined = normalizedReference.StartsWith("/", StringComparison.Ordinal)
            ? Path.GetFullPath(Path.Combine(rootPath, normalizedReference.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))
            : Path.GetFullPath(Path.Combine(rootPath, baseDirectory, normalizedReference.Replace('/', Path.DirectorySeparatorChar)));
        if (!WorkspaceKnowledgeRoots.IsWithinRoot(rootPath, combined))
        {
            return null;
        }

        return (root.Key, Path.GetRelativePath(rootPath, combined).Replace('\\', '/'));
    }

    private static string ToRelativePath(string root, string file) =>
        Path.GetRelativePath(root, file).Replace('\\', '/');

    private static string ConceptId(ResolvedKnowledgeRoot root, string relativePath)
    {
        var virtualPath = VirtualPath(root, relativePath);
        return Path.ChangeExtension(virtualPath, null)?.Replace('\\', '/') ?? virtualPath;
    }

    private static string InternalDocumentId(ResolvedKnowledgeRoot root, string conceptId) =>
        string.Equals(root.Key, WorkspaceKnowledgeRoots.FallbackRootKey, StringComparison.OrdinalIgnoreCase)
            ? conceptId
            : $"{root.Key}:{conceptId}";

    private static string VirtualPath(ResolvedKnowledgeRoot root, string relativePath)
    {
        var normalizedRelativePath = relativePath.Replace('\\', '/').TrimStart('/');
        var mount = root.MountPath.Trim('/');
        return string.IsNullOrWhiteSpace(mount)
            ? normalizedRelativePath
            : $"{mount}/{normalizedRelativePath}";
    }

    private static string PathId(string relativePath)
    {
        var withoutExtension = Path.ChangeExtension(relativePath, null) ?? relativePath;
        return string.Join('.', withoutExtension
            .Split('/', '\\')
            .Select(part => KnowledgeTagGraph.Slug(part) is { Length: > 0 } slug ? slug : "document"));
    }

    private static string Preview(string value)
    {
        var preview = WhitespaceRegex().Replace(value, " ").Trim();
        return preview.Length <= 180 ? preview : $"{preview[..177]}...";
    }

    private static string[] SplitLines(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n');

    internal static bool IsExternalTarget(string target) =>
        target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
        || target.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

    private static bool IsSkillManifest(string relativePath) =>
        string.Equals(Path.GetFileName(relativePath), "SKILL.md", StringComparison.OrdinalIgnoreCase);

    private static bool IsBootstrapDoc(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath);
        return fileName.Equals("README.md", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> NonMarkdownAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".ico", ".bmp",
        ".pdf", ".zip", ".tar", ".gz", ".csv", ".tsv", ".xlsx", ".docx", ".pptx",
        ".mp4", ".webm", ".mov", ".mp3", ".wav",
        ".json", ".yaml", ".yml", ".toml", ".xml", ".html", ".htm", ".css", ".js", ".ts", ".tsx", ".jsx",
        ".cs", ".csproj", ".sln", ".slnx", ".razor", ".py", ".go", ".rs", ".java", ".sh", ".ps1", ".bat", ".sql", ".txt"
    };

    private static bool IsLocalAssetTarget(string target)
    {
        var pathPart = target.Split('?', 2)[0].Split('#', 2)[0].Trim();
        if (pathPart.Length == 0 || pathPart.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var extension = Path.GetExtension(pathPart);
        if (string.IsNullOrEmpty(extension))
        {
            return false;
        }

        return NonMarkdownAssetExtensions.Contains(extension)
            || pathPart.Contains('/', StringComparison.Ordinal)
            || pathPart.Contains('\\', StringComparison.Ordinal);
    }

    private static string? ExtractFirstHeading(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        foreach (var line in SplitLines(StripFencedCodeBlocks(body)))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 2 && trimmed[0] == '#' && trimmed[1] == ' ')
            {
                var heading = trimmed[2..].Trim().TrimEnd('#').Trim();
                if (heading.Length > 0)
                {
                    return heading;
                }
            }
        }

        return null;
    }

    private static void AddFrontMatterDiagnostics(
        ResolvedKnowledgeRoot root,
        string relativePath,
        FrontMatter frontMatter,
        List<KnowledgeDiagnostic> diagnostics,
        bool strict)
    {
        if (!frontMatter.HasBlock)
        {
            if (strict && !IsBootstrapDoc(relativePath))
            {
                diagnostics.Add(Diagnostic(
                    "OKF_FRONTMATTER_MISSING",
                    "error",
                    "OKF concept documents must start with YAML frontmatter.",
                    root,
                    relativePath,
                    "frontmatter"));
            }

            return;
        }

        if (!frontMatter.IsTerminated)
        {
            diagnostics.Add(Diagnostic(
                "OKF_FRONTMATTER_UNTERMINATED",
                "error",
                "Frontmatter starts with --- but does not contain a closing --- delimiter.",
                root,
                relativePath,
                "frontmatter"));
        }

        foreach (var duplicateKey in frontMatter.DuplicateKeys)
        {
            diagnostics.Add(Diagnostic(
                "OKF_FRONTMATTER_DUPLICATE_KEY",
                "warning",
                $"Frontmatter key '{duplicateKey}' is declared more than once.",
                root,
                relativePath,
                "frontmatter"));
        }

        foreach (var invalidLine in frontMatter.InvalidLines.Take(5))
        {
            diagnostics.Add(Diagnostic(
                "OKF_FRONTMATTER_INVALID_LINE",
                "error",
                $"Frontmatter line is not a supported YAML scalar or list item: {invalidLine.Trim()}",
                root,
                relativePath,
                "frontmatter"));
        }
    }

    private static void AddOkfDiagnostics(
        ResolvedKnowledgeRoot root,
        string relativePath,
        FrontMatter frontMatter,
        string conceptId,
        string kind,
        List<KnowledgeDiagnostic> diagnostics,
        bool strict)
    {
        var isSkillManifest = IsSkillManifest(relativePath);
        var isBootstrapDoc = IsBootstrapDoc(relativePath);

        if (strict
            && frontMatter.HasBlock
            && string.IsNullOrWhiteSpace(frontMatter.GetScalar("type"))
            && !isSkillManifest
            && !isBootstrapDoc)
        {
            diagnostics.Add(Diagnostic(
                "OKF_TYPE_MISSING",
                "error",
                "OKF frontmatter requires a top-level 'type' field.",
                root,
                relativePath,
                "okf"));
        }

        var hasTitle = !string.IsNullOrWhiteSpace(frontMatter.GetScalar("title"))
            || (isSkillManifest && !string.IsNullOrWhiteSpace(frontMatter.GetScalar("name")));
        if (strict && frontMatter.HasBlock && !hasTitle && !isBootstrapDoc)
        {
            diagnostics.Add(Diagnostic(
                "OKF_TITLE_MISSING",
                "warning",
                "OKF recommends a top-level 'title' field for previews and display.",
                root,
                relativePath,
                "okf"));
        }

        if (strict && frontMatter.HasBlock && string.IsNullOrWhiteSpace(frontMatter.GetScalar("description")) && !isBootstrapDoc)
        {
            diagnostics.Add(Diagnostic(
                "OKF_DESCRIPTION_MISSING",
                "info",
                "OKF recommends a top-level 'description' field for snippets and previews.",
                root,
                relativePath,
                "okf"));
        }

        var fileName = Path.GetFileName(relativePath);
        if (strict
            && (fileName.Equals("index.md", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("log.md", StringComparison.OrdinalIgnoreCase))
            && !string.Equals(kind, "workspace_index", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(kind, "log", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(Diagnostic(
                "OKF_RESERVED_FILENAME",
                "warning",
                $"{fileName} is reserved by OKF for directory metadata/history and should not be used as a normal concept document.",
                root,
                relativePath,
                "okf"));
        }

        if (string.Equals(kind, "workspace_index", StringComparison.OrdinalIgnoreCase)
            && WorkspaceOnboardingProfile.ComposeServerInstructions(WorkspaceOnboardingProfile.ReadInstructions(frontMatter)).Length is var length
            && length > WorkspaceOnboardingProfile.ServerInstructionsLimit)
        {
            diagnostics.Add(Diagnostic(
                "SERVER_INSTRUCTIONS_TOO_LONG",
                "warning",
                $"The server instructions are {length} characters with the built-in bootstrap text. Claude Code cuts them after {WorkspaceOnboardingProfile.ServerInstructionsLimit}, so agents do not see the last rules.",
                root,
                relativePath,
                "frontmatter",
                "Shorten the 'instructions' field, or move detail to a doc or a skill."));
        }

        var legacyId = frontMatter.GetScalar("id");
        if (!string.IsNullOrWhiteSpace(legacyId)
            && !string.Equals(legacyId, conceptId, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(Diagnostic(
                "OKF_LEGACY_ID_ALIAS",
                "info",
                $"Frontmatter id '{legacyId}' is treated as a legacy alias; the OKF concept id is '{conceptId}'.",
                root,
                relativePath,
                "okf"));
        }

        var stage = frontMatter.GetScalar("stage");
        if (string.Equals(kind, "idea", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(stage)
            && !IdeaStages.IsValid(stage))
        {
            diagnostics.Add(Diagnostic(
                "IDEA_STAGE_INVALID",
                "error",
                $"Idea stage '{stage}' is not one of: {string.Join(", ", IdeaStages.All)}.",
                root,
                relativePath,
                "idea"));
        }
    }

    private static void AddLinkDiagnostic(
        KnowledgeDocument fromDocument,
        KnowledgeEdge edge,
        ReferenceResolution resolved,
        List<KnowledgeDiagnostic> diagnostics)
    {
        if (!string.Equals(edge.Kind, "links_to", StringComparison.OrdinalIgnoreCase)
            || resolved.Status == "resolved")
        {
            return;
        }

        var (code, severity, message, help) = resolved.Status switch
        {
            "escaped_root" => (
                "LINK_ESCAPES_ROOT",
                "error",
                $"Link target '{edge.Target}' escapes the OKF library root.",
                "Use a bundle-absolute Markdown link inside the mounted library."),
            _ => (
                "LINK_UNRESOLVED",
                "warning",
                $"Link target was not resolved: {edge.Target}.",
                "Use a valid bundle-absolute Markdown link such as [Title](/path/to/concept.md).")
        };

        diagnostics.Add(new KnowledgeDiagnostic(
            code,
            severity,
            message,
            fromDocument.LibraryKey,
            fromDocument.RelativePath,
            fromDocument.Id,
            edge.Target,
            null,
            "links",
            help));
    }

    private static KnowledgeDiagnostic Diagnostic(
        string code,
        string severity,
        string message,
        ResolvedKnowledgeRoot root,
        string relativePath,
        string source,
        string? help = null) =>
        new(code, severity, message, root.Key, relativePath, null, null, null, source, help);

    private static KnowledgeValidationResult ValidationResult(IReadOnlyList<KnowledgeDiagnostic> diagnostics)
    {
        var fatal = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "fatal"));
        var errors = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "error"));
        var warnings = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "warning"));
        var info = diagnostics.Count(diagnostic => IsSeverity(diagnostic, "info"));
        var state = fatal > 0 ? "fatal" : errors > 0 ? "errors" : warnings > 0 ? "warnings" : "ok";
        return new KnowledgeValidationResult(state, fatal, errors, warnings, info, diagnostics);
    }

    private static bool IsSeverity(KnowledgeDiagnostic diagnostic, string severity) =>
        string.Equals(diagnostic.Severity, severity, StringComparison.OrdinalIgnoreCase);

    private static string? ExtractFence(string body, string language)
    {
        var lines = SplitLines(body);
        var open = $"```{language}";
        var inFence = false;
        var captured = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (!inFence)
            {
                if (trimmed.Equals(open, StringComparison.OrdinalIgnoreCase))
                {
                    inFence = true;
                }
                continue;
            }

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                return string.Join('\n', captured).Trim();
            }

            captured.Add(line);
        }

        return null;
    }

    private sealed record ReferenceResolution(string? DocumentId, string Status);

    [GeneratedRegex(@"(?<!!)\[(?<label>[^\]]+)\]\((?<target>[^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(?<!!)\[\[(?<target>[^\]|]+)(?:\|(?<label>[^\]]+))?\]\]")]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
