using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

// JsonRpcMessageContext.RoutingName is experimental in the SDK.
#pragma warning disable MCPEXP002

namespace Cyberdyne.Tests;

/// <summary>The MCP Events extension over real Streamable HTTP.</summary>
public sealed class TaskEventsTests(CyberdyneWebApplicationFactory factory) : IClassFixture<CyberdyneWebApplicationFactory>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private TaskLeaseStore Tasks => factory.Services.GetRequiredService<TaskLeaseStore>();

    [Fact]
    public async Task Server_AdvertisesEvents_AndListsEventTypes()
    {
        await using var client = await ConnectAsync("events-list");

        Assert.Contains(TaskEvents.ExtensionId, client.ServerCapabilities.Extensions!.Keys);
        // The other extensions keep working next to the custom handlers.
        Assert.Contains("io.modelcontextprotocol/skills", client.ServerCapabilities.Extensions.Keys);
        Assert.Contains("io.modelcontextprotocol/tasks", client.ServerCapabilities.Extensions.Keys);

        var result = await SendAsync(client, TaskEvents.ListMethod, new JsonObject());

        Assert.Equal("complete", (string?)result["resultType"]);
        var types = result["events"]!.AsArray();
        Assert.Equal(TaskEvents.EventTypes.Keys, types.Select(type => (string)type!["name"]!));
        Assert.All(types, type =>
        {
            Assert.Equal(["push", "poll"], type!["delivery"]!.AsArray().Select(mode => (string)mode!));
            Assert.Equal("object", (string?)type["inputSchema"]!["type"]);
            Assert.Equal("object", (string?)type["payloadSchema"]!["type"]);
        });
    }

    [Fact]
    public async Task Poll_StartsFromNow_ThenReturnsOnlyMatchingEventsAndResumes()
    {
        const string workspace = "events-poll";
        await using var client = await ConnectAsync(workspace);
        await Tasks.CreateTaskAsync(workspace, "Before", "Desc");

        var first = await PollAsync(client, cursor: null);
        Assert.Empty(first["events"]!.AsArray());

        var mine = await Tasks.CreateTaskAsync(workspace, "Mine", "Desc", actorId: "me");
        var one = await Tasks.CreateTaskAsync(workspace, "One", "Desc", actorId: "ui");
        var two = await Tasks.CreateTaskAsync(workspace, "Two", "Desc", actorId: "ui");
        var arguments = new JsonObject { ["excludeActor"] = "me" };

        var second = await PollAsync(client, (string?)first["cursor"], arguments, maxEvents: 1);
        var occurrence = Assert.Single(second["events"]!.AsArray())!;
        Assert.Equal("task.created", (string?)occurrence["name"]);
        Assert.Equal(one.TaskId, (string?)occurrence["data"]!["taskId"]);
        Assert.Equal("One", (string?)occurrence["data"]!["title"]);
        Assert.True((bool)second["hasMore"]!);

        var third = await PollAsync(client, (string?)second["cursor"], arguments);
        Assert.Equal(two.TaskId, (string?)Assert.Single(third["events"]!.AsArray())!["data"]!["taskId"]);
        Assert.False((bool)third["hasMore"]!);
        Assert.NotEqual(mine.TaskId, two.TaskId);
    }

    [Fact]
    public async Task Poll_MaxAge_SkipsOldEventsAndSaysSo()
    {
        const string workspace = "events-age";
        await using var client = await ConnectAsync(workspace);
        await Tasks.CreateTaskAsync(workspace, "Old", "Desc");
        await Task.Delay(50);

        var skipped = await PollAsync(client, "0", maxAgeMs: 1);
        Assert.Empty(skipped["events"]!.AsArray());
        Assert.True((bool)skipped["truncated"]!);

        var kept = await PollAsync(client, "0", maxAgeMs: long.MaxValue);
        Assert.Single(kept["events"]!.AsArray());
        Assert.False((bool)kept["truncated"]!);
    }

    [Theory]
    [InlineData("""{"name":"task.nope"}""", TaskEvents.NotFoundCode)]
    [InlineData("""{"name":"task.created","cursor":"abc"}""", (int)McpErrorCode.InvalidParams)]
    [InlineData("""{"name":"task.created","arguments":{"color":"red"}}""", (int)McpErrorCode.InvalidParams)]
    [InlineData("""{"name":"task.created","arguments":{"taskId":5}}""", (int)McpErrorCode.InvalidParams)]
    public async Task InvalidSubscription_IsRefused_InBothModes(string parameters, int code)
    {
        await using var client = await ConnectAsync("events-invalid");
        foreach (var method in (string[])[TaskEvents.PollMethod, TaskEvents.StreamMethod])
        {
            var error = await Assert.ThrowsAsync<McpProtocolException>(
                () => SendAsync(client, method, JsonNode.Parse(parameters)!.AsObject()).WaitAsync(Timeout));
            Assert.Equal(code, (int)error.ErrorCode);
        }
    }

    [Fact]
    public async Task Stream_PushesAnEvent_ThenHeartbeats_ThenResumesFromItsCursor()
    {
        const string workspace = "events-stream";
        await using var client = await ConnectAsync(workspace);
        var messages = Channel.CreateUnbounded<JsonRpcNotification>();
        await using var onActive = Collect(client, TaskEvents.ActiveNotification, messages);
        await using var onEvent = Collect(client, TaskEvents.EventNotification, messages);
        await using var onHeartbeat = Collect(client, TaskEvents.HeartbeatNotification, messages);

        var created = await Tasks.CreateTaskAsync(workspace, "Needs an answer", "Desc");
        string? cursor;
        using (var stop = new CancellationTokenSource())
        {
            var stream = SendAsync(client, TaskEvents.StreamMethod, new JsonObject { ["name"] = "task.review.submitted", ["heartbeatMs"] = 1000 }, stop.Token);
            var active = await NextAsync(messages);
            Assert.Equal(TaskEvents.ActiveNotification, active.Method);
            Assert.Equal(1000, (int)active.Params!["heartbeatMs"]!);
            Assert.NotNull(active.Params["_meta"]![MetaKeys.SubscriptionId]);

            var claim = await Tasks.ClaimTaskAsync(new ClaimTaskRequest(workspace, created.TaskId, "agent"));
            await Tasks.SubmitForReviewAsync(new SubmitReviewRequest(workspace, created.TaskId, claim.LeaseToken!, "Done"));

            var pushed = await NextAsync(messages, skip: TaskEvents.HeartbeatNotification);
            Assert.Equal(TaskEvents.EventNotification, pushed.Method);
            Assert.Equal(created.TaskId, (string?)pushed.Params!["data"]!["taskId"]);
            cursor = (string?)pushed.Params["cursor"];

            var heartbeat = await NextAsync(messages);
            Assert.Equal(TaskEvents.HeartbeatNotification, heartbeat.Method);
            Assert.Equal(cursor, (string?)heartbeat.Params!["cursor"]);

            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream);
        }

        while (messages.Reader.TryRead(out _))
        {
        }

        // The review was decided while nobody listened.
        await Tasks.ReviewTaskAsync(workspace, created.TaskId, "ui", accept: true);
        using var stopAgain = new CancellationTokenSource();
        var resumed = SendAsync(client, TaskEvents.StreamMethod, new JsonObject { ["name"] = "task.review.accepted", ["cursor"] = cursor }, stopAgain.Token);
        // The SDK client runs notification handlers concurrently, so "active" and the event can arrive in either order.
        var missed = await NextAsync(messages, skip: TaskEvents.ActiveNotification);
        Assert.Equal("task.review.accepted", (string?)missed.Params!["name"]);
        await stopAgain.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resumed);
    }

    private static Task<JsonObject> PollAsync(McpClient client, string? cursor, JsonObject? arguments = null, int? maxEvents = null, long? maxAgeMs = null) =>
        SendAsync(client, TaskEvents.PollMethod, new JsonObject
        {
            ["name"] = "task.created",
            ["arguments"] = arguments?.DeepClone(),
            ["cursor"] = cursor,
            ["maxEvents"] = maxEvents,
            ["maxAgeMs"] = maxAgeMs,
        });

    private static async Task<JsonObject> SendAsync(McpClient client, string method, JsonObject parameters, CancellationToken cancellationToken = default)
    {
        var request = new JsonRpcRequest
        {
            Method = method,
            Params = parameters,
            // Sent as the Mcp-Name header, which the extension requires on poll and stream.
            Context = new JsonRpcMessageContext { RoutingName = (string?)parameters["name"] },
        };
        var response = await client.SendRequestAsync(request, cancellationToken);
        return response.Result!.AsObject();
    }

    private static IAsyncDisposable Collect(McpClient client, string method, Channel<JsonRpcNotification> messages) =>
        client.RegisterNotificationHandler(method, (notification, token) => messages.Writer.WriteAsync(notification, token));

    private static async Task<JsonRpcNotification> NextAsync(Channel<JsonRpcNotification> messages, string? skip = null)
    {
        while (true)
        {
            var next = await messages.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            if (next.Method != skip)
            {
                return next;
            }
        }
    }

    private async Task<McpClient> ConnectAsync(string workspace)
    {
        var store = factory.Services.GetRequiredService<WorkspaceStore>();
        if (await store.GetWorkspaceAsync(workspace) is null)
        {
            await store.CreateWorkspaceAsync(workspace, workspace, rootPath: null);
        }

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(factory.Server.BaseAddress, $"workspaces/{workspace}/mcp") },
            factory.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions());
    }
}
