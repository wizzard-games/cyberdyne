using ModelContextProtocol.Extensions.Skills;

namespace Cyberdyne.Knowledge;

/// <summary>
/// The served <c>skill://</c> URI and SHA-256 digest of every file in the skill that owns a Knowledge path.
/// <see cref="KnowledgeMutationService"/> takes one snapshot before a write and one after it.
/// The URIs that differ are the skill files that changed for Skills clients.
/// </summary>
internal static class SkillFileSnapshot
{
    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    public static IReadOnlyDictionary<string, string> Capture(string libraryRoot, string fullPath)
    {
        var skillDirectory = FindSkillDirectory(libraryRoot, fullPath);
        if (skillDirectory is null)
        {
            return Empty;
        }

        try
        {
            var entries = McpServerSkillPackage.CreateFromDirectory(skillDirectory).Skill.ProtocolSkill?.Resources?.Entries;
            return entries is null
                ? Empty
                : entries.ToDictionary(entry => entry.Uri, entry => entry.Digest, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // An invalid or unreadable skill is not served, so it has no files to snapshot.
            return Empty;
        }
    }

    /// <summary>Returns every URI that one snapshot has and the other lacks, or that has a different digest.</summary>
    public static IReadOnlyList<string> ChangedUris(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after) =>
        before.Keys
            .Union(after.Keys, StringComparer.Ordinal)
            .Where(uri => !before.TryGetValue(uri, out var oldDigest)
                || !after.TryGetValue(uri, out var newDigest)
                || !string.Equals(oldDigest, newDigest, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Finds the nearest directory, from the file's own directory up to the library root, that contains a <c>SKILL.md</c>.
    /// </summary>
    private static string? FindSkillDirectory(string libraryRoot, string fullPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(libraryRoot));
        var directory = Path.GetDirectoryName(Path.GetFullPath(fullPath));
        while (directory is not null && directory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(directory, SkillsProtocol.SkillFileName)))
            {
                return directory;
            }

            if (directory.Length <= root.Length)
            {
                break;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }
}
