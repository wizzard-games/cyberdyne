using System.IO.Pipelines;
using System.Threading.Channels;
using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Tests;

internal sealed class TestDataRoot : IDisposable
{
    private TestDataRoot(string root)
    {
        Root = root;
    }

    public string Root { get; }

    public static TestDataRoot Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "Cyberdyne.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return new TestDataRoot(root);
    }

    public WorkspaceStore CreateStore(TimeProvider? timeProvider = null) =>
        new(new CyberdyneStorageOptions(Root), timeProvider ?? TimeProvider.System);

    public TaskLeaseStore CreateTaskLeaseStore(TimeProvider? timeProvider = null) =>
        new(new CyberdyneStorageOptions(Root), timeProvider ?? TimeProvider.System);

    public KnowledgeIndexService CreateKnowledgeIndex() =>
        new(new CyberdyneStorageOptions(Root));

    public KnowledgeMutationService CreateKnowledgeMutations(KnowledgeIndexService? index = null) =>
        new(index ?? CreateKnowledgeIndex());

    public KnowledgeSuggestionStore CreateKnowledgeSuggestions(
        KnowledgeMutationService? mutations = null,
        TimeProvider? timeProvider = null) =>
        new(new CyberdyneStorageOptions(Root), mutations ?? CreateKnowledgeMutations(), timeProvider ?? TimeProvider.System);

    public string CreateKnowledgeRoot()
    {
        var root = Path.Combine(Root, "source");
        Directory.CreateDirectory(root);
        return root;
    }

    public Task<WorkspaceRecord> CreateWorkspaceAsync(
        string name = "Example Project",
        string? key = null,
        string? rootPath = null,
        WorkspaceKnowledgeConfig? knowledge = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default) =>
        CreateStore(timeProvider).CreateWorkspaceAsync(name, key, rootPath, knowledge, cancellationToken);

    public void Dispose()
    {
        if (!Directory.Exists(Root))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    return;
                }

                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }
}

internal sealed class FixedHttpContextAccessor(HttpContext context) : IHttpContextAccessor
{
    public HttpContext? HttpContext { get; set; } = context;
}

internal static class TestHttpContext
{
    public static DefaultHttpContext RouteContext(string workspaceKey, string? agent = null)
    {
        var context = new DefaultHttpContext();
        context.Request.RouteValues = new RouteValueDictionary
        {
            ["workspaceKey"] = workspaceKey
        };
        if (agent is not null)
        {
            context.Request.RouteValues["agent"] = agent;
        }

        return context;
    }

    public static IHttpContextAccessor AccessorFor(string workspaceKey, string? agent = null) =>
        new FixedHttpContextAccessor(RouteContext(workspaceKey, agent));

    public static McpWorkspaceContext ContextFor(string workspaceKey, string? agent = null) =>
        new(AccessorFor(workspaceKey, agent));
}

/// <summary>A no-op server transport for constructing a RequestContext in filter unit tests.</summary>
internal sealed class NullServerTransport : ITransport
{
    public string? SessionId => null;

    public ChannelReader<JsonRpcMessage> MessageReader { get; } =
        Channel.CreateUnbounded<JsonRpcMessage>().Reader;

    public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class InMemoryMcpPipe : IAsyncDisposable
{
    private readonly CancellationTokenSource _serverCts;

    private InMemoryMcpPipe(McpClient client, McpServer server, CancellationTokenSource serverCts)
    {
        Client = client;
        Server = server;
        _serverCts = serverCts;
    }

    public McpClient Client { get; }

    public McpServer Server { get; }

    public static async Task<InMemoryMcpPipe> ConnectAsync(
        McpServerOptions serverOptions,
        McpClientOptions? clientOptions = null,
        CancellationToken cancellationToken = default)
    {
        Pipe clientToServer = new();
        Pipe serverToClient = new();
        var serverCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var server = McpServer.Create(
            new StreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream()),
            serverOptions);
        _ = server.RunAsync(serverCts.Token);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            clientOptions,
            cancellationToken: cancellationToken);

        return new InMemoryMcpPipe(client, server, serverCts);
    }

    public async ValueTask DisposeAsync()
    {
        await _serverCts.CancelAsync();
        await Client.DisposeAsync();
        await Server.DisposeAsync();
        _serverCts.Dispose();
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtc;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}
