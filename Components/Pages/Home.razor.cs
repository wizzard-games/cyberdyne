using Cyberdyne.Components.Workspace;
using Cyberdyne.Mcp;
using Cyberdyne.Workspaces;
using Cyberdyne.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.JSInterop;

namespace Cyberdyne.Components.Pages;

public partial class Home
{
    [Parameter] public string? WorkspaceKey { get; set; }
    [SupplyParameterFromQuery(Name="tab")] public string? Section { get; set; }
    [SupplyParameterFromQuery(Name="docId")] public string? DocumentId { get; set; }
    [SupplyParameterFromQuery(Name="item")] public string? ItemId { get; set; }
    [SupplyParameterFromQuery(Name="inboxKind")] public string? InboxKind { get; set; }
    [SupplyParameterFromQuery(Name="page")] public string? PagePath { get; set; }

    private sealed record Row(WorkspaceRecord Workspace, WorkspaceInboxItem Item);
    private WorkspacePortfolioRollup? PortfolioData;
    private WorkspaceRecord? Current;
    private readonly Dictionary<(string Workspace,bool Files),ExplorerSession> Sessions = [];
    private ExplorerSession? Session;
    private KnowledgeDesk? Desk;
    private List<Row> All = [], Scoped = [];
    private Row? Selected;
    private string Tab = "", Filter = "", MailSearch = "", Preferred = "";
    private string? Last, Problem, ReturnUrl;
    private bool Compact, DirectoryPage;
    private bool Overview => Tab == "overview";
    private bool Sidecars => Tab == "sidecars";
    private bool Worktrees => Tab == "worktrees";
    private bool Diff => Tab == "diff";
    private bool Pages => Tab == "pages";
    private bool Inbox => Tab == "inbox";
    private bool Knowledge => Tab is "documents" or "knowledge";
    private bool Files => Tab == "files";
    private bool Editor => Knowledge || Files;
    private bool Ideas => Tab == "ideas";
    private string IdeasLink => WorkspaceLink("ideas");
    private bool CreateIdea;
    private string CreateUrl(bool idea) => idea ? IdeasLink + "#capture-idea" : WorkspaceLink("tasks") + "&newTask=1";
    private string DetailKey => Tab == "tasks" ? $"tasks:{Current?.Key}" : Nav.Uri;
    private string PageName => DirectoryPage ? "Workspaces" : Knowledge ? "Knowledge" :
        Links.FirstOrDefault(link => link.Item1 == Tab).Item2 ?? Tab switch
        {
            "portfolio" => "Control Center",
            "mcp" => "MCP setup",
            _ => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(Tab)
        };
    private string SwitchTab => Knowledge ? "documents" : Current is null ? "inbox" : Tab;
    private string InboxLink => ReturnUrl ?? (Current is null ? "/" : WorkspaceUiFormatting.TabUrl(Current.Key,"inbox"));
    private string KnowledgeLink => WorkspaceLink("documents");
    private string WorkspaceLink(string tab) => (Current?.Key ?? Selected?.Workspace.Key ?? (Preferred.Length > 0 ? Preferred : Last)
        ?? PortfolioData?.Workspaces.FirstOrDefault()?.Workspace.Key) is { } key
        ? WorkspaceUiFormatting.TabUrl(key,tab) : "/workspaces";
    private string Search
    {
        get => Editor ? Session?.Search ?? "" : MailSearch;
        set { if (Editor && Session is not null) Session.Search=value; else MailSearch=value; }
    }
    private IEnumerable<Row> Results => Scoped.Where(r =>
        $"{r.Workspace.Name} {r.Item.Task.Title} {r.Item.Headline} {r.Item.Task.TaskId}".Contains(MailSearch.Trim(),StringComparison.OrdinalIgnoreCase));
    private List<Row> Visible => Results.Where(r=>Matches(r.Item,Filter)).ToList();
    private static bool Matches(WorkspaceInboxItem item,string filter) =>
        filter == "" || item.Kind == filter || filter == "review" && item.Kind == "signoff";
    private static readonly (string Key,string Label,string Icon,string Color)[] Folders =
    [
        ("","All","all","var(--accent)"), ("review","Reviews","Review","#ffbf69"),
        ("question","Questions","Question","#82baff"), ("expired","Expired leases","Expired","#ff7383")
    ];
    private static readonly (string,string)[] Links =
    [
        ("assets","Assets"),
        ("suggestions","Suggestions"),("tags","Tags"),("dead-links","Dead links"),("setup","MCP setup")
    ];
    private static readonly string[] Icons = ["layers","triangle","hex","orbit"];
    private static readonly string[] Colors = ["#ff687a","#79acff","#b292ff","#50d6b0"];
    private int WorkspaceNumber(WorkspaceRecord w) => PortfolioData!.Workspaces.TakeWhile(r=>r.Workspace!=w).Count()%4;
    private string MailUrl(string filter,Row? row=null)
    {
        var url = Current is null ? "/?tab=inbox" : WorkspaceUiFormatting.TabUrl(Current.Key,"inbox");
        if (filter.Length>0) url=QueryHelpers.AddQueryString(url,"inboxKind",filter);
        if (row is not null) url=QueryHelpers.AddQueryString(QueryHelpers.AddQueryString(url,"item",row.Item.ItemId),"from",row.Workspace.Key);
        return url;
    }
    private void Clear() { MailSearch=""; Nav.NavigateTo(MailUrl("")); }
    internal static string Age(DateTimeOffset date)
    {
        var age=DateTimeOffset.UtcNow-date;
        return age.TotalMinutes<1?"now":age.TotalHours<1?$"{(int)age.TotalMinutes}m":
            age.TotalDays<1?$"{(int)age.TotalHours}h":$"{(int)age.TotalDays}d";
    }
    private void AfterDelete(ExplorerSession session)
    {
        if (!Editor || Session != session) return;
        var url = session.Active is { } next
            ? WorkspaceUiFormatting.DocumentUrlFor(session.Workspace.Key, next.Id, session.Tab)
            : WorkspaceUiFormatting.TabUrl(session.Workspace.Key, session.Tab);
        Nav.NavigateTo(url, replace: true);
    }
    private void GoFile(string id) => Nav.NavigateTo(WorkspaceUiFormatting.DocumentUrlFor(Current!.Key,id,Session!.Tab));
    private Task ShowCreate() => Desk?.ShowCreate() ?? Task.CompletedTask;

