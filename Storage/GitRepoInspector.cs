using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cyberdyne.Storage;

public sealed record GitWorktreeStatus(
    string Path,
    string? Branch,
    string? HeadSha,
    bool IsMain,
    bool IsDetached,
    bool IsBare,
    bool IsPrunable,
    bool IsDirty,
    int StagedCount,
    int UnstagedCount,
    int UntrackedCount,
    int Ahead,
    int Behind,
    string? Upstream)
{
    public bool TrackingKnown { get; init; }
    internal bool StatusAvailable { get; init; }
}

public sealed record WorktreeComparison(
    GitWorktreeStatus Checkout, int? Ahead, int? Behind, string? CommitDate, string? FirstParent)
{
    // A merge commit needs an explicit first-parent comparison to show its files.
    public GitDiffRequest? Preview()
    {
        if (!Checkout.StatusAvailable) return null;
        if (Checkout.IsDirty)
            return new(WorktreePath: Checkout.IsMain ? null : Checkout.Path, IncludePatch: false);
        if (Checkout.HeadSha is not { } sha || CommitDate is null) return null;
        return FirstParent is null
            ? new(Commit: sha, IncludePatch: false)
            : new(BaseRef: FirstParent, HeadRef: sha, IncludePatch: false);
    }
}

public sealed record GitRefSummary(
    string Name,
    string Kind,
    string Sha,
    string? Subject = null,
    DateTimeOffset? CommittedAt = null);

public sealed record GitRepoOverview(
    bool Ok,
    string? Error,
    string RepoRoot,
    IReadOnlyList<GitWorktreeStatus> Worktrees,
    IReadOnlyList<GitRefSummary> Branches,
    IReadOnlyList<GitRefSummary> Tags,
    IReadOnlyList<GitRefSummary> RecentCommits);

public sealed record GitDiffFile(
    string Path,
    string? OldPath,
    string Status,
    int Additions,
    int Deletions,
    bool IsBinary,
    string Patch);

public sealed record GitDiffResult(
    bool Ok,
    string? Error,
    string RepoRoot,
    string Mode,
    string? BaseRef,
    string? HeadRef,
    string? WorktreePath,
    string? PathFilter,
    int TotalFiles,
    int TotalAdditions,
    int TotalDeletions,
    bool Truncated,
    IReadOnlyList<GitDiffFile> Files)
{
    // Retain the resolved command for this listing only. Never expose it in MCP JSON.
    internal IReadOnlyList<string> PatchArgs { get; init; } = [];
}

public sealed record GitDiffRequest(
    string? BaseRef = null,
    string? HeadRef = null,
    string? Commit = null,
    string? WorktreePath = null,
    bool StagedOnly = false,
    bool MergeBase = false,
    string? PathFilter = null,
    bool IncludePatch = true,
    int MaxPatchBytes = 200_000);

/// <summary>
/// Read-only git CLI wrapper for inspecting worktrees, branches, commits, status, and diffs.
/// Never executes mutating git commands.
/// </summary>
public sealed class GitRepoInspector
{
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(15);

    public async Task<GitRepoOverview> GetOverviewAsync(
        string workspaceRootPath,
        int recentCommitLimit = 20,
        CancellationToken cancellationToken = default)
    {
        var resolved = GitWorktreeResolver.Resolve(workspaceRootPath);
        if (resolved is null)
        {
            return new GitRepoOverview(false, "Directory is not inside a git repository.", workspaceRootPath, [], [], [], []);
        }

        var repoRoot = resolved.MainRepoRoot;
        var worktrees = await ListWorktreesAsync(repoRoot, cancellationToken);
        var branches = await ListRefsAsync(repoRoot, "refs/heads", "branch", 100, cancellationToken);
        var tags = await ListRefsAsync(repoRoot, "refs/tags", "tag", 50, cancellationToken);
        var commits = await ListRecentCommitsAsync(repoRoot, Math.Clamp(recentCommitLimit, 1, 100), cancellationToken);

        return new GitRepoOverview(true, null, repoRoot, worktrees, branches, tags, commits);
    }

