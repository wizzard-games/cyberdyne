using System.Diagnostics;
using System.Text;

namespace Cyberdyne.Storage;

public sealed record GitLocalMergeRequest(
    string SourceBranch,
    string? WorktreePath = null,
    bool FastForwardOnly = false,
    bool RemoveWorktree = false);

public sealed record GitLocalMergeResult(
    bool Ok,
    string? MergeCommit = null,
    string? TargetBranch = null,
    bool WorktreeRemoved = false,
    string? Warning = null,
    string? Error = null,
    string? HarnessPrompt = null);

/// <summary>
/// Minimal, guarded local merge helper for human-triggered UI actions on approved Tasks.
/// Never exposed as an MCP tool. Refuses dirty target trees or conflicting merges without
/// mutating the working tree, returning a ready-to-paste prompt for the Harness instead.
/// </summary>
public sealed class GitLocalMerger
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    public async Task<GitLocalMergeResult> MergeAsync(
        string workspaceRootPath,
        GitLocalMergeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sourceBranch = request.SourceBranch?.Trim();
        if (string.IsNullOrWhiteSpace(sourceBranch) || !GitRepoInspector.IsSafeRef(sourceBranch))
        {
            return new GitLocalMergeResult(false, Error: "A valid local source branch name is required.");
        }

        var resolved = GitWorktreeResolver.Resolve(workspaceRootPath);
        if (resolved is null)
        {
            return new GitLocalMergeResult(false, Error: "Workspace root is not inside a git repository.");
        }

        var repoRoot = resolved.MainRepoRoot;
        var mainInfo = GitWorktreeResolver.Resolve(repoRoot);
        var targetBranch = mainInfo?.Branch;
        if (string.IsNullOrWhiteSpace(targetBranch))
        {
            return new GitLocalMergeResult(
                false,
                Error: "Main repository checkout is in a detached HEAD state. Check out a target branch first.",
                HarnessPrompt: $"Check out the target branch in {repoRoot} and merge `{sourceBranch}`.");
        }

        if (string.Equals(targetBranch, sourceBranch, StringComparison.OrdinalIgnoreCase))
        {
            return new GitLocalMergeResult(
                false,
                TargetBranch: targetBranch,
                Error: $"Source branch '{sourceBranch}' is already the checked-out target branch.");
        }

        // Verify source branch exists locally.
        var verifyRef = await RunGitAsync(repoRoot, ["show-ref", "--verify", "--quiet", $"refs/heads/{sourceBranch}"], cancellationToken);
        if (!verifyRef.Ok)
        {
            return new GitLocalMergeResult(
                false,
                TargetBranch: targetBranch,
                Error: $"Local branch '{sourceBranch}' was not found.");
        }

        // Guardrail 1: refuse if the main checkout has uncommitted/untracked changes.
        var status = await RunGitAsync(repoRoot, ["status", "--porcelain"], cancellationToken);
        if (!status.Ok)
        {
            return new GitLocalMergeResult(false, TargetBranch: targetBranch, Error: $"Failed to check working tree status: {status.StdErr.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(status.StdOut))
        {
            return new GitLocalMergeResult(
                false,
                TargetBranch: targetBranch,
                Error: $"Target checkout '{targetBranch}' has uncommitted changes. Commit, stash, or clean it before merging.",
                HarnessPrompt: $"The main checkout ({repoRoot} on `{targetBranch}`) is dirty. Please inspect `git status`, stash or commit pending changes, then merge `{sourceBranch}` into `{targetBranch}`.");
        }

        // Guardrail 2: dry-run conflict check using `git merge-tree --write-tree` (leaves working tree untouched).
        var mergeTree = await RunGitAsync(repoRoot, ["merge-tree", "--write-tree", targetBranch, sourceBranch], cancellationToken);
        if (!mergeTree.Ok)
        {
            return new GitLocalMergeResult(
                false,
                TargetBranch: targetBranch,
                Error: $"Merging '{sourceBranch}' into '{targetBranch}' would produce conflicts. Working tree was not modified.",
                HarnessPrompt: $"Merging `{sourceBranch}` into `{targetBranch}` has merge conflicts. Please rebase `{sourceBranch}` onto `{targetBranch}`, resolve conflicts, run tests, and merge cleanly.");
        }

        // Execute the local merge.
        var mergeArgs = request.FastForwardOnly
            ? new[] { "merge", "--ff-only", sourceBranch }
            : new[] { "merge", "--no-edit", sourceBranch };
        var merge = await RunGitAsync(repoRoot, mergeArgs, cancellationToken);
        if (!merge.Ok)
        {
            var err = string.IsNullOrWhiteSpace(merge.StdErr) ? merge.StdOut.Trim() : merge.StdErr.Trim();
            var prompt = request.FastForwardOnly
                ? $"Fast-forward merge of `{sourceBranch}` into `{targetBranch}` was rejected. Please rebase `{sourceBranch}` onto `{targetBranch}` and merge."
                : $"Local merge of `{sourceBranch}` into `{targetBranch}` failed ({err}). Please resolve and merge in the shell.";
            return new GitLocalMergeResult(false, TargetBranch: targetBranch, Error: err, HarnessPrompt: prompt);
        }

        var head = await RunGitAsync(repoRoot, ["rev-parse", "HEAD"], cancellationToken);
        var mergeCommit = head.Ok ? head.StdOut.Trim() : null;

        // Optional non-forced linked worktree removal.
        var worktreeRemoved = false;
        string? warning = null;
        if (request.RemoveWorktree && !string.IsNullOrWhiteSpace(request.WorktreePath))
        {
            var candidate = Path.GetFullPath(request.WorktreePath.Trim());
            var normalizedMain = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!string.Equals(normalizedMain, normalizedCandidate, StringComparison.OrdinalIgnoreCase)
                && GitWorktreeResolver.IsRegisteredWorktree(candidate, repoRoot))
            {
                var remove = await RunGitAsync(repoRoot, ["worktree", "remove", candidate], cancellationToken);
                if (remove.Ok)
                {
                    worktreeRemoved = true;
                }
                else
                {
                    warning = $"Merged cleanly, but linked worktree was not removed: {(string.IsNullOrWhiteSpace(remove.StdErr) ? "worktree may contain uncommitted files." : remove.StdErr.Trim())}";
                }
            }
        }

        return new GitLocalMergeResult(
            Ok: true,
            MergeCommit: mergeCommit,
            TargetBranch: targetBranch,
            WorktreeRemoved: worktreeRemoved,
            Warning: warning);
    }

    private static async Task<(bool Ok, string StdOut, string StdErr)> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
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
        timeoutCts.CancelAfter(CommandTimeout);

        var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return (process.ExitCode == 0, await stdOutTask, await stdErrTask);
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
}