    private static readonly TimeSpan BurstWindow = TimeSpan.FromMilliseconds(250);
    private readonly CancellationTokenSource lifetime = new();
    private int Revision;

    protected override void OnInitialized()
    {
        // Subscribe before the first load, so no change is lost between the two. Prerendering has no page to update.
        if (RendererInfo.IsInteractive) _ = ListenAsync(Changes.SubscribeToAllTasks(), lifetime.Token);
    }

    private async Task ListenAsync(ResourceChangeSubscription subscription, CancellationToken token)
    {
        using var _ = subscription;
        try
        {
            while (await subscription.Reader.WaitToReadAsync(token))
            {
                // One agent action can publish several changes: reload once for all of them.
                await Task.Delay(BurstWindow, token);
                while (subscription.Reader.TryRead(out var _)) { }
                try
                {
                    var portfolio = await Rollups.GetPortfolioRollupAsync(cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    ShowTasks(portfolio, Current?.Key);
                    Selected = Scoped.FirstOrDefault(r => r.Workspace.Key == Selected?.Workspace.Key && r.Item.ItemId == Selected.Item.ItemId);
                    if (Selected is null) ReturnUrl = null;
                    Revision++;
                    StateHasChanged();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.LogWarning(ex, "Live Task update failed. The next change tries again.");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ShowTasks(WorkspacePortfolioRollup portfolio, string? key)
    {
        PortfolioData=portfolio;
        All=portfolio.Workspaces.SelectMany(w=>WorkspaceInbox.BuildItems(w.Tasks).Select(i=>new Row(w.Workspace,i)))
            .OrderByDescending(r=>r.Item.CreatedAt).ToList();
        Current=portfolio.Workspaces.FirstOrDefault(r=>r.Workspace.Key==key)?.Workspace;
        Scoped=key is null?All:All.Where(r=>r.Workspace.Key==key).ToList();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    private int generation;
    protected override async Task OnParametersSetAsync()
    {
        var request=++generation;
        var uri=new Uri(Nav.Uri);
        var query=QueryHelpers.ParseQuery(uri.Query);
        var path=uri.AbsolutePath.TrimEnd('/');
        var directory=path=="/workspaces";
        var key=WorkspaceKey;
        var isDiffRoute=key is not null && path.EndsWith("/diff",StringComparison.OrdinalIgnoreCase);
        var tab=isDiffRoute ? "diff" : Section ?? (key is not null?"overview":directory?"directory":"inbox");
        if (key is null && tab is not ("portfolio" or "directory")) tab="inbox";
        var portfolio=PortfolioData;
        if (portfolio is null || tab=="inbox" || (tab=="overview" && !Overview) || key!=Current?.Key)
            portfolio=await Rollups.GetPortfolioRollupAsync();
        if (request!=generation) return;
        ShowTasks(portfolio,key);
        DirectoryPage=directory;
        Problem=null;
        Tab=tab;
        if (key is not null && Current is null) { Problem="Workspace not found."; return; }
        if (Inbox)
        {
            Filter=Folders.Any(f=>f.Key==InboxKind)?InboxKind!:"";
            Selected=Scoped.FirstOrDefault(r=>r.Item.ItemId==ItemId && (key!=null || r.Workspace.Key==query["from"].ToString()));
            ReturnUrl=Selected is null?null:MailUrl(Filter,Selected);
        }
        if (!Editor || Current is null) return;
        if (Current.Key!=Selected?.Workspace.Key) ReturnUrl=null;
        var workspace=Current;
        Last=workspace.Key;
        var files=Files;
        if (!Sessions.TryGetValue((Last,files),out var session)) Sessions[(Last,files)]=session=new(workspace,files);
        Session=session;
        try
        {
            if (session.Index is null || query.ContainsKey("refresh") || !session.Dirty && session.Active is null)
                session.Index=await Index.RebuildWorkspaceAsync(workspace);
            if (request!=generation) return;
            if (query.ContainsKey("search")) session.Search=query["search"].ToString();
            if (query.ContainsKey("kind")) session.Kind=query["kind"].ToString();
            var id=DocumentId ?? session.Active?.Id ?? session.Documents.OrderByDescending(d=>d.ModifiedUtc).FirstOrDefault()?.Id;
            if (id is null) return;
            if (!session.Files.TryGetValue(id,out var file))
            {
                var view=await Content.ReadAsync(workspace,id,target=>WorkspaceUiFormatting.DocumentUrlFor(workspace.Key,target));
                if (request!=generation) return;
                if (view is null) { Problem="Document not found. Select another file."; return; }
                if (!session.Owns(view.Detail.RootKey,view.Detail.RelativePath))
                {
                    // Both editors must split the same index, or each can send the document to the other.
                    if (Sessions.TryGetValue((workspace.Key,!files),out var other)) other.Index=session.Index;
                    Nav.NavigateTo(WorkspaceUiFormatting.DocumentUrlFor(workspace.Key,id,files ? "documents" : "files"),replace:true);
                    return;
                }
                file=new(view);
            }
            session.Open(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Cyberdyne.Knowledge.KnowledgeIndexException)
        {
            Problem=ex.Message;
        }
    }

    protected override async Task OnAfterRenderAsync(bool first)
    {
        if (first)
        {
            var prefs=await JS.InvokeAsync<string[]>("workspaceUI.load");
            Compact=prefs[0]=="compact";
            Preferred=prefs[1];
            StateHasChanged();
        }
        await JS.InvokeVoidAsync("workspaceUI.sync",Nav.Uri);
    }
    private async Task SavePreferences() =>
        await JS.InvokeVoidAsync("workspaceUI.save",Compact?"compact":"normal",Preferred);
}
