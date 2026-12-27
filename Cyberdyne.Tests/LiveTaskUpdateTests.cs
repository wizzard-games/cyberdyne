using Cyberdyne.Components.Pages;
using Cyberdyne.Components.Workspace;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>Renders the page as an open browser tab holds it, then changes a Task through the store.</summary>
public sealed class LiveTaskUpdateTests
{
    private const string Key = "demo";

    [Fact]
    public async Task InboxAddsNewItemsAndKeepsTheOpenAnswerForm()
    {
        await using var page = await OpenPage.CreateAsync();
        var asked = await page.Tasks.CreateTaskAsync(Key, "First task", "");
        var request = await AskAsync(page, asked.TaskId, "Which colour?");
        await page.OpenAsync($"/workspaces/{Key}?tab=inbox&item=req:{request}&from={Key}");
        Assert.Contains("Which colour?", await page.HtmlAsync());

        var other = await page.Tasks.CreateTaskAsync(Key, "Second task", "");
        await AskAsync(page, other.TaskId, "Which size?");
        await page.WaitForAsync("Which size?");
        // Another change to the open Task replaces its record. The form must stay, or the typed text is lost.
        await page.Tasks.AddAttachmentAsync(Key, asked.TaskId, "shot.png", new MemoryStream([1]), "image/png");
        await page.WaitForAsync("shot.png");

        Assert.Equal(1, page.Created<WorkspaceInboxTab>());
        Assert.Equal(1, page.Created<TaskInputRequestCard>());
    }

    [Fact]
    public async Task TasksListUpdatesAndKeepsTheOpenTask()
    {
        await using var page = await OpenPage.CreateAsync();
        await page.Tasks.CreateTaskAsync(Key, "Open task", "The open description");
        await page.OpenAsync($"/workspaces/{Key}?tab=tasks");
        Assert.Contains("The open description", await page.HtmlAsync());

        // The new Task sorts first, and no Task is named in the URL.
        await page.Tasks.CreateTaskAsync(Key, "Urgent task", "The urgent description", priority: 3);
        var html = await page.WaitForAsync("Urgent task");

        Assert.Contains("The open description", html);
        Assert.DoesNotContain("The urgent description", html);
        Assert.Equal(1, page.Created<TaskInspector>());
    }

    [Fact]
    public async Task TaskPageShowsTheHandoffNoteAsSafeMarkdown()
    {
        await using var page = await OpenPage.CreateAsync();
        var task = await page.Tasks.CreateTaskAsync(Key, "Handed over", "");
        await page.OpenAsync($"/workspaces/{Key}?tab=tasks");
        Assert.DoesNotContain("Handoff note", await page.HtmlAsync());

        var claim = await page.Tasks.ClaimTaskAsync(Key, task.TaskId, "agent-1");
        await page.Tasks.RenewLeaseAsync(Key, task.TaskId, claim.LeaseToken!, handoffNote: "**Next:** tests <script>alert(1)</script>");
        var html = await page.WaitForAsync("Handoff note");
        Assert.Contains("<strong>Next:</strong>", html);
        Assert.DoesNotContain("<script>alert(1)", html);
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("overview&view=activity")]
    public async Task OverviewShowsANewTask(string tab)
    {
        await using var page = await OpenPage.CreateAsync();
        await page.OpenAsync($"/workspaces/{Key}?tab={tab}");
        Assert.DoesNotContain("Arrived later", await page.HtmlAsync());

        var task = await page.Tasks.CreateTaskAsync(Key, "Arrived later", "");
        await page.WaitForAsync("Arrived later");
        if (tab != "overview") return;

        await AskAsync(page, task.TaskId, "Needs an answer");
        Assert.Contains("1 pending in Inbox", await page.WaitForAsync("Needs an answer"));
    }

    /// <summary>Asks on the Task and returns the request id. The first call claims the Task.</summary>
    private static async Task<string> AskAsync(OpenPage page, string taskId, string prompt)
    {
        var claim = await page.Tasks.ClaimTaskAsync(Key, taskId, "agent-1");
        var request = await page.Tasks.CreateInputRequestAsync(
            Key, taskId, claim.LeaseToken!, prompt, [new("answer", "Answer", TaskInputFieldKinds.Text, [])]);
        return request.RequestId;
    }

