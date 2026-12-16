using System.Net;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorkspacePagesTests : IClassFixture<CyberdyneWebApplicationFactory>, IDisposable
{
    private readonly CyberdyneWebApplicationFactory _factory;
    private readonly TestDataRoot _repo = TestDataRoot.Create();
    private readonly string _key = $"pages-{Guid.NewGuid():N}";

    public WorkspacePagesTests(CyberdyneWebApplicationFactory factory) => _factory = factory;

    public void Dispose() => _repo.Dispose();

    [Fact]
    public async Task Get_ServesAPageInASandboxLimitedToItsFolder()
    {
        using var client = await CreateClientAsync(("report.html", "<h1>Report</h1>"));

        using var response = await client.GetAsync($"/workspaces/{_key}/pages/report.html");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("<h1>Report</h1>", await response.Content.ReadAsStringAsync());
        var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.StartsWith("sandbox allow-scripts ", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Contains($"default-src http://localhost/workspaces/{_key}/pages/ ", policy);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Theory]
    [InlineData("css/site.css", "text/css")]
    [InlineData("img/chart.svg", "image/svg+xml")]
    [InlineData("img/shot.png", "image/png")]
    public async Task Get_ServesAssetsWithTheirContentType(string path, string contentType)
    {
        using var client = await CreateClientAsync((path, "{}"));

        using var response = await client.GetAsync($"/workspaces/{_key}/pages/{path}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("pages")]
    [InlineData("pages/weekly")]
    public async Task Get_FolderRedirectsToItsIndexPage(string folder)
    {
        using var client = await CreateClientAsync(("index.html", "index"), ("weekly/index.html", "index"));

        using var redirect = await client.GetAsync($"/workspaces/{_key}/{folder}?q=1");
        using var index = await client.GetAsync($"/workspaces/{_key}/{folder}/");

        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal($"/workspaces/{_key}/{folder}/?q=1", redirect.Headers.Location?.ToString());
        Assert.Equal("index", await index.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("missing.html")]
    [InlineData("..%2Fsecret.html")]
    [InlineData("..%5Csecret.html")]
    [InlineData(".secret.html")]
    [InlineData("data.js")]
    [InlineData("data.json")]
    [InlineData("")]
    public async Task Get_RefusesWhatIsNotAPage(string path)
    {
        using var client = await CreateClientAsync(
            ("page.html", "page"),
            ("../secret.html", "secret"),
            (".secret.html", "hidden"),
            ("data.js", "window.data = 1"),
            ("data.json", "{}"));

        using var response = await client.GetAsync($"/workspaces/{_key}/pages/{path}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_RefusesALinkThatLeavesTheFolder()
    {
        using var client = await CreateClientAsync(("page.html", "page"), ("../secret.html", "secret"));
        var pages = Path.Combine(_repo.Root, ".cyberdyne", "pages");
        try
        {
            File.CreateSymbolicLink(Path.Combine(pages, "link.html"), Path.Combine(pages, "..", "secret.html"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return; // Windows needs Developer Mode or elevation to create a link.
        }

        using var response = await client.GetAsync($"/workspaces/{_key}/pages/link.html");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_WithoutAPagesFolderReturns404()
    {
        using var client = await CreateClientAsync();

        using var known = await client.GetAsync($"/workspaces/{_key}/pages/page.html");
        using var unknown = await client.GetAsync("/workspaces/no-such-workspace/pages/page.html");

        Assert.Equal(HttpStatusCode.NotFound, known.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Tab_ListsThePagesAndFramesTheSelectedOne()
    {
        using var client = await CreateClientAsync(
            ("index.html", "home"), ("reports/week 1.html", "report"), ("site.css", ""), (".draft.html", ""), (".git/x.html", ""));

        var home = await client.GetStringAsync($"/workspaces/{_key}?tab=pages");
        var report = await client.GetStringAsync($"/workspaces/{_key}?tab=pages&page=reports%2Fweek%201.html");
        var missing = await client.GetStringAsync($"/workspaces/{_key}?tab=pages&page=..%2Fsecret.html");

        Assert.Contains("title=\"reports/week 1.html\"", home);
        Assert.DoesNotContain("draft.html", home);
        Assert.DoesNotContain("x.html", home.Replace("index.html", ""));
        Assert.Contains($"<iframe src=\"/workspaces/{_key}/pages/index.html\"", home);
        Assert.Contains($"<iframe src=\"/workspaces/{_key}/pages/reports/week%201.html\"", report);
        Assert.Contains("Page not found", missing);
        Assert.DoesNotContain("<iframe", missing);
    }

    [Fact]
    public async Task Tab_WithoutPagesNamesTheFolder()
    {
        using var client = await CreateClientAsync();

        var html = await client.GetStringAsync($"/workspaces/{_key}?tab=pages");

        Assert.Contains("No pages yet", html);
        Assert.Contains(WebUtility.HtmlEncode(Path.Combine(_repo.Root, ".cyberdyne", "pages")), html);
    }

    [Theory]
    [InlineData("../pages/reports/week%201.html#totals", "reports/week 1.html")]
    [InlineData("../pages/missing.html", null)]
    [InlineData("../secret.html", null)]
    [InlineData("/pages/index.html", null)]
    [InlineData("../pages/%00.html", null)]
    public async Task KnowledgeLink_OpensAnExistingPageInTheTab(string target, string? page)
    {
        var kb = Path.Combine(_repo.Root, ".cyberdyne", "kb");
        Directory.CreateDirectory(kb);
        await File.WriteAllTextAsync(Path.Combine(kb, "doc.md"), $"---\nid: doc\ntype: wiki\n---\n# Doc\n\n[Link]({target})\n");
        using var client = await CreateClientAsync(("index.html", ""), ("reports/week 1.html", ""), ("../secret.html", ""));
        var workspace = (await _factory.Services.GetRequiredService<WorkspaceStore>().GetWorkspaceAsync(_key))! with
        {
            Knowledge = new WorkspaceKnowledgeConfig { Roots = [new WorkspaceKnowledgeRoot("kb", kb)] }
        };
        var index = _repo.CreateKnowledgeIndex();
        await index.RebuildWorkspaceAsync(workspace);

        var view = await new KnowledgeDocumentContentService(index).ReadAsync(workspace, "doc", _key, "", "");

        Assert.Contains(
            page is null ? "knowledge-link unresolved" : $"href=\"{WebUtility.HtmlEncode(WorkspacePageFiles.TabUrl(_key, page))}\" class=\"knowledge-link resolved\"",
            view!.RenderedHtml);
    }

    private async Task<HttpClient> CreateClientAsync(params (string Path, string Content)[] pages)
    {
        foreach (var (path, content) in pages)
        {
            var file = Path.GetFullPath(Path.Combine(_repo.Root, ".cyberdyne", "pages", path));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content);
        }

        await _factory.Services.GetRequiredService<WorkspaceStore>().CreateWorkspaceAsync("Pages", _key, _repo.Root);
        return _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }
}