    public async Task<IReadOnlyList<GitWorktreeStatus>> ListWorktreesAsync(
        string workspaceRootPath,
        CancellationToken cancellationToken = default)
    {
        var resolved = GitWorktreeResolver.Resolve(workspaceRootPath);
        if (resolved is null)
        {
            return [];
        }

        var repoRoot = resolved.MainRepoRoot;
        var listResult = await RunGitAsync(repoRoot, ["worktree", "list", "--porcelain"], cancellationToken);
        if (!listResult.Ok)
        {
            return [];
        }

        var entries = ParseWorktreePorcelain(listResult.StdOut);
        var results = new GitWorktreeStatus[entries.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, entries.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (i, token) =>
        {
            var entry = entries[i];
            var isMain = i == 0 || string.Equals(NormalizePath(entry.Path), NormalizePath(repoRoot), StringComparison.OrdinalIgnoreCase);

            var available = false;
            var trackingKnown = false;
            var staged = 0;
            var unstaged = 0;
            var untracked = 0;
            var ahead = 0;
            var behind = 0;
            string? upstream = null;

            if (!entry.IsBare && !entry.IsPrunable && Directory.Exists(entry.Path))
            {
                var status = await RunGitAsync(entry.Path, ["status", "--porcelain=v2", "--branch"], token);
                if (status.Ok)
                {
                    available = true;
                    trackingKnown = status.StdOut.Contains("# branch.ab ", StringComparison.Ordinal);
                    (staged, unstaged, untracked, ahead, behind, upstream) = ParseStatusV2(status.StdOut);
                }
            }

            results[i] = new GitWorktreeStatus(
                Path: entry.Path,
                Branch: entry.Branch,
                HeadSha: entry.HeadSha,
                IsMain: isMain,
                IsDetached: entry.IsDetached,
                IsBare: entry.IsBare,
                IsPrunable: entry.IsPrunable,
                IsDirty: staged > 0 || unstaged > 0 || untracked > 0,
                StagedCount: staged,
                UnstagedCount: unstaged,
                UntrackedCount: untracked,
                Ahead: ahead,
                Behind: behind,
                Upstream: upstream) { StatusAvailable = available, TrackingKnown = trackingKnown };
        });

        return results;
    }

