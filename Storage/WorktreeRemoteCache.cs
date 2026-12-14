using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cyberdyne.Storage;

public sealed record RemotePullRequest(int Number, string State, bool IsDraft, string HeadRefName,
    string HeadRefOid, bool IsCrossRepository)
{
    public string Label => State switch { "MERGED" => "Merged", "CLOSED" => "Closed", _ => IsDraft ? "Draft" : "Open" };
}

public sealed record Publication(string Label, bool Unpushed, RemotePullRequest? Pull, string? PullUrl);

public sealed record RemoteSnapshot(string Repository, Dictionary<string, string> Branches,
    RemotePullRequest[] Pulls, bool MoreBranches, bool MorePulls)
{
    public static Publication Describe(GitWorktreeStatus? checkout, RemoteSnapshot? snapshot)
    {
        if (checkout?.HeadSha is not { } head || head.All(c => c == '0')) return new("—", false, null, null);
        var upstream = checkout.Upstream;
        var tracksOrigin = upstream?.StartsWith("origin/", StringComparison.Ordinal) == true;
        var name = tracksOrigin ? upstream![7..] : checkout.Branch;
        var pull = snapshot?.Pulls.FirstOrDefault(p => !p.IsCrossRepository && p.HeadRefName == name && p.State == "OPEN")
            ?? snapshot?.Pulls.FirstOrDefault(p => p.HeadRefOid == head && (name is null || p.HeadRefName == name));
        Publication Status(string label, bool unpushed = false) =>
            new(label, unpushed, pull, pull is null ? null : $"https://github.com/{snapshot!.Repository}/pull/{pull.Number}");

        if (name is null)
            return Status(snapshot?.Branches.ContainsValue(head) == true ? "Published" : "Detached");
        if (snapshot is not null && (tracksOrigin || upstream is null))
        {
            if (snapshot.Branches.TryGetValue(name, out var tip))
            {
                if (tip == head) return Status("Pushed");
                if (!tracksOrigin || checkout.Ahead + checkout.Behind == 0) return Status("Tip differs");
            }
            else if (!snapshot.MoreBranches)
            {
                return tracksOrigin ? Status("Remote gone", true) : Status("Local only", true);
            }
        }
        // Git's ahead/behind counts describe the last fetched tracking ref.
        if (upstream is null || !checkout.TrackingKnown) return Status("Unknown");
        if (checkout.Ahead > 0) return Status($"{checkout.Ahead} unpushed", true);
        return Status(checkout.Behind > 0 ? $"{checkout.Behind} behind" : "Pushed");
    }
}

public sealed record RemoteResult(RemoteSnapshot? Snapshot, DateTimeOffset? CheckedAt, string? Error);

public sealed class WorktreeRemoteCache(GitHubWorktreeReader reader, TimeProvider clock)
{
    private sealed class Entry
    {
        public RemoteResult? Last;
        public DateTimeOffset RetryAt;
        public Task<RemoteResult>? Pending;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public RemoteResult? Peek(string root) => _entries.TryGetValue(root, out var entry) ? Volatile.Read(ref entry.Last) : null;

    public Task<RemoteResult> RefreshAsync(string root, bool force)
    {
        var entry = _entries.GetOrAdd(root, _ => new Entry());
        lock (entry)
        {
            if (entry.Pending is { IsCompleted: false }) return entry.Pending;
            if (!force && entry.Last is not null && clock.GetUtcNow() < entry.RetryAt)
                return Task.FromResult(entry.Last);
            // Process startup can block on Windows. Keep it off the Blazor circuit.
            return entry.Pending = Task.Run(async () =>
            {
                RemoteResult result;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var snapshot = await reader.ReadAsync(root, timeout.Token);
                    result = snapshot is null
                        ? new(null, null, "No supported GitHub origin")
                        : new(snapshot, clock.GetUtcNow(), null);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
                    or JsonException or KeyNotFoundException or OperationCanceledException or UnauthorizedAccessException)
                {
                    result = new(entry.Last?.Snapshot, entry.Last?.CheckedAt, "GitHub unavailable");
                }
                lock (entry)
                {
                    entry.RetryAt = clock.GetUtcNow().AddMinutes(result.Error is null ? 5 : 1);
                    Volatile.Write(ref entry.Last, result);
                }
                return result;
            });
        }
    }
}

public partial class GitHubWorktreeReader
{
    // Only send the configured public host's owner/repository. Do not send local
    // paths, branch names, commit IDs or credentials embedded in a remote URL.
    [GeneratedRegex(@"^(?:https://(?:[^/@\s]+@)?github\.com/|git@github\.com:|ssh://git@github\.com/)([a-z0-9-]+)/([a-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OriginPattern();

    public static string? RepositoryName(string url)
    {
        var match = OriginPattern().Match(url.Trim());
        return match.Success && match.Groups[2].Value is not ("." or "..")
            ? $"{match.Groups[1].Value}/{match.Groups[2].Value}" : null;
    }

    private const string Query = """
        query($owner:String!, $name:String!) {
          repository(owner:$owner, name:$name) {
            refs(refPrefix:"refs/heads/", first:100) {
              pageInfo { hasNextPage }
              nodes { name target { oid } }
            }
            pullRequests(first:100, orderBy:{field:UPDATED_AT,direction:DESC}) {
              pageInfo { hasNextPage }
              nodes { number state isDraft headRefName headRefOid isCrossRepository }
            }
          }
        }
        """;

    public virtual async Task<RemoteSnapshot?> ReadAsync(string root, CancellationToken token)
    {
        var origin = await GitRepoInspector.GetOriginAsync(root, token);
        if (origin is null || RepositoryName(origin) is not { } repository) return null;
        var parts = repository.Split('/');
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("gh")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { "api", "graphql", "--hostname", "github.com", "-f", $"query={Query}",
                    "-f", $"owner={parts[0]}", "-f", $"name={parts[1]}" }
            }
        };
        process.StartInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        process.StartInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        process.Start();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.WaitForExitAsync(token);
            await error;
            var json = await output;
            if (process.ExitCode != 0) throw new IOException("GitHub lookup failed.");
            using var doc = JsonDocument.Parse(json);
            var repo = doc.RootElement.GetProperty("data").GetProperty("repository");
            var refs = repo.GetProperty("refs");
            var prs = repo.GetProperty("pullRequests");
            var branches = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in refs.GetProperty("nodes").EnumerateArray())
                branches[item.GetProperty("name").GetString()!] = item.GetProperty("target").GetProperty("oid").GetString()!;
            return new(repository, branches, prs.GetProperty("nodes").Deserialize<RemotePullRequest[]>(JsonSerializerOptions.Web) ?? [],
                refs.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean(),
                prs.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
