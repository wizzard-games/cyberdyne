using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Logging;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class McpOriginPolicyTests
{
    private static readonly CyberdyneEndpointOptions DefaultEndpoint = new((string?)null);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://localhost:9003")]
    [InlineData("http://localhost:5173")]
    [InlineData("https://cyberdyne.dev.localhost:9003")]
    [InlineData("http://127.0.0.1:9003")]
    [InlineData("http://[::1]:9003")]
    public void IsAllowed_AcceptsMissingAndLoopbackOrigins(string? origin)
    {
        Assert.True(McpOriginPolicy.IsAllowed(origin, DefaultEndpoint));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("https://localhost.evil.example")]
    [InlineData("null")]
    [InlineData("file://")]
    [InlineData("chrome-extension://abcdef")]
    [InlineData("https://localhost:9003, https://evil.example")]
    public void IsAllowed_RejectsOtherOrigins(string origin)
    {
        Assert.False(McpOriginPolicy.IsAllowed(origin, DefaultEndpoint));
    }

    [Fact]
    public void IsAllowed_AcceptsConfiguredBaseUrlHost()
    {
        var endpoint = new CyberdyneEndpointOptions("https://devbox.lan:9003");

        Assert.True(McpOriginPolicy.IsAllowed("https://devbox.lan:9003", endpoint));
        Assert.False(McpOriginPolicy.IsAllowed("https://devbox.lan:8443", endpoint));
    }

    [Fact]
    public void FindExposed_ReturnsOnlyNonLoopbackAddresses()
    {
        var exposed = LoopbackAddresses.FindExposed(
        [
            "http://localhost:9003",
            "http://cyberdyne.localhost:9003",
            "http://127.0.0.1:9003",
            "http://[::1]:9003",
            "http://0.0.0.0:9003",
            "http://[::]:9003",
            "http://*:9003",
            "http://+:9003",
            "http://192.168.1.20:9003"
        ]);

        Assert.Equal<string>(
            ["http://0.0.0.0:9003", "http://[::]:9003", "http://*:9003", "http://+:9003", "http://192.168.1.20:9003"],
            exposed);
    }
}

public sealed class CyberdyneWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly TestDataRoot _dataRoot = TestDataRoot.Create();

    static CyberdyneWebApplicationFactory()
    {
        Environment.SetEnvironmentVariable("CYBERDYNE_NO_TRAY", "1");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddProvider(new CyberdyneFileLoggerProvider(Path.Combine(_dataRoot.Root, "logs")));
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<CyberdyneStorageOptions>();
            services.AddSingleton(new CyberdyneStorageOptions(_dataRoot.Root));
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(_dataRoot.Root, "keys")));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _dataRoot.Dispose();
        }
    }
}

