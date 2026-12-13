namespace Cyberdyne.Storage;

/// <summary>
/// Resolves a path to the file it really names, following symbolic links and junctions in every
/// component. A containment check on the unresolved string can be escaped by a link inside the
/// checked folder that points outside it.
/// </summary>
public static class FinalPath
{
    private const int MaxLinkHops = 40;

    public static string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var segments = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        var hops = 0;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is null)
            {
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                throw new IOException($"Too many links while resolving '{path}'.");
            }

            var target = info.ResolveLinkTarget(returnFinalTarget: true)
                ?? throw new IOException($"Link '{current}' could not be resolved.");
            current = Path.GetFullPath(target.FullName);
        }

        return current;
    }
}
