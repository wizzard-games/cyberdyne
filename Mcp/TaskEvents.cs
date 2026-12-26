using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

// McpServerOptions.RequestHandlers is the SDK's experimental hook for extension methods.
#pragma warning disable MCPEXP002

namespace Cyberdyne.Mcp;

/// <summary>
/// Serves Task events over the MCP Events extension (<c>io.modelcontextprotocol/events</c>, SEP-3415, beta), so a
/// client can wake an idle agent when a Task is created, reviewed or answered. Supports the poll
/// (<c>events/poll</c>) and push (<c>events/stream</c>) modes. Webhook mode needs an authenticated caller, which
/// Cyberdyne does not have.
/// <para>
/// The C# SDK has no Events package yet (modelcontextprotocol/csharp-sdk#2038), so the wire shapes are written here.
/// Replace this file when the SDK ships one.
/// </para>
/// </summary>
public static class TaskEvents
{
    public const string ExtensionId = "io.modelcontextprotocol/events";
    public const string ListMethod = "events/list";
    public const string PollMethod = "events/poll";
    public const string StreamMethod = "events/stream";
    public const string ActiveNotification = "notifications/events/active";
    public const string EventNotification = "notifications/events/event";
    public const string HeartbeatNotification = "notifications/events/heartbeat";

    /// <summary>The extension's <c>NotFound</c> error code.</summary>
    public const int NotFoundCode = -32023;

    private const int NextPollMs = 5_000;
    private const int DefaultHeartbeatMs = 30_000;
    private const int MinHeartbeatMs = 1_000;
    private const int MaxHeartbeatMs = 60_000;

