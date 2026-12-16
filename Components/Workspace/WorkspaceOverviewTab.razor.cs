using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using static Cyberdyne.Components.Workspace.WorkspaceUiFormatting;

namespace Cyberdyne.Components.Workspace;

public partial class WorkspaceOverviewTab : IDisposable
{
    [Parameter, EditorRequired] public WorkspaceRollupItem Data { get; set; } = default!;
    [Inject] private GitRepoInspector Git { get; set; } = default!;
    [Inject] private KnowledgeIndexService Index { get; set; } = default!;
    [Inject] private WorktreeRemoteCache Remotes { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    private WorkspaceRecord Workspace => Data.Workspace;
    private readonly CancellationTokenSource _lifetime = new();
    private KnowledgeIndexSummary? Knowledge;
    private KnowledgeValidationResult? StrictValidation;
    private bool IsStrictValidation => Workspace.Knowledge?.StrictValidation ?? false;
    private int _deadLinks;
    private bool _validate, _activity, _allTrees, _more;
    private string? _indexError;
    private IReadOnlyList<GitRefSummary>? _commits;
    private IReadOnlyList<WorktreeComparison>? _trees;
    private IReadOnlyList<WorkspaceInboxItem> _inbox = [];
    private GitWorktreeStatus? Primary => _trees?.FirstOrDefault()?.Checkout;
    private RemoteResult? _remote;
    private bool _checking;
    private string Tab(string tab) => TabUrl(Workspace.Key, tab);

    protected override void OnInitialized()
    {
        var query = QueryHelpers.ParseQuery(new Uri(Navigation.Uri).Query);
        _validate = query.GetValueOrDefault("validateStrict") == "1";
        _activity = query.GetValueOrDefault("view") == "activity";
        if (string.IsNullOrWhiteSpace(Workspace.RootPath))
        {
            _trees = [];
            _commits = [];
        }
    }

    protected override void OnParametersSet() => _inbox = WorkspaceInbox.BuildItems(Data.Tasks);

    // The initial response only needs the Task rollup already held by the shell.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        var token = _lifetime.Token;
        try
        {
            var jobs = new List<Task> { LoadKnowledgeAsync(token) };
            if (Workspace.RootPath is { } root && _trees is null)
            {
                jobs.Add(LoadCommitsAsync(root, token));
                jobs.Add(LoadTreesAsync(root, token));
            }
            await Task.WhenAll(jobs);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task LoadKnowledgeAsync(CancellationToken token)
    {
        try
        {
            var index = await Task.Run(() => Index.RebuildWorkspaceAsync(Workspace, token), token);
            Knowledge = index;
            if (index.State == "indexed")
                _deadLinks = (await Index.GetDeadLinksAsync(Workspace, token)).Count;
            if (_validate) StrictValidation = await Task.Run(() => Index.ValidateWorkspace(Workspace, strict: true), token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KnowledgeIndexException)
        {
            _indexError = "Knowledge index unavailable. Try reindexing.";
        }
        if (!token.IsCancellationRequested) StateHasChanged();
    }

    private async Task LoadCommitsAsync(string root, CancellationToken token)
    {
        _commits = await Task.Run(() => Git.GetRecentActivityAsync(root, _activity ? 100 : 10, token), token);
        if (!token.IsCancellationRequested) StateHasChanged();
    }

    private async Task LoadTreesAsync(string root, CancellationToken token)
    {
        _trees = await Task.Run(() => Git.CompareWorktreesAsync(root, token), token);
        token.ThrowIfCancellationRequested();
        _remote = Remotes.Peek(root);
        _checking = !_activity && _trees.Count > 0;
        StateHasChanged();
        if (!_checking) return;
        // One shared, throttled lookup for the entire repository. Never block local results.
        _remote = await Remotes.RefreshAsync(root, force: false).WaitAsync(token);
        _checking = false;
        if (!token.IsCancellationRequested) StateHasChanged();
    }

    private static bool Diverged(WorktreeComparison row) => row is { Ahead: > 0, Behind: > 0 };
    private static bool Attention(WorktreeComparison row) => row.Checkout.IsDirty || Diverged(row);
    private static string Branch(WorktreeComparison row) => row.Checkout.Branch ?? row.Checkout.HeadSha?[..7] ?? "Detached";
    private string Compare(WorktreeComparison row) => row.Checkout.IsDirty
        ? DiffUrl(Workspace.Key, worktreePath: row.Checkout.IsMain ? null : row.Checkout.Path)
        : DiffUrl(Workspace.Key, baseRef: Primary?.HeadSha, headRef: row.Checkout.HeadSha);

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