public sealed class WebEndpointsTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private readonly CyberdyneWebApplicationFactory _factory;

    public WebEndpointsTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetMcpDiagnostics_Returns200Json()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/diagnostics/mcp");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("totalRequests", out _));
        Assert.True(doc.RootElement.TryGetProperty("entries", out var entries));
        Assert.Equal(JsonValueKind.Array, entries.ValueKind);
    }

    [Theory]
    [InlineData("/workspaces/any-ws/mcp")]
    [InlineData("/workspaces/any-ws/mcp/")]
    [InlineData("/workspaces/any-ws/MCP/")]
    public async Task PostMcp_FromForeignOrigin_Returns403(string path)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
                Encoding.UTF8,
                "text/plain")
        };
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Accept", "application/json, text/event-stream");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetDiagnosticsLogs_Returns200Json()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/diagnostics/logs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("mcp", doc.RootElement.GetProperty("kind").GetString());
        Assert.True(doc.RootElement.TryGetProperty("lines", out var lines));
        Assert.Equal(JsonValueKind.Array, lines.ValueKind);
    }

    [Fact]
    public async Task GetTaskAttachment_SvgIncludesSecurityHeadersAndForcesDownload()
    {
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();

        var workspace = await store.CreateWorkspaceAsync("Attachment Test", "att-svg-ws", rootPath: null);
        var task = await tasks.CreateTaskAsync(workspace.Key, "Render diagram", "Check SVG download");

        var svgBytes = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        await using var stream = new MemoryStream(svgBytes);
        var attachment = await tasks.AddAttachmentAsync(
            workspace.Key,
            task.TaskId,
            "diagram.svg",
            stream,
            contentType: "image/svg+xml",
            description: "Vector diagram",
            actorId: "test");

        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(
            $"/workspaces/{workspace.Key}/tasks/{task.TaskId}/attachments/{attachment.AttachmentId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniffValues));
        Assert.Contains("nosniff", nosniffValues);

        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
        var csp = string.Join("; ", cspValues);
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("sandbox", csp);

        Assert.NotNull(response.Content.Headers.ContentDisposition);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition.DispositionType);
    }

    [Fact]
    public async Task PostCreateWorkspace_RejectsMissingAntiforgeryToken()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["name"] = "No Token Workspace",
            ["key"] = "no-token-ws",
            ["rootPath"] = ""
        });

        using var response = await client.PostAsync("/workspaces/create", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostCreateWorkspace_SucceedsWithValidAntiforgeryToken()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var pageResponse = await client.GetAsync("/workspaces");
        pageResponse.EnsureSuccessStatusCode();
        var html = await pageResponse.Content.ReadAsStringAsync();
        var token = ExtractAntiforgeryToken(html);

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["name"] = "Valid Token Workspace",
            ["key"] = "valid-token-ws",
            ["rootPath"] = ""
        });

        using var postResponse = await client.PostAsync("/workspaces/create", content);

        Assert.Equal(HttpStatusCode.Redirect, postResponse.StatusCode);
        Assert.Equal("/workspaces/valid-token-ws", postResponse.Headers.Location?.ToString());

        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        var created = await store.GetWorkspaceAsync("valid-token-ws");
        Assert.NotNull(created);
        Assert.Equal("Valid Token Workspace", created.Name);
    }

    [Fact]
    public async Task KnowledgeSuggestionsTab_RendersDiffAndAcceptsViaPost()
    {
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        var suggestions = _factory.Services.GetRequiredService<KnowledgeSuggestionStore>();
        var storageOptions = _factory.Services.GetRequiredService<CyberdyneStorageOptions>();

        var repoDir = Path.Combine(storageOptions.DataRoot, "test-suggest-repo");
        Directory.CreateDirectory(Path.Combine(repoDir, "wiki"));
        var docPath = Path.Combine(repoDir, "wiki", "notes.md");
        await File.WriteAllTextAsync(docPath,
            """
            ---
            type: wiki
            title: Notes
            status: active
            ---
            # Notes

            Original line.
            """);

        var workspace = await store.CreateWorkspaceAsync("Suggest Test", "suggest-test", repoDir);
        var created = await suggestions.CreateAsync(
            workspace,
            "workspace",
            "wiki/notes.md",
            edits: [new KnowledgePatchEdit("Original line.", "Accepted line.")],
            summary: "Update notes line");
        Assert.True(created.Created);
        var suggestionId = created.Suggestion!.SuggestionId;

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var pageResponse = await client.GetAsync($"/workspaces/suggest-test?tab=suggestions&suggestionId={suggestionId}");
        pageResponse.EnsureSuccessStatusCode();
        var html = await pageResponse.Content.ReadAsStringAsync();
        Assert.Contains("Update notes line", html, StringComparison.Ordinal);
        Assert.Contains("Original line.", html, StringComparison.Ordinal);
        Assert.Contains("Accepted line.", html, StringComparison.Ordinal);

        var token = ExtractAntiforgeryToken(html);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["note"] = "Approved in UI"
        });

        using var postResponse = await client.PostAsync(
            $"/workspaces/suggest-test/knowledge/suggestions/{suggestionId}/accept",
            form);
        Assert.Equal(HttpStatusCode.Redirect, postResponse.StatusCode);

        var diskContent = await File.ReadAllTextAsync(docPath);
        Assert.Contains("Accepted line.", diskContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SidecarsPageShowsSavedBindingAndSupportsPausing()
    {
        const string key = "sidecar-page";
        await _factory.Services.GetRequiredService<WorkspaceStore>().CreateWorkspaceAsync("Sidecars", key, "");
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var sidecar = _factory.Services.GetRequiredService<CodexSidecar>();
        using var client = _factory.CreateClient();
        var empty = await client.GetStringAsync($"/workspaces/{key}?tab=sidecars");
        Assert.Contains("No Tasks bound", empty);
        var task = await tasks.CreateTaskAsync(key, "Bound task", "Test");
        var thread = Guid.NewGuid().ToString();
        Assert.Equal(0, await sidecar.RunAsync(["codex", "bind", task.TaskId, "--workspace", key, "--thread", thread],
            TextWriter.Null, TextWriter.Null, ""));
        var board = await client.GetStringAsync($"/workspaces/{key}?tab=tasks&taskId={task.TaskId}");
        Assert.Contains("Wake Target", board);
        Assert.Contains(thread, board);
        var token = ExtractAntiforgeryToken(board);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        using var response = await client.PostAsync($"/workspaces/{key}/sidecars/codex/enabled?enabled=false", form);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("Saved bindings are preserved", page);
        Assert.Contains(thread, page);
        Assert.Contains("Antigravity", page);
        Assert.Contains("Queue accepted", page);
    }

    [Fact]
    public async Task Tasks_RenderSafeMarkdownAndKeepAuditCollapsed()
    {
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var workspace = await store.CreateWorkspaceAsync("Inspect Task", "inspect-task", rootPath: null);
        var task = await tasks.CreateTaskAsync(workspace.Key, "Inspect a task",
            "## Acceptance\n\n- **Check** `output`\n\n<script>unsafe()</script>\n\n[bad](javascript:unsafe)");

        using var client = _factory.CreateClient();
        var html = await client.GetStringAsync($"/workspaces/inspect-task?tab=tasks&taskId={task.TaskId}");

        Assert.Contains("<strong>Check</strong> <code>output</code>", html);
        Assert.DoesNotContain("<script>unsafe()", html);
        Assert.DoesNotContain("href=\"javascript:unsafe", html);
        Assert.Matches(@"<details class=""inspector-fold"">\s*<summary>Audit timeline", html);
        Assert.Contains("popovertarget=\"task-menu\"", html);
        Assert.Contains("src=\"/signal.svg\"", html);
    }

    [Fact]
    public async Task PostCreateTask_RecordsTheUiAsTheActor()
    {
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        await store.CreateWorkspaceAsync("Create Task Actor", "create-task-actor", "");

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        var board = await client.GetStringAsync("/workspaces/create-task-actor?tab=tasks");
        Assert.Contains("tab=tasks&amp;newTask=1", board);
        Assert.Contains("tab=ideas#capture-idea", board);
        Assert.DoesNotContain("Tasks views", board);
        using var pageResponse = await client.GetAsync("/workspaces/create-task-actor?tab=tasks&newTask=1");
        pageResponse.EnsureSuccessStatusCode();
        var token = ExtractAntiforgeryToken(await pageResponse.Content.ReadAsStringAsync());

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["title"] = "Made in the UI",
            ["taskId"] = "task-ui-actor",
            ["reviewSetting"] = "none"
        });

        using var postResponse = await client.PostAsync("/workspaces/create-task-actor/tasks/create", form);
        Assert.Equal(HttpStatusCode.Redirect, postResponse.StatusCode);

        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var task = await tasks.GetTaskAsync("create-task-actor", "task-ui-actor");
        Assert.NotNull(task);
        Assert.Equal("ui", Assert.Single(task.Events, e => e.Action == "task_create").ActorId);
        // The user can relax the review setting here. An agent cannot, over MCP.
        Assert.Equal(TaskReviewSettings.None, task.ReviewSetting);
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var inputMatch = Regex.Match(
            html,
            "<input\\b[^>]*name=\"__RequestVerificationToken\"[^>]*>",
            RegexOptions.IgnoreCase);
        Assert.True(inputMatch.Success, "Expected __RequestVerificationToken hidden input in rendered page HTML.");

        var valueMatch = Regex.Match(
            inputMatch.Value,
            "value=\"([^\"]+)\"",
            RegexOptions.IgnoreCase);
        Assert.True(valueMatch.Success, "Expected value attribute on __RequestVerificationToken input.");

        return WebUtility.HtmlDecode(valueMatch.Groups[1].Value);
    }
}