    /// <summary>The event types a client can subscribe to. Lease and attachment events stay out: they need no reaction.</summary>
    public static readonly IReadOnlyDictionary<string, string> EventTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [WorkspaceEventTypes.TaskCreated] = "A Task was created. Use it to pick up new work.",
        [WorkspaceEventTypes.TaskReviewSubmitted] = "A Task was submitted for review. Use it to review another session's work.",
        [WorkspaceEventTypes.TaskReviewAccepted] = "A Task's review was approved.",
        [WorkspaceEventTypes.TaskReviewRejected] = "A Task's review asked for changes. Read the feedback with task_get.",
        [WorkspaceEventTypes.TaskAskCreated] = "An agent asked the user a question on a Task.",
        [WorkspaceEventTypes.TaskAskAnswered] = "A question on a Task was answered. Read the answer with task_get.",
        [WorkspaceEventTypes.TaskAskWithdrawn] = "A question on a Task was withdrawn.",
        [WorkspaceEventTypes.TaskCompleted] = "A Task was completed.",
    };

    private const string InputSchema =
        """
        {
          "type": "object",
          "properties": {
            "taskId": { "type": "string", "description": "Only events of this Task." },
            "agentKey": { "type": "string", "description": "Only Tasks that require this agent role." },
            "excludeActor": { "type": "string", "description": "Skip events caused by this actorId. Pass your own to ignore your own actions." }
          },
          "additionalProperties": false
        }
        """;

    private const string PayloadSchema =
        """
        {
          "type": "object",
          "properties": {
            "taskId": { "type": "string" },
            "title": { "type": ["string", "null"], "description": "Text that a user or an agent wrote." },
            "state": { "type": ["string", "null"], "description": "The Task state after the event." },
            "requiredAgentKey": { "type": ["string", "null"] },
            "actorId": { "type": ["string", "null"], "description": "Who caused the event." },
            "resourceUri": { "type": "string", "description": "The Task's MCP resource." }
          },
          "required": ["taskId", "resourceUri"]
        }
        """;

    public static IMcpServerBuilder WithTaskEvents(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.Configure<McpServerOptions>(options =>
        {
            options.Capabilities ??= new ServerCapabilities();
            options.Capabilities.Extensions ??= new Dictionary<string, object>();
            options.Capabilities.Extensions[ExtensionId] = new JsonObject();

            options.RequestHandlers ??= [];
            options.RequestHandlers.Add(new McpServerRequestHandler { Method = ListMethod, Handler = ListAsync });
            options.RequestHandlers.Add(new McpServerRequestHandler { Method = PollMethod, RoutingNameParameter = "name", Handler = PollAsync });
            options.RequestHandlers.Add(new McpServerRequestHandler { Method = StreamMethod, RoutingNameParameter = "name", Handler = StreamAsync });
        });
        return builder;
    }

    private static ValueTask<JsonNode?> ListAsync(RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var events = new JsonArray();
        foreach (var (name, description) in EventTypes)
        {
            events.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["delivery"] = new JsonArray("push", "poll"),
                ["inputSchema"] = JsonNode.Parse(InputSchema),
                ["payloadSchema"] = JsonNode.Parse(PayloadSchema),
            });
        }

        return ValueTask.FromResult<JsonNode?>(new JsonObject { ["resultType"] = "complete", ["events"] = events });
    }

    private static async ValueTask<JsonNode?> PollAsync(RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var maxEvents = ReadInteger(request.Params, "maxEvents") ?? TaskLeaseStore.DefaultEventBatchSize;
        var subscription = await OpenAsync(request, cancellationToken);
        var (events, cursor, hasMore) = await subscription.Tasks.ReadMatchingEventsAsync(
            subscription.WorkspaceKey,
            subscription.Filter,
            subscription.Cursor,
            (int)Math.Clamp(maxEvents, 1, TaskLeaseStore.MaxEventBatchSize),
            cancellationToken);

        return new JsonObject
        {
            ["resultType"] = "complete",
            ["events"] = new JsonArray([.. events.Select(ToOccurrence)]),
            ["cursor"] = FormatCursor(cursor),
            ["truncated"] = subscription.Truncated,
            ["hasMore"] = hasMore,
            ["nextPollMs"] = NextPollMs,
        };
    }

    private static async ValueTask<JsonNode?> StreamAsync(RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var heartbeatMs = Math.Clamp(ReadInteger(request.Params, "heartbeatMs") ?? DefaultHeartbeatMs, MinHeartbeatMs, MaxHeartbeatMs);
        var subscription = await OpenAsync(request, cancellationToken);
        var cursor = subscription.Cursor;

        await NotifyAsync(ActiveNotification, new JsonObject
        {
            ["cursor"] = FormatCursor(cursor),
            ["truncated"] = subscription.Truncated,
            ["heartbeatMs"] = heartbeatMs,
        });

        try
        {
            while (true)
            {
                var batch = await subscription.Tasks.WaitForEventsAsync(
                    subscription.WorkspaceKey,
                    subscription.Filter,
                    cursor,
                    TimeSpan.FromMilliseconds(heartbeatMs),
                    cancellationToken: cancellationToken);
                cursor = batch.Cursor;

                foreach (var ev in batch.Events)
                {
                    var occurrence = ToOccurrence(ev);
                    occurrence["cursor"] = FormatCursor(ev.Cursor);
                    await NotifyAsync(EventNotification, occurrence);
                }

                if (!batch.Matched)
                {
                    await NotifyAsync(HeartbeatNotification, new JsonObject { ["cursor"] = FormatCursor(cursor) });
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client closed the stream. That is the only way a subscription ends.
            return new JsonObject { ["resultType"] = "complete", ["_meta"] = CreateMeta() };
        }

        Task NotifyAsync(string method, JsonObject parameters)
        {
            parameters["_meta"] = CreateMeta();
            return request.Server.SendMessageAsync(
                new JsonRpcNotification { Method = method, Params = parameters },
                cancellationToken);
        }

        JsonObject CreateMeta() => new()
        {
            [MetaKeys.SubscriptionId] = JsonSerializer.SerializeToNode(request.JsonRpcRequest.Id, McpJsonUtilities.DefaultOptions),
        };
    }

    private sealed record Subscription(
        TaskLeaseStore Tasks,
        string WorkspaceKey,
        WorkspaceEventFilter Filter,
        long Cursor,
        bool Truncated);

    /// <summary>Validates the parameters that poll and stream share, and finds where delivery starts.</summary>
    private static async Task<Subscription> OpenAsync(RequestContext<JsonNode?> request, CancellationToken cancellationToken)
    {
        var services = request.Services ?? throw new InvalidOperationException("The MCP request has no services.");
        var tasks = services.GetRequiredService<TaskLeaseStore>();
        var workspaceKey = services.GetRequiredService<McpWorkspaceContext>().GetWorkspaceKey();

        var name = ReadString(request.Params, "name") ?? throw Invalid("'name' is required.");
        if (!EventTypes.ContainsKey(name))
        {
            throw new McpProtocolException($"Event type '{name}' was not found.", (McpErrorCode)NotFoundCode);
        }

        var filter = ReadFilter(name, request.Params?["arguments"]);
        var maxAgeMs = ReadInteger(request.Params, "maxAgeMs");
        if (ReadString(request.Params, "cursor") is not { } rawCursor)
        {
            var latest = await tasks.GetLatestEventCursorAsync(workspaceKey, cancellationToken);
            return new Subscription(tasks, workspaceKey, filter, latest, Truncated: false);
        }

        if (!long.TryParse(rawCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor))
        {
            throw Invalid("'cursor' is not a cursor from this server.");
        }

        var truncated = false;
        if (maxAgeMs is { } age)
        {
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            var oldest = age >= (now - DateTimeOffset.UnixEpoch).TotalMilliseconds
                ? DateTimeOffset.UnixEpoch
                : now.AddMilliseconds(-Math.Max(0, age));
            var floor = await tasks.GetEventCursorBeforeAsync(workspaceKey, oldest, cancellationToken);
            truncated = floor > cursor;
            cursor = Math.Max(cursor, floor);
        }

        return new Subscription(tasks, workspaceKey, filter, cursor, truncated);
    }

    private static WorkspaceEventFilter ReadFilter(string eventName, JsonNode? arguments)
    {
        if (arguments is null)
        {
            return new WorkspaceEventFilter([eventName]);
        }

        if (arguments is not JsonObject values)
        {
            throw Invalid("'arguments' must be an object.");
        }

        var unknown = values.Select(pair => pair.Key).FirstOrDefault(key => key is not ("taskId" or "agentKey" or "excludeActor"));
        if (unknown is not null)
        {
            throw Invalid($"Unknown argument '{unknown}'. Use taskId, agentKey or excludeActor.");
        }

        return new WorkspaceEventFilter(
            [eventName],
            TaskId: ReadString(values, "taskId"),
            AgentKey: ReadString(values, "agentKey"),
            ExcludeActor: ReadString(values, "excludeActor"));
    }

    private static JsonObject ToOccurrence(WorkspaceEvent ev) => new()
    {
        ["eventId"] = FormatCursor(ev.Cursor),
        ["name"] = ev.Type,
        ["timestamp"] = ev.OccurredAt.ToString("O", CultureInfo.InvariantCulture),
        ["data"] = new JsonObject
        {
            ["taskId"] = ev.TaskId,
            ["title"] = ev.TaskTitle,
            ["state"] = ev.ToState,
            ["requiredAgentKey"] = ev.RequiredAgentKey,
            ["actorId"] = ev.ActorId,
            ["resourceUri"] = ev.ResourceUri,
        },
    };

    private static string FormatCursor(long cursor) => cursor.ToString(CultureInfo.InvariantCulture);

    private static string? ReadString(JsonNode? parameters, string key) =>
        (parameters as JsonObject)?[key] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw Invalid($"'{key}' must be a string."),
        };

    private static long? ReadInteger(JsonNode? parameters, string key) =>
        (parameters as JsonObject)?[key] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<long>(out var number) => number,
            _ => throw Invalid($"'{key}' must be an integer."),
        };

    private static McpProtocolException Invalid(string message) => new(message, McpErrorCode.InvalidParams);
}
