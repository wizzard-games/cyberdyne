using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;

namespace Cyberdyne.Components.Workspace;

public partial class WorkspaceWorktreesTab : IDisposable
{
    [Parameter, EditorRequired] public WorkspaceRecord Workspace { get; set; } = default!;
    [Inject] private GitRepoInspector Git { get; set; } = default!;
    [Inject] private TaskLeaseStore Tasks { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [Inject] private WorktreeRemoteCache Remotes { get; set; } = default!;

    private sealed class Row(WorktreeComparison? comparison, AgentTask? task)
    {
        public WorktreeComparison? Comparison => comparison;
        public AgentTask? Task => task;
        public Publication Remote { get; set; } = RemoteSnapshot.Describe(comparison?.Checkout, null);
        public GitWorktreeStatus? Git => Comparison?.Checkout;
        public string Branch => Git is null ? Task?.Worktree?.Branch ?? "Unknown branch" : Git.Branch ?? "Detached HEAD";
        public string? Path => Git?.Path ?? Task?.Worktree?.Path;
        public bool Drift => Git?.HeadSha is { Length: > 0 } head && Task?.Worktree?.HeadSha is { Length: > 0 } recorded
            && !head.StartsWith(recorded, StringComparison.OrdinalIgnoreCase)
            && !recorded.StartsWith(head, StringComparison.OrdinalIgnoreCase);
        public bool Attention => Drift || Git is null || !Git.StatusAvailable || Git.IsDirty ||
            Task?.HasExpiredLease == true || Task?.NeedsInput == true ||
            Task?.State is TaskLeaseStates.AwaitingReview or TaskLeaseStates.ChangesRequested;
        public string Status => Git switch
        {
            null => "Not registered",
            { IsPrunable: true } => "Prunable",
            { IsBare: true } => "Bare",
            { StatusAvailable: false } => "Unavailable",
            { IsDirty: false } => "Clean",
            _ => string.Join(" · ", new[] { (Git.StagedCount, "staged"), (Git.UnstagedCount, "modified"), (Git.UntrackedCount, "new") }
                .Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}"))
        };
        public bool Matches(string search) => string.IsNullOrWhiteSpace(search) ||
            $"{Branch} {Path} {Task?.Title} {Task?.TaskId} {Git?.HeadSha} {Task?.Lease?.Holder}".Contains(search.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly (string Key, string Label, string Icon, Func<Row, bool> Match)[] Filters =
    [
        ("", "All Worktrees", "layers", _ => true),
        ("attention", "Needs attention", "Expired", r => r.Attention),
        ("linked", "Linked Tasks", "Review", r => r.Task is not null),
        ("unbound", "No Task", "unlink", r => r.Task is null && r.Git?.IsMain != true),
        ("dirty", "Local changes", "edit", r => r.Git?.IsDirty == true),
        ("unpushed", "Unpushed", "upload", r => r.Remote.Unpushed),
        ("open-pr", "Open PRs", "pull", r => r.Remote.Pull?.State == "OPEN"),
        ("merged", "Merged", "merge", r => r.Remote.Pull?.State == "MERGED"),
        ("active", "Active lease", "clock", r => r.Task?.HasActiveLease == true),
        ("expired", "Expired lease", "Expired", r => r.Task?.HasExpiredLease == true),
        ("unleased", "Unleased", "unlock", r => r.Task?.Lease is null)
    ];

    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _preview;
    private List<Row> _rows = [], _visible = [];
    private Row? _selected;
    private GitDiffResult? _files;
    private string _search = "", _filter = "", _baseline = "primary";
    private bool _loading = true;
    private string? _warning;
    private int _limit = 12;
    private int _maxDistance;

    protected override async Task OnInitializedAsync()
    {
        if (!RendererInfo.IsInteractive) return;
        var query = QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        var filter = query.GetValueOrDefault("wtState").ToString();
        if (Filters.Any(f => f.Key == filter)) _filter = filter;
        await RefreshAsync(query.GetValueOrDefault("wt").ToString());
    }

    private RemoteResult? _remote;
    private bool? _refreshAfterRender;
    private bool _checking;
    private int _generation;

    private string RemoteHint => _remote?.CheckedAt is { } at
        ? $"Origin checked {at.LocalDateTime:g}. Ahead counts use the last fetched upstream. Showing up to 100 branches and 100 recently updated PRs."
        : "Git tracking data is local. GitHub checks require a github.com origin and authenticated gh CLI.";

    private void SetRemote(RemoteResult? result)
    {
        _remote = result;
        foreach (var row in _rows)
            row.Remote = RemoteSnapshot.Describe(row.Git, result?.Snapshot);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_refreshAfterRender is not bool force || Workspace.RootPath is not { } root) return;
        _refreshAfterRender = null;
        var generation = _generation;
        var token = _lifetime.Token;
        var result = await Remotes.RefreshAsync(root, force);
        if (token.IsCancellationRequested || generation != _generation) return;
        _checking = false;
        SetRemote(result);
        if (_filter is "unpushed" or "open-pr" or "merged") await FilterAsync(_filter);
        StateHasChanged();
    }

    private async Task RefreshAsync(string? target = null, bool force = false)
    {
        _generation++;
        _loading = true;
        _warning = null;
        _preview?.Cancel();
        var token = _lifetime.Token;
        var tasks = await Tasks.ListTasksAsync(Workspace.Key, take: 200, cancellationToken: token);
        var comparisons = string.IsNullOrWhiteSpace(Workspace.RootPath)
            ? Array.Empty<WorktreeComparison>()
            : await Git.CompareWorktreesAsync(Workspace.RootPath, token);
        if (token.IsCancellationRequested) return;
        if (comparisons.Count == 0) _warning = "No Git checkouts available. Showing recorded Task bindings.";
        _baseline = comparisons.FirstOrDefault()?.Checkout.Branch ?? "primary HEAD";
        _maxDistance = Math.Max(comparisons.Max(c => c.Behind) ?? 0, comparisons.Max(c => c.Ahead) ?? 0);
        var rows = comparisons.Select(c => new Row(c, GitTools.FindBoundTask(tasks, c.Checkout))).ToList();
        // Retain links and lease controls for Tasks whose checkout has gone away.
        var linked = rows.Select(r => r.Task?.TaskId).ToHashSet();
        foreach (var task in tasks)
        {
            if (linked.Contains(task.TaskId) || task.Worktree is not { } binding ||
                (string.IsNullOrWhiteSpace(binding.Path) && string.IsNullOrWhiteSpace(binding.Branch)) ||
                task.State is TaskLeaseStates.Completed or TaskLeaseStates.Cancelled) continue;
            rows.Add(new(null, task));
        }
        _rows = rows.OrderByDescending(r => r.Git?.IsMain == true)
            .ThenByDescending(r => r.Comparison?.Ahead).ThenBy(r => r.Comparison?.Behind)
            .ThenBy(r => r.Branch, StringComparer.OrdinalIgnoreCase).ToList();
        var path = _selected?.Path;
        _selected = null;
        _checking = comparisons.Count > 0;
        if (_checking) SetRemote(Remotes.Peek(Workspace.RootPath!));
        _loading = false;
        await FilterAsync(_filter, target, path);
        if (_checking && !token.IsCancellationRequested) _refreshAfterRender = force;
    }

    private async Task FilterAsync(string key, string? target = null, string? path = null)
    {
        _filter = key;
        var match = Filters.First(f => f.Key == key).Match;
        _visible = _rows.Where(r => match(r) && r.Matches(_search)).ToList();
        var next = _visible.FirstOrDefault(r => (!string.IsNullOrEmpty(target) && r.Task?.TaskId == target)
                || (path is not null && path == r.Path))
            ?? _visible.FirstOrDefault(r => r == _selected)
            ?? _visible.FirstOrDefault(r => r.Task?.State == TaskLeaseStates.AwaitingReview)
            ?? _visible.FirstOrDefault(r => r.Attention)
            ?? _visible.FirstOrDefault();
        if (next != _selected) await SelectAsync(next);
    }

    private async Task SelectAsync(Row? row)
    {
        _preview?.Cancel();
        _selected = row;
        _files = null;
        _limit = 12;
        if (row?.Comparison?.Preview() is not { } request || Workspace.RootPath is null) return;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _preview = pending;
        try
        {
            var result = await Git.GetDiffAsync(Workspace.RootPath, request, pending.Token);
            if (!pending.IsCancellationRequested) _files = result;
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        finally { if (_preview == pending) _preview = null; }
    }

    private string? DiffLink(Row row, string? file = null)
    {
        if (row.Comparison?.Preview() is not { } request) return null;
        var url = WorkspaceUiFormatting.DiffUrl(Workspace.Key, request.BaseRef, request.HeadRef, request.Commit, request.WorktreePath);
        return file is null ? url : QueryHelpers.AddQueryString(url, "file", file);
    }

    private string GraphStyle(WorktreeComparison c)
    {
        // Keep very small offsets visible. A diverged branch has two endpoints.
        var left = c.Behind > 0 ? 38 * Math.Sqrt((double)c.Behind.Value / _maxDistance) : 0;
        var right = c.Ahead > 0 ? 38 * Math.Sqrt((double)c.Ahead.Value / _maxDistance) : 0;
        return FormattableString.Invariant($"--left:{left:F2}%;--right:{right:F2}%");
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
