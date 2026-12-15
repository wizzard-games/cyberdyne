using Cyberdyne.Components.Workspace;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cyberdyne.Tests;

public class WorkspaceOverviewTests
{
    private sealed class Navigation : NavigationManager
    {
        public Navigation(string query) => Initialize("http://localhost/", "http://localhost/workspaces/demo" + query);
    }

    private sealed class Reader : GitHubWorktreeReader
    {
        public int Calls;
        public override Task<RemoteSnapshot?> ReadAsync(string root, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<RemoteSnapshot?>(null);
        }
    }

    [Theory]
    [InlineData("", "Needs attention", "Workspace activity")]
    [InlineData("?tab=overview&view=activity", "Workspace activity", "Needs attention")]
    public async Task InitialHtmlOnlyRendersRequestedViewWithoutStartingRemoteWork(string query, string expected, string hidden)
    {
        var reader = new Reader();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var remote = new WorktreeRemoteCache(reader, TimeProvider.System);
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<NavigationManager>(new Navigation(query))
            .AddSingleton(new CyberdyneStorageOptions(root))
            .AddSingleton<KnowledgeIndexService>()
            .AddSingleton<GitRepoInspector>()
            .AddSingleton(remote)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var data = new WorkspaceRollupItem(new("demo", "Demo", root, default, default), [], [], new(0,0,0,0,0,0,0,0,0));
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Data"] = data });
            return (await renderer.RenderComponentAsync<WorkspaceOverviewTab>(parameters)).ToHtmlString();
        });
        Assert.Contains(expected, html);
        Assert.DoesNotContain(hidden, html);
        Assert.Null(remote.Peek(root));
        Assert.Equal(0, reader.Calls);
        Assert.False(Directory.Exists(root));
    }
}