    public async Task<IReadOnlyList<WorktreeComparison>> CompareWorktreesAsync(
        string root, CancellationToken cancellationToken = default)
    {
        var checkouts = await ListWorktreesAsync(root, cancellationToken);
        if (checkouts.Count == 0) return [];
        // Ahead/behind from status is relative to each tracking branch. The board
        // uses one common baseline, the primary checkout at the time of the scan.
        var baseline = checkouts[0].HeadSha;
        var heads = checkouts.Select(c => c.HeadSha).OfType<string>().Distinct().ToArray();
        var details = new System.Collections.Concurrent.ConcurrentDictionary<string,
            (int? Ahead, int? Behind, string? Date, string? Parent)>();
        await Parallel.ForEachAsync(heads,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, async (head, token) =>
        {
            if (!IsSafeRef(head) || head.All(c => c == '0')) return;
            var log = await RunGitAsync(root, ["log", "-1", "--format=%cs %P", head, "--"], token);
            if (!log.Ok) return;
            var fields = log.StdOut.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0) return;
            int? ahead = null, behind = null;
            if (head == baseline) ahead = behind = 0;
            else if (!string.IsNullOrEmpty(baseline) && IsSafeRef(baseline))
            {
                var count = await RunGitAsync(root, ["rev-list", "--left-right", "--count", $"{baseline}...{head}", "--"], token);
                var parts = count.StdOut.Trim().Split('\t');
                if (count.Ok && parts.Length == 2 && int.TryParse(parts[0], out var left) && int.TryParse(parts[1], out var right))
                    (ahead, behind) = (right, left);
            }
            details[head] = (ahead, behind, fields[0], fields.Length > 2 ? fields[1] : null);
        });
        return checkouts.Select(c =>
        {
            var info = details.GetValueOrDefault(c.HeadSha ?? "");
            return new WorktreeComparison(c, info.Ahead, info.Behind, info.Date, info.Parent);
        }).ToArray();
    }

    public async Task<GitDiffResult> GetDiffAsync(
        string workspaceRootPath,
        GitDiffRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolved = GitWorktreeResolver.Resolve(workspaceRootPath);
        if (resolved is null)
        {
            return EmptyError(workspaceRootPath, "Directory is not inside a git repository.", request);
        }

        var repoRoot = resolved.MainRepoRoot;
        var workingDir = repoRoot;

        if (!string.IsNullOrWhiteSpace(request.WorktreePath))
        {
            var candidate = Path.GetFullPath(request.WorktreePath.Trim());
            var candidateInfo = GitWorktreeResolver.Resolve(candidate);
            if (candidateInfo is null
                || !string.Equals(NormalizePath(candidateInfo.MainRepoRoot), NormalizePath(repoRoot), StringComparison.OrdinalIgnoreCase))
            {
                return EmptyError(repoRoot, "Worktree path does not belong to this workspace repository.", request);
            }

            if (!Directory.Exists(candidate))
            {
                return EmptyError(repoRoot, "Worktree directory does not exist on disk.", request);
            }

            workingDir = candidate;
        }

        var baseRef = TrimOrNull(request.BaseRef);
        var headRef = TrimOrNull(request.HeadRef);
        var commit = TrimOrNull(request.Commit);
        var pathFilter = TrimOrNull(request.PathFilter);

        if (!IsSafeRef(baseRef) || !IsSafeRef(headRef) || !IsSafeRef(commit))
        {
            return EmptyError(repoRoot, "Invalid git ref. Refs may not start with '-' or contain whitespace or control characters.", request);
        }

        string mode;
        var nameStatusArgs = new List<string>();
        var numstatArgs = new List<string>();
        var patchArgs = new List<string>();
        var includeUntracked = false;

        if (commit is not null)
        {
            mode = "commit";
            baseRef = $"{commit}^";
            headRef = commit;
            nameStatusArgs.AddRange(["diff-tree", "--no-commit-id", "--name-status", "-r", "--root", "-M", commit]);
            numstatArgs.AddRange(["diff-tree", "--no-commit-id", "--numstat", "-r", "--root", "-M", commit]);
            patchArgs.AddRange(["show", "--format=", "--patch", "--no-color", "-M", commit]);
        }
        else if (baseRef is not null || headRef is not null)
        {
            mode = "range";
            if (baseRef is not null && headRef is not null)
            {
                var rangeSpec = request.MergeBase ? $"{baseRef}...{headRef}" : $"{baseRef}..{headRef}";
                nameStatusArgs.AddRange(["diff", "--name-status", "-M", rangeSpec]);
                numstatArgs.AddRange(["diff", "--numstat", "-M", rangeSpec]);
                patchArgs.AddRange(["diff", "--no-color", "-M", rangeSpec]);
            }
            else if (baseRef is not null)
            {
                // Compare baseRef against the target working tree (or HEAD if staged-only).
                headRef = request.StagedOnly ? "INDEX" : "WORKING_TREE";
                nameStatusArgs.AddRange(request.StagedOnly
                    ? ["diff", "--cached", "--name-status", "-M", baseRef]
                    : ["diff", "--name-status", "-M", baseRef]);
                numstatArgs.AddRange(request.StagedOnly
                    ? ["diff", "--cached", "--numstat", "-M", baseRef]
                    : ["diff", "--numstat", "-M", baseRef]);
                patchArgs.AddRange(request.StagedOnly
                    ? ["diff", "--cached", "--no-color", "-M", baseRef]
                    : ["diff", "--no-color", "-M", baseRef]);
                includeUntracked = !request.StagedOnly;
            }
            else
            {
                // Only headRef given: compare main/HEAD or its parent? Compare HEAD..headRef.
                baseRef = "HEAD";
                var rangeSpec = request.MergeBase ? $"{baseRef}...{headRef}" : $"{baseRef}..{headRef}";
                nameStatusArgs.AddRange(["diff", "--name-status", "-M", rangeSpec]);
                numstatArgs.AddRange(["diff", "--numstat", "-M", rangeSpec]);
                patchArgs.AddRange(["diff", "--no-color", "-M", rangeSpec]);
            }
        }
        else if (request.StagedOnly)
        {
            mode = "staged";
            baseRef = "HEAD";
            headRef = "INDEX";
            nameStatusArgs.AddRange(["diff", "--cached", "--name-status", "-M"]);
            numstatArgs.AddRange(["diff", "--cached", "--numstat", "-M"]);
            patchArgs.AddRange(["diff", "--cached", "--no-color", "-M"]);
        }
        else
        {
            mode = "working_tree";
            baseRef = "HEAD";
            headRef = "WORKING_TREE";
            nameStatusArgs.AddRange(["diff", "HEAD", "--name-status", "-M"]);
            numstatArgs.AddRange(["diff", "HEAD", "--numstat", "-M"]);
            patchArgs.AddRange(["diff", "HEAD", "--no-color", "-M"]);
            includeUntracked = true;
        }

        var nameStatusRes = await RunGitAsync(workingDir, nameStatusArgs, cancellationToken);
        if (!nameStatusRes.Ok)
        {
            // Handle unborn HEAD (brand-new repo with no commits yet) in working_tree mode.
            if (mode == "working_tree" && nameStatusRes.StdErr.Contains("ambiguous argument 'HEAD'", StringComparison.OrdinalIgnoreCase))
            {
                nameStatusRes = await RunGitAsync(workingDir, ["diff", "--name-status", "-M"], cancellationToken);
                numstatArgs = ["diff", "--numstat", "-M"];
                patchArgs = ["diff", "--no-color", "-M"];
            }
            else
            {
                var err = string.IsNullOrWhiteSpace(nameStatusRes.StdErr) ? "git diff failed." : nameStatusRes.StdErr.Trim();
                return EmptyError(repoRoot, err, request);
            }
        }

        var numstatRes = await RunGitAsync(workingDir, numstatArgs, cancellationToken);
        var statuses = ParseNameStatus(nameStatusRes.StdOut);
        var stats = numstatRes.Ok ? ParseNumstat(numstatRes.StdOut) : new Dictionary<string, (int Add, int Del, bool Binary)>(StringComparer.Ordinal);

        var fileEntries = new List<MutableDiffFile>();
        foreach (var (path, oldPath, status) in statuses)
        {
            stats.TryGetValue(path, out var stat);
            fileEntries.Add(new MutableDiffFile(path, oldPath, status, stat.Add, stat.Del, stat.Binary));
        }

        if (includeUntracked)
        {
            var untrackedRes = await RunGitAsync(workingDir, ["ls-files", "--others", "--exclude-standard"], cancellationToken);
            if (untrackedRes.Ok)
            {
                var known = fileEntries.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                foreach (var rawLine in untrackedRes.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!known.Add(rawLine))
                    {
                        continue;
                    }

                    fileEntries.Add(new MutableDiffFile(rawLine, null, "untracked", 0, 0, false));
                }
            }
        }

        // Apply path filter (supports comma-separated globs/prefixes/substrings).
        if (pathFilter is not null)
        {
            var predicates = ParsePathFilter(pathFilter);
            fileEntries = fileEntries
                .Where(f => MatchesAnyFilter(f.Path, predicates) || (f.OldPath is not null && MatchesAnyFilter(f.OldPath, predicates)))
                .ToList();
        }

        var maxBytes = Math.Clamp(request.MaxPatchBytes, 4_096, 2_000_000);
        var truncated = false;

        if (request.IncludePatch && fileEntries.Count > 0)
        {
            var trackedPaths = fileEntries.Where(f => f.Status != "untracked").Select(f => f.Path).ToArray();
            if (trackedPaths.Length > 0)
            {
                var fullPatchArgs = new List<string>(patchArgs);
                if (pathFilter is not null)
                {
                    fullPatchArgs.Add("--");
                    fullPatchArgs.AddRange(trackedPaths);
                }

                var patchRes = await RunGitAsync(workingDir, fullPatchArgs, cancellationToken);
                if (patchRes.Ok)
                {
                    var patchesByPath = SplitUnifiedDiffByFile(patchRes.StdOut);
                    var usedBytes = 0;

                    foreach (var file in fileEntries)
                    {
                        if (file.Status == "untracked")
                        {
                            continue;
                        }

                        if (!patchesByPath.TryGetValue(file.Path, out var patchText))
                        {
                            continue;
                        }

                        var byteLen = Encoding.UTF8.GetByteCount(patchText);
                        if (usedBytes + byteLen > maxBytes)
                        {
                            truncated = true;
                            file.Patch = $"[Patch omitted: exceeded {maxBytes:N0} byte budget]";
                        }
                        else
                        {
                            file.Patch = patchText;
                            usedBytes += byteLen;
                        }
                    }
                }
            }

            truncated |= await ReadUntrackedAsync(workingDir, fileEntries, maxBytes, cancellationToken);
        }

        var files = fileEntries
            .Select(f => new GitDiffFile(f.Path, f.OldPath, f.Status, f.Additions, f.Deletions, f.IsBinary, f.Patch))
            .ToArray();

        return new GitDiffResult(
            Ok: true,
            Error: null,
            RepoRoot: repoRoot,
            Mode: mode,
            BaseRef: baseRef,
            HeadRef: headRef,
            WorktreePath: string.Equals(NormalizePath(workingDir), NormalizePath(repoRoot), StringComparison.OrdinalIgnoreCase)
                ? null
                : workingDir,
            PathFilter: pathFilter,
            TotalFiles: files.Length,
            TotalAdditions: files.Sum(f => f.Additions),
            TotalDeletions: files.Sum(f => f.Deletions),
            Truncated: truncated,
            Files: files) { PatchArgs = patchArgs };
    }

    private async Task<IReadOnlyList<GitRefSummary>> ListRefsAsync(
        string repoRoot,
        string refPrefix,
        string kind,
        int limit,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repoRoot,
            ["for-each-ref", $"--count={limit}", "--sort=-committerdate", "--format=%(refname:short)%09%(objectname:short)%09%(committerdate:iso-strict)%09%(contents:subject)", refPrefix],
            cancellationToken);

        if (!result.Ok)
        {
            return [];
        }

        var refs = new List<GitRefSummary>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t', 4);
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]))
            {
                continue;
            }

            DateTimeOffset? committedAt = parts.Length >= 3 && DateTimeOffset.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
            var subject = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : null;
            refs.Add(new GitRefSummary(parts[0], kind, parts[1], subject, committedAt));
        }

        return refs;
    }

    public async Task<IReadOnlyList<GitRefSummary>> GetRecentActivityAsync(
        string workspaceRootPath, int limit, CancellationToken cancellationToken = default)
    {
        var repo = GitWorktreeResolver.Resolve(workspaceRootPath);
        return repo is null ? [] : await ListRecentCommitsAsync(
            repo.MainRepoRoot, Math.Clamp(limit, 1, 100), cancellationToken, excludeMerges: true);
    }

    private async Task<IReadOnlyList<GitRefSummary>> ListRecentCommitsAsync(
        string repoRoot,
        int limit,
        CancellationToken cancellationToken,
        bool excludeMerges = false)
    {
        var result = await RunGitAsync(
            repoRoot,
            excludeMerges
                ? ["log", $"-n{limit}", "--no-merges", "--date-order", "--format=%H%x09%cI%x09%s", "--"]
                : ["log", $"-n{limit}", "--format=%h%x09%cI%x09%s"],
            cancellationToken);

        if (!result.Ok)
        {
            return [];
        }

        var commits = new List<GitRefSummary>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t', 3);
            if (parts.Length < 1 || string.IsNullOrWhiteSpace(parts[0]))
            {
                continue;
            }

            DateTimeOffset? committedAt = parts.Length >= 2 && DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
            var subject = parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2] : null;
            commits.Add(new GitRefSummary(parts[0], "commit", parts[0], subject, committedAt));
        }

        return commits;
    }

    private static async Task<bool> ReadUntrackedAsync(string workingDir, List<MutableDiffFile> fileEntries,
        int maxBytes, CancellationToken cancellationToken)
    {
        var truncated = false;
        // Synthesize readable previews for small untracked text files.
        var remainingBudget = Math.Max(0, maxBytes - fileEntries.Sum(f => Encoding.UTF8.GetByteCount(f.Patch)));
        foreach (var file in fileEntries.Where(f => f.Status == "untracked"))
        {
            var fullPath = Path.Combine(workingDir, file.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length > 64 * 1024)
                {
                    file.IsBinary = true;
                    file.Patch = $"[Untracked file: {info.Length:N0} bytes]";
                    continue;
                }

                var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken);
                if (bytes.AsSpan().IndexOf((byte)0) >= 0)
                {
                    file.IsBinary = true;
                    file.Patch = $"[Untracked binary file: {bytes.Length:N0} bytes]";
                    continue;
                }

                var text = Encoding.UTF8.GetString(bytes);
                var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                file.Additions = lines.Length;
                var sb = new StringBuilder();
                sb.AppendLine($"--- /dev/null");
                sb.AppendLine($"+++ b/{file.Path}");
                sb.AppendLine($"@@ -0,0 +1,{lines.Length} @@");
                foreach (var line in lines)
                {
                    sb.Append('+').AppendLine(line);
                }

                var synthesized = sb.ToString();
                var byteLen = Encoding.UTF8.GetByteCount(synthesized);
                if (byteLen > remainingBudget)
                {
                    truncated = true;
                    file.Patch = $"[Untracked preview omitted: exceeded {maxBytes:N0} byte budget]";
                }
                else
                {
                    file.Patch = synthesized;
                    remainingBudget -= byteLen;
                }
            }
            catch (IOException)
            {
                file.Patch = "[Unable to read untracked file]";
            }
        }
        return truncated;
    }

    // Only accept an index from a server-side listing, never a client-supplied path.
    public async Task<GitDiffFile> GetFilePatchAsync(GitDiffResult listing, int index,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = listing.Files[index];
        if (listing.PatchArgs.Count == 0) throw new ArgumentException("Missing Git comparison.");
        var directory = listing.WorktreePath ?? listing.RepoRoot;
        const int limit = 2_000_000;
        if (file.IsBinary) return file;
        if (file.Status == "untracked")
        {
            var preview = new MutableDiffFile(file.Path, null, file.Status, 0, 0, false);
            await ReadUntrackedAsync(directory, [preview], limit, cancellationToken);
            return file with { Patch = preview.Patch, Additions = preview.Additions, IsBinary = preview.IsBinary };
        }

        List<string> args = ["--literal-pathspecs", .. listing.PatchArgs, "--", file.Path];
        if (file.OldPath is not null) args.Add(file.OldPath);
        var result = await RunGitAsync(directory, args, cancellationToken, limit);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Ok) throw new IOException(result.StdErr.Trim());
        // A patch made mostly of blank lines can still allocate millions of row objects.
        if (result.StdOut.AsSpan().Count('\n') > 100_000)
            throw new IOException("Patch exceeds the 100,000 line preview limit. Open this file locally.");
        return file with { Patch = result.StdOut };
    }

    internal static async Task<string?> GetOriginAsync(string root, CancellationToken token)
    {
        var result = await RunGitAsync(root, ["remote", "get-url", "origin"], token);
        token.ThrowIfCancellationRequested();
        return result.Ok ? result.StdOut.Trim() : null;
    }

    private static async Task<(bool Ok, string StdOut, string StdErr)> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken,
        int? outputLimit = null)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        // Disable optional locks so read-only queries never contend with concurrent git operations.
        process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add("core.quotePath=false");
        foreach (var arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (false, "", $"Failed to start git: {ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultCommandTimeout);

        var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            string stdOut;
            if (outputLimit is int limit)
            {
                // Bound memory before decoding or splitting a large generated patch.
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int count;
                while ((count = await process.StandardOutput.BaseStream.ReadAsync(chunk, timeoutCts.Token)) > 0)
                {
                    if (buffer.Length + count > limit)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                        return (false, "", "Patch exceeds the 2 MB preview limit. Open this file locally.");
                    }
                    buffer.Write(chunk, 0, count);
                }
                stdOut = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }
            else stdOut = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdErr = await stdErrTask;
            return (process.ExitCode == 0, stdOut, stdErr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            return (false, "", "git command timed out or was cancelled.");
        }
    }

    internal static IReadOnlyList<ParsedWorktreeEntry> ParseWorktreePorcelain(string output)
    {
        var entries = new List<ParsedWorktreeEntry>();
        string? path = null;
        string? head = null;
        string? branch = null;
        var detached = false;
        var bare = false;
        var prunable = false;

        void Flush()
        {
            if (path is null) return;
            entries.Add(new ParsedWorktreeEntry(path, branch, head, detached, bare, prunable));
            path = null;
            head = null;
            branch = null;
            detached = false;
            bare = false;
            prunable = false;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                path = line["worktree ".Length..].Trim();
            }
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
            {
                head = line["HEAD ".Length..].Trim();
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                var rawRef = line["branch ".Length..].Trim();
                branch = rawRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? rawRef["refs/heads/".Length..]
                    : rawRef;
            }
            else if (line == "detached")
            {
                detached = true;
            }
            else if (line == "bare")
            {
                bare = true;
            }
            else if (line.StartsWith("prunable", StringComparison.Ordinal))
            {
                prunable = true;
            }
        }

        Flush();
        return entries;
    }

    internal static (int Staged, int Unstaged, int Untracked, int Ahead, int Behind, string? Upstream) ParseStatusV2(string output)
    {
        var staged = 0;
        var unstaged = 0;
        var untracked = 0;
        var ahead = 0;
        var behind = 0;
        string? upstream = null;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                upstream = line["# branch.upstream ".Length..].Trim();
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = line["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (part.StartsWith('+') && int.TryParse(part[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a))
                    {
                        ahead = a;
                    }
                    else if (part.StartsWith('-') && int.TryParse(part[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b))
                    {
                        behind = b;
                    }
                }
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal))
            {
                untracked++;
            }
            else if ((line.StartsWith("1 ", StringComparison.Ordinal) || line.StartsWith("2 ", StringComparison.Ordinal)) && line.Length >= 4)
            {
                if (line[2] != '.') staged++;
                if (line[3] != '.') unstaged++;
            }
            else if (line.StartsWith("u ", StringComparison.Ordinal))
            {
                staged++;
                unstaged++;
            }
        }

        return (staged, unstaged, untracked, ahead, behind, upstream);
    }

    internal static IReadOnlyList<(string Path, string? OldPath, string Status)> ParseNameStatus(string output)
    {
        var list = new List<(string Path, string? OldPath, string Status)>();
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;

            var code = parts[0];
            if ((code.StartsWith('R') || code.StartsWith('C')) && parts.Length >= 3)
            {
                var status = code[0] == 'R' ? "renamed" : "copied";
                list.Add((parts[2], parts[1], status));
            }
            else
            {
                var status = code[0] switch
                {
                    'A' => "added",
                    'D' => "deleted",
                    'M' => "modified",
                    'T' => "type_changed",
                    'U' => "unmerged",
                    _ => "modified"
                };
                list.Add((parts[1], null, status));
            }
        }

        return list;
    }

    internal static Dictionary<string, (int Add, int Del, bool Binary)> ParseNumstat(string output)
    {
        var map = new Dictionary<string, (int Add, int Del, bool Binary)>(StringComparer.Ordinal);
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;

            var isBinary = parts[0] == "-" && parts[1] == "-";
            var add = isBinary ? 0 : int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0;
            var del = isBinary ? 0 : int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 0;
            var path = parts.Length >= 4 ? parts[3] : NormalizeRenameNumstatPath(parts[2]);
            map[path] = (add, del, isBinary);
        }

        return map;
    }

    internal static Dictionary<string, string> SplitUnifiedDiffByFile(string unifiedDiff)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(unifiedDiff))
        {
            return map;
        }

        var lines = unifiedDiff.Split('\n');
        string? currentPath = null;
        var current = new StringBuilder();

        void Flush()
        {
            if (currentPath is not null)
            {
                map[currentPath] = current.ToString().TrimEnd('\r', '\n');
            }
            current.Clear();
            currentPath = null;
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                currentPath = ExtractDiffHeaderPath(line);
                current.AppendLine(line);
                continue;
            }

            if (currentPath is not null)
            {
                if (line.StartsWith("+++ b/", StringComparison.Ordinal))
                {
                    currentPath = line["+++ b/".Length..];
                }
                else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                {
                    currentPath = line["rename to ".Length..];
                }

                current.AppendLine(line);
            }
        }

        Flush();
        return map;
    }

    public static bool MatchesFilter(string filePath, string? pathFilter)
    {
        var trimmed = TrimOrNull(pathFilter);
        if (trimmed is null) return true;
        return MatchesAnyFilter(filePath, ParsePathFilter(trimmed));
    }

    private static Regex[] ParsePathFilter(string filter)
    {
        var tokens = filter.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var regexes = new List<Regex>(tokens.Length);

        foreach (var token in tokens)
        {
            var normalized = token.Replace('\\', '/');
            if (normalized.Contains('*') || normalized.Contains('?'))
            {
                var pattern = "^" + Regex.Escape(normalized)
                    .Replace("\\*\\*/", "(.+/)?")
                    .Replace("\\*\\*", ".*")
                    .Replace("\\*", "[^/]*")
                    .Replace("\\?", "[^/]") + "$";
                regexes.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
            else
            {
                // Substring / prefix match for plain tokens like "Mcp/" or ".cs".
                regexes.Add(new Regex(Regex.Escape(normalized), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            }
        }

        return regexes.ToArray();
    }

    private static bool MatchesAnyFilter(string filePath, Regex[] filters)
    {
        if (filters.Length == 0) return true;
        var normalized = filePath.Replace('\\', '/');
        foreach (var regex in filters)
        {
            if (regex.IsMatch(normalized))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractDiffHeaderPath(string headerLine)
    {
        // "diff --git a/foo/bar b/foo/bar"
        var marker = " b/";
        var idx = headerLine.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? headerLine[(idx + marker.Length)..] : headerLine;
    }

    private static string NormalizeRenameNumstatPath(string raw)
    {
        // Handles "dir/{old.cs => new.cs}" and "old.cs => new.cs".
        var braceStart = raw.IndexOf('{');
        var arrow = raw.IndexOf(" => ", StringComparison.Ordinal);
        if (arrow < 0) return raw;

        if (braceStart >= 0)
        {
            var braceEnd = raw.IndexOf('}', arrow);
            if (braceEnd > arrow)
            {
                var prefix = raw[..braceStart];
                var suffix = raw[(braceEnd + 1)..];
                var newPart = raw[(arrow + 4)..braceEnd];
                return (prefix + newPart + suffix).Replace("//", "/", StringComparison.Ordinal);
            }
        }

        return raw[(arrow + 4)..];
    }

    internal static bool IsSafeRef(string? value)
    {
        if (value is null) return true;
        if (value.Length == 0 || value.Length > 256 || value[0] == '-')
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static GitDiffResult EmptyError(string repoRoot, string error, GitDiffRequest request) =>
        new(false, error, repoRoot, "error", request.BaseRef, request.HeadRef, request.WorktreePath, request.PathFilter, 0, 0, 0, false, []);

    internal sealed record ParsedWorktreeEntry(
        string Path,
        string? Branch,
        string? HeadSha,
        bool IsDetached,
        bool IsBare,
        bool IsPrunable);

    private sealed class MutableDiffFile(string path, string? oldPath, string status, int additions, int deletions, bool isBinary)
    {
        public string Path { get; } = path;
        public string? OldPath { get; } = oldPath;
        public string Status { get; } = status;
        public int Additions { get; set; } = additions;
        public int Deletions { get; set; } = deletions;
        public bool IsBinary { get; set; } = isBinary;
        public string Patch { get; set; } = "";
    }
}