    /// <summary>An interactive renderer over the real services, with no browser behind it.</summary>
#pragma warning disable BL0006 // The base class names a render tree type.
    private sealed class OpenPage : StaticHtmlRenderer, IAsyncDisposable
    {
        private readonly TestDataRoot _data;
        private readonly ServiceProvider _services;
        private readonly CountingActivator _activator;
        private HtmlRootComponent _root;

        private OpenPage(TestDataRoot data, ServiceProvider services)
            : base(services, services.GetRequiredService<ILoggerFactory>())
        {
            _data = data;
            _services = services;
            _activator = (CountingActivator)services.GetRequiredService<IComponentActivator>();
        }

        protected override RendererInfo RendererInfo => new("Server", isInteractive: true);

        public TaskLeaseStore Tasks => _services.GetRequiredService<TaskLeaseStore>();

        public static async Task<OpenPage> CreateAsync()
        {
            var data = TestDataRoot.Create();
            await data.CreateWorkspaceAsync("Demo", Key, data.CreateKnowledgeRoot());
            var services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(new CyberdyneStorageOptions(data.Root))
                .AddSingleton(TimeProvider.System)
                .AddSingleton<WorkspaceStore>()
                .AddSingleton<WorkspaceRollupService>()
                .AddSingleton<CyberdyneRulesEngine>()
                .AddSingleton<KnowledgeIndexService>()
                .AddSingleton<KnowledgeMutationService>()
                .AddSingleton<KnowledgeSuggestionStore>()
                .AddSingleton<KnowledgeQueryViewRenderer>()
                .AddSingleton<KnowledgeTransclusionService>()
                .AddSingleton<KnowledgeDocumentContentService>()
                .AddSingleton<WorkspaceSkillsService>()
                .AddSingleton<ResourceChangeNotifier>()
                .AddSingleton<TaskLeaseStore>()
                .AddSingleton<CodexSidecar>()
                .AddSingleton<GitRepoInspector>()
                .AddSingleton<GitLocalMerger>()
                .AddSingleton<GitHubWorktreeReader>()
                .AddSingleton<WorktreeRemoteCache>()
                .AddSingleton<NavigationManager, Navigation>()
                .AddSingleton<AntiforgeryStateProvider, NoAntiforgery>()
                .AddSingleton<IJSRuntime, NoBrowser>()
                .AddSingleton<IComponentActivator, CountingActivator>()
                .AddSupplyValueFromQueryProvider()
                .BuildServiceProvider();
            return new OpenPage(data, services);
        }

        public Task OpenAsync(string url) => Dispatcher.InvokeAsync(async () =>
        {
            _services.GetRequiredService<NavigationManager>().NavigateTo(url);
            _root = BeginRenderingComponent(typeof(Home), ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(Home.WorkspaceKey)] = Key }));
            await _root.QuiescenceTask;
        });

        public Task<string> HtmlAsync() => Dispatcher.InvokeAsync(() => _root.ToHtmlString());

        public async Task<string> WaitForAsync(string text)
        {
            var html = "";
            for (var i = 0; i < 250; i++)
            {
                html = await HtmlAsync();
                if (html.Contains(text, StringComparison.Ordinal)) return html;
                await Task.Delay(20);
            }

            Assert.Fail($"The open page never showed '{text}'.\n{html}");
            return html;
        }

        public int Created<T>() => _activator.Types.Count(type => type == typeof(T));

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await base.DisposeAsync();
            await _services.DisposeAsync();
            _data.Dispose();
        }
    }

#pragma warning restore BL0006

    private sealed class CountingActivator : IComponentActivator
    {
        public System.Collections.Concurrent.ConcurrentQueue<Type> Types { get; } = new();

        public IComponent CreateInstance(Type componentType)
        {
            Types.Enqueue(componentType);
            return (IComponent)Activator.CreateInstance(componentType)!;
        }
    }

    private sealed class Navigation : NavigationManager
    {
        public Navigation() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, NavigationOptions options) =>
            Uri = ToAbsoluteUri(uri).ToString();
    }

    private sealed class NoAntiforgery : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class NoBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult<TValue>(default!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
