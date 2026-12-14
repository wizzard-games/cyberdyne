using Cyberdyne.Storage;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorktreeRemoteTests
{
    private static GitWorktreeStatus Checkout => new("path", "feature", "abc", false, false, false, false,
        false, 0, 0, 0, 0, 0, null);
    private static RemoteSnapshot Snapshot => new("owner/repo", new() { ["feature"] = "abc" },
        [new(42, "MERGED", false, "feature", "abc", false)], false, false);

    [Theory]
    [InlineData("git@github.com:owner/repo.git", "owner/repo")]
    [InlineData("ssh://git@github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://user@github.com/owner/repo.git", "owner/repo")]
    [InlineData("https://github.com.example.org/owner/repo", null)]
    [InlineData("file:///local/repo", null)]
    public void Origin_IsRestrictedToGitHub(string remote, string? expected) =>
        Assert.Equal(expected, GitHubWorktreeReader.RepositoryName(remote));

    [Fact]
    public void MissingTrackingDataDoesNotMeanLocalOnly()
    {
        var branch = Checkout with { Branch = "other" };
        Assert.Equal("Unknown", RemoteSnapshot.Describe(branch, null).Label);
        Assert.Equal("Unknown", RemoteSnapshot.Describe(branch, Snapshot with { MoreBranches = true }).Label);
        Assert.Equal("Local only", RemoteSnapshot.Describe(branch, Snapshot).Label);
        var tracked = branch with { Upstream = "origin/other", TrackingKnown = true, Ahead = 3 };
        Assert.Equal("3 unpushed", RemoteSnapshot.Describe(tracked, null).Label);
        Assert.Equal("Remote gone", RemoteSnapshot.Describe(tracked, Snapshot).Label);
        Assert.True(RemoteSnapshot.Describe(tracked, Snapshot).Unpushed);
        Assert.Equal("Pushed", RemoteSnapshot.Describe(Checkout, Snapshot).Label);
    }

    [Fact]
    public void DetachedCommitMatchesByShaAndUnrelatedReusedBranchesDoNotInheritMergedPrs()
    {
        var detached = Checkout with { Branch = null, IsDetached = true };
        var match = RemoteSnapshot.Describe(detached, Snapshot);
        Assert.Equal("Published", match.Label);
        Assert.Equal("Merged", match.Pull?.Label);
        Assert.Equal("https://github.com/owner/repo/pull/42", match.PullUrl);
        Assert.Null(RemoteSnapshot.Describe(Checkout with { HeadSha = "def" }, Snapshot).Pull);
        Assert.Null(RemoteSnapshot.Describe(Checkout with { Branch = "other" }, Snapshot).Pull);
    }

    [Fact]
    public void OpenPrMatchesUnpushedWorkButNotSameBranchInAnotherFork()
    {
        var local = Checkout with { HeadSha = "def", Upstream = "origin/feature", TrackingKnown = true, Ahead = 1 };
        var open = new RemotePullRequest(13, "OPEN", true, "feature", "abc", false);
        var snapshot = Snapshot with { Pulls = [open with { IsCrossRepository = true, Number = 14 }, open] };
        var match = RemoteSnapshot.Describe(local, snapshot);
        Assert.Equal("Draft", match.Pull?.Label);
        Assert.Equal(13, match.Pull?.Number);
        Assert.True(match.Unpushed);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Reader : GitHubWorktreeReader
    {
        public int Calls;
        public TaskCompletionSource<RemoteSnapshot?> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<RemoteSnapshot?> ReadAsync(string root, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Reply.Task.WaitAsync(token);
        }
    }

    [Fact]
    public async Task CacheSharesPendingWorkExpiresAndRetainsLastGoodSnapshotOnFailure()
    {
        var reader = new Reader();
        var clock = new Clock();
        var cache = new WorktreeRemoteCache(reader, clock);
        var pending = cache.RefreshAsync("one", false);
        Assert.Same(pending, cache.RefreshAsync("one", true));
        Assert.Null(cache.Peek("one"));
        reader.Reply.SetResult(Snapshot);
        var initial = await pending;
        Assert.NotNull(initial.Snapshot);
        Assert.Null(cache.Peek("two"));
        clock.Now = clock.Now.AddMinutes(4);
        Assert.Same(initial, await cache.RefreshAsync("one", false));
        Assert.Equal(1, reader.Calls);
        clock.Now = clock.Now.AddMinutes(1);
        reader.Reply = new();
        var refresh = cache.RefreshAsync("one", false);
        Assert.Same(initial, cache.Peek("one"));
        reader.Reply.SetException(new IOException("offline"));
        var cached = await refresh;
        Assert.Equal(2, reader.Calls);
        Assert.Same(initial.Snapshot, cached.Snapshot);
        Assert.NotNull(cached.Error);
        Assert.Same(cached, await cache.RefreshAsync("one", false));
        reader.Reply = new();
        reader.Reply.SetResult(Snapshot);
        Assert.Null((await cache.RefreshAsync("one", true)).Error);
        Assert.Equal(3, reader.Calls);
    }
}
