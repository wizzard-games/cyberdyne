using Cyberdyne.Storage;

namespace Cyberdyne.Knowledge;

public sealed record ResolvedKnowledgeRoot(
    string Key,
    string Path,
    string Visibility,
    string? Mount,
    string Access = "readwrite",
    string? SourceUri = null,
    string? Version = null,
    string? Title = null)
{
    public string LibraryKey => Key;

    public string MountPath => WorkspaceKnowledgeRoots.NormalizeMount(Mount);
}

public static class WorkspaceKnowledgeRoots
{
    public const string FallbackRootKey = "workspace";
    public const string GlobalRootKey = "global";
    public const string GlobalMount = "/global";

    public static IReadOnlyList<ResolvedKnowledgeRoot> Resolve(WorkspaceRecord workspace, string? globalKbRoot = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var resolved = ResolveWorkspaceOnly(workspace);
        return AppendInheritedGlobalRoot(resolved, globalKbRoot);
    }

    private static List<ResolvedKnowledgeRoot> ResolveWorkspaceOnly(WorkspaceRecord workspace)
    {
        if (workspace.Knowledge?.Libraries is { Count: > 0 } configuredLibraries)
        {
            return configuredLibraries
                .Where(library => !string.IsNullOrWhiteSpace(library.Key) && !string.IsNullOrWhiteSpace(library.Path))
                .Select(library => new ResolvedKnowledgeRoot(
                    library.Key.Trim(),
                    Path.GetFullPath(library.Path.Trim()),
                    string.IsNullOrWhiteSpace(library.Visibility) ? "repo" : library.Visibility.Trim(),
                    NormalizeMount(library.Mount),
                    string.IsNullOrWhiteSpace(library.Access) ? "readwrite" : library.Access.Trim(),
                    Clean(library.SourceUri),
                    Clean(library.Version),
                    Clean(library.Title)))
                .ToList();
        }

        if (workspace.Knowledge?.Roots is { Count: > 0 } configuredRoots)
        {
            return configuredRoots
                .Where(root => !string.IsNullOrWhiteSpace(root.Key) && !string.IsNullOrWhiteSpace(root.Path))
                .Select(root => new ResolvedKnowledgeRoot(
                    root.Key.Trim(),
                    Path.GetFullPath(root.Path.Trim()),
                    string.IsNullOrWhiteSpace(root.Visibility) ? "repo" : root.Visibility.Trim(),
                    NormalizeMount(root.Mount)))
                .ToList();
        }

        return string.IsNullOrWhiteSpace(workspace.RootPath)
            ? []
            : [new ResolvedKnowledgeRoot(FallbackRootKey, Path.GetFullPath(workspace.RootPath), "repo", "/")];
    }

    private static IReadOnlyList<ResolvedKnowledgeRoot> AppendInheritedGlobalRoot(
        List<ResolvedKnowledgeRoot> roots,
        string? globalKbRoot)
    {
        if (string.IsNullOrWhiteSpace(globalKbRoot))
        {
            return roots;
        }

        var fullGlobalPath = Path.GetFullPath(globalKbRoot.Trim());
        if (!Directory.Exists(fullGlobalPath))
        {
            return roots;
        }

        if (!roots.Any(root => IsGlobal(root, fullGlobalPath)))
        {
            roots.Add(new ResolvedKnowledgeRoot(
                GlobalRootKey,
                fullGlobalPath,
                Visibility: "global",
                Mount: GlobalMount,
                Access: "readwrite",
                Title: "Global Knowledge Base"));
        }

        return roots;
    }

    /// <summary>Whether a library is the Global kb, inherited or mounted by the workspace under a key of its own.</summary>
    public static bool IsGlobal(ResolvedKnowledgeRoot root, string globalKbRoot) =>
        string.Equals(root.Key, GlobalRootKey, StringComparison.OrdinalIgnoreCase)
        || string.Equals(
            Path.TrimEndingDirectorySeparator(root.Path),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(globalKbRoot)),
            StringComparison.OrdinalIgnoreCase);

    public static string? ResolveDocumentPath(
        WorkspaceRecord workspace,
        WorkspaceDocumentRef? reference,
        string fallbackRelativePath,
        string? globalKbRoot = null)
    {
        var roots = Resolve(workspace, globalKbRoot);
        if (roots.Count == 0)
        {
            return null;
        }

        var rootKey = string.IsNullOrWhiteSpace(reference?.RootKey)
            ? roots[0].Key
            : reference!.RootKey!.Trim();
        var relativePath = string.IsNullOrWhiteSpace(reference?.RelativePath)
            ? fallbackRelativePath
            : reference!.RelativePath!.Trim();
        var root = roots.FirstOrDefault(candidate => string.Equals(candidate.Key, rootKey, StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            return null;
        }

        var safeRelativePath = relativePath.Replace('\\', '/').TrimStart('/');
        var fullPath = Path.GetFullPath(Path.Combine(root.Path, safeRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        return IsWithinRoot(root.Path, fullPath) ? fullPath : null;
    }

    public static ResolvedKnowledgeRoot? FindRoot(WorkspaceRecord workspace, string rootKey, string? globalKbRoot = null) =>
        Resolve(workspace, globalKbRoot).FirstOrDefault(root => string.Equals(root.Key, rootKey, StringComparison.OrdinalIgnoreCase));

    public static string NormalizeMount(string? mount)
    {
        if (string.IsNullOrWhiteSpace(mount))
        {
            return "/";
        }

        var normalized = mount.Trim().Replace('\\', '/').Trim();
        if (normalized.Length == 0 || normalized == ".")
        {
            return "/";
        }

        if (!normalized.StartsWith("/", StringComparison.Ordinal))
        {
            normalized = "/" + normalized;
        }

        while (normalized.Length > 1 && normalized.EndsWith("/", StringComparison.Ordinal))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static bool IsWithinRoot(string? rootPath, string? candidatePath, bool allowEqual = false)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedCandidate = Path.GetFullPath(candidatePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (allowEqual && string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
