namespace Cyberdyne.Storage;

public sealed record GitWorktreeInfo(
    string WorktreePath,
    string MainRepoRoot,
    bool IsWorktree,
    string? Branch,
    string? HeadSha);

/// <summary>
/// Resolves git repository and worktree metadata purely from the filesystem (<c>.git</c> file/directory,
/// <c>commondir</c>, and <c>HEAD</c>) without spawning <c>git.exe</c>.
/// </summary>
public static class GitWorktreeResolver
{
    public static GitWorktreeInfo? Resolve(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        string current;
        try
        {
            current = Path.GetFullPath(startDirectory.Trim());
        }
        catch
        {
            return null;
        }

        if (File.Exists(current))
        {
            current = Path.GetDirectoryName(current) ?? current;
        }

        while (!string.IsNullOrWhiteSpace(current))
        {
            var dotGit = Path.Combine(current, ".git");
            if (Directory.Exists(dotGit))
            {
                var (branch, headSha) = ReadHead(dotGit);
                return new GitWorktreeInfo(current, current, IsWorktree: false, branch, headSha);
            }

            if (File.Exists(dotGit))
            {
                var gitDir = ReadGitDirPointer(current, dotGit);
                if (gitDir is null)
                {
                    return null;
                }

                var mainRepoRoot = ResolveMainRepoRoot(gitDir) ?? current;
                var (branch, headSha) = ReadHead(gitDir);
                return new GitWorktreeInfo(
                    current,
                    mainRepoRoot,
                    IsWorktree: !string.Equals(current, mainRepoRoot, StringComparison.OrdinalIgnoreCase),
                    branch,
                    headSha);
            }

            var parent = Directory.GetParent(current);
            if (parent is null)
            {
                break;
            }

            current = parent.FullName;
        }

        return null;
    }

    /// <summary>
    /// True when the main repo at <paramref name="mainRepoRoot"/> lists <paramref name="worktreePath"/> as one
    /// of its linked worktrees: some <c>.git/worktrees/&lt;name&gt;/gitdir</c> file points back at the
    /// worktree's <c>.git</c> file. The worktree's own <c>.git</c> file cannot prove this on its own.
    /// </summary>
    public static bool IsRegisteredWorktree(string worktreePath, string mainRepoRoot)
    {
        try
        {
            var worktreesDir = Path.Combine(mainRepoRoot, ".git", "worktrees");
            if (!Directory.Exists(worktreesDir))
            {
                return false;
            }

            var expected = Path.GetFullPath(Path.Combine(worktreePath, ".git"));
            foreach (var registration in Directory.EnumerateDirectories(worktreesDir))
            {
                var gitdirFile = Path.Combine(registration, "gitdir");
                if (!File.Exists(gitdirFile))
                {
                    continue;
                }

                var raw = File.ReadAllText(gitdirFile).Trim();
                if (raw.Length == 0)
                {
                    continue;
                }

                var pointed = Path.IsPathRooted(raw)
                    ? Path.GetFullPath(raw)
                    : Path.GetFullPath(Path.Combine(registration, raw));
                if (string.Equals(pointed, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static string? ReadGitDirPointer(string worktreeDir, string dotGitFile)
    {
        try
        {
            var line = File.ReadLines(dotGitFile)
                .FirstOrDefault(candidate => candidate.TrimStart().StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            var rawPath = line[(line.IndexOf(':') + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return null;
            }

            return Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(worktreeDir, rawPath));
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveMainRepoRoot(string gitDir)
    {
        try
        {
            var commonGitDir = ResolveCommonGitDir(gitDir);
            var trimmed = commonGitDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(Path.GetFileName(trimmed), ".git", StringComparison.OrdinalIgnoreCase))
            {
                return Directory.GetParent(trimmed)?.FullName;
            }

            return trimmed;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveCommonGitDir(string gitDir)
    {
        var commonDirFile = Path.Combine(gitDir, "commondir");
        if (File.Exists(commonDirFile))
        {
            var rawCommon = File.ReadAllText(commonDirFile).Trim();
            if (!string.IsNullOrWhiteSpace(rawCommon))
            {
                return Path.IsPathRooted(rawCommon)
                    ? Path.GetFullPath(rawCommon)
                    : Path.GetFullPath(Path.Combine(gitDir, rawCommon));
            }
        }

        return Path.GetFullPath(gitDir);
    }

    private static (string? Branch, string? HeadSha) ReadHead(string gitDir)
    {
        try
        {
            var headFile = Path.Combine(gitDir, "HEAD");
            if (!File.Exists(headFile))
            {
                return (null, null);
            }

            var content = File.ReadAllText(headFile).Trim();
            if (content.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            {
                var reference = content["ref:".Length..].Trim();
                var branch = reference.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
                    ? reference["refs/heads/".Length..]
                    : reference;
                var sha = ResolveRefSha(gitDir, reference);
                return (branch, sha);
            }

            return (null, string.IsNullOrWhiteSpace(content) ? null : content);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? ResolveRefSha(string gitDir, string reference)
    {
        var refRelative = reference.Replace('/', Path.DirectorySeparatorChar);
        var localRef = Path.Combine(gitDir, refRelative);
        if (File.Exists(localRef))
        {
            return File.ReadAllText(localRef).Trim();
        }

        var fullGitDir = Path.GetFullPath(gitDir);
        var commonDir = ResolveCommonGitDir(gitDir);
        if (!string.Equals(commonDir, fullGitDir, StringComparison.OrdinalIgnoreCase))
        {
            var commonRef = Path.Combine(commonDir, refRelative);
            if (File.Exists(commonRef))
            {
                return File.ReadAllText(commonRef).Trim();
            }
        }

        return ReadPackedRef(Path.Combine(commonDir, "packed-refs"), reference);
    }

    private static string? ReadPackedRef(string packedRefsPath, string reference)
    {
        if (!File.Exists(packedRefsPath))
        {
            return null;
        }

        foreach (var rawLine in File.ReadLines(packedRefsPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or '^')
            {
                continue;
            }

            var space = line.IndexOf(' ');
            if (space <= 0 || space >= line.Length - 1)
            {
                continue;
            }

            var refName = line[(space + 1)..].Trim();
            if (string.Equals(refName, reference, StringComparison.Ordinal))
            {
                return line[..space];
            }
        }

        return null;
    }
}
