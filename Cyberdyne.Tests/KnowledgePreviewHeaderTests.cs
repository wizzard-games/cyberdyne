using Cyberdyne.Components.Workspace;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cyberdyne.Tests;

public class KnowledgePreviewHeaderTests
{
    [Fact]
    public async Task OnlyConfiguredIndexGetsGuidanceEvenWithoutInstructions()
    {
        const string text = "---\ntype: workspace_index\n---\n# Index";
        Assert.Empty((await Render(text)).Trim());
        var html = await Render(text, true);
        Assert.Contains("Workspace index", html);
        Assert.Contains("instructions: |", html);
    }

    [Fact]
    public async Task IdeaShowsCurrentFieldsAndOmitsMissingStage()
    {
        var html = await Render("---\ntype: idea\nstatus: active\nstage: shaping\n---");
        Assert.Contains("Idea", html);
        Assert.Contains("active", html);
        Assert.Contains("Stage: shaping", html);
        Assert.DoesNotContain("Stage:", await Render("---\ntype: idea\n---"));
    }

    [Fact]
    public async Task ViewSettingsAreCollapsedAndEncoded()
    {
        var html = await Render("""
            ---
            type: view
            cyberdyne_view: sqlite
            cyberdyne_resource: cyberdyne://views/ideas
            cyberdyne_query: |
              SELECT '<script>'
            cyberdyne_row_template: '<b>{{title}}</b>'
            ---
            """);
        Assert.Contains("SQLite", html);
        Assert.Contains("<details", html);
        Assert.DoesNotContain(" open", html);
        Assert.Contains("cyberdyne://views/ideas", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&lt;b&gt;", html);
    }

    [Theory]
    [InlineData("# Plain Markdown")]
    [InlineData("---\ntype: wiki\nstatus: active\n---")]
    [InlineData("---\ntype: idea\nstage:")]
    public async Task OrdinaryAndUnfinishedDocumentsHaveNoHeader(string markdown) =>
        Assert.Empty((await Render(markdown)).Trim());

    private static async Task<string> Render(string markdown, bool index = false)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(KnowledgePreviewHeader.Markdown)] = markdown,
                [nameof(KnowledgePreviewHeader.IsWorkspaceIndex)] = index
            });
            return (await renderer.RenderComponentAsync<KnowledgePreviewHeader>(parameters)).ToHtmlString();
        });
    }
}
