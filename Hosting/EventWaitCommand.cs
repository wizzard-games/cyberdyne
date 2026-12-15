using System.Net;
using System.Text;
using System.Text.Json;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

/// <summary>
/// <c>cyberdyne wait</c> (one-shot blocking wait for matching workspace events) and
/// <c>cyberdyne watch</c> (continuous NDJSON stream over SSE with automatic reconnect).
/// </summary>
public static class EventWaitCommand
{
    public const int ExitMatched = 0;
    public const int ExitError = 1;
    public const int ExitTimedOut = 2;

    public const string WaitUsage =
        "Usage: cyberdyne wait [--event <pattern>...] [--task <taskId>] [--state <state>] [--agent-key <key>] [--exclude-actor <actor>] [--after <cursor>] [--workspace <key>] [--base-url <url>] [--timeout <seconds>]";

    public const string WatchUsage =
        "Usage: cyberdyne watch [--event <pattern>...] [--task <taskId>] [--state <state>] [--agent-key <key>] [--exclude-actor <actor>] [--after <cursor>] [--workspace <key>] [--base-url <url>]";

    public static bool IsWaitCommand(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], "wait", StringComparison.OrdinalIgnoreCase);

    public static bool IsWatchCommand(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], "watch", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunWaitAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        EventWaitOptions options;
        TaskWaitTarget target;
        try
        {
            options = EventWaitOptions.Parse(args);
            target = TaskWaitCommand.ResolveTarget(
                options.WorkspaceKey,
                options.BaseUrl,
                currentDirectory,
                Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message);
            await error.WriteLineAsync(WaitUsage);
            return ExitError;
        }

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(TaskLeaseStore.DefaultWaitSeconds + 30);

        var cursor = options.AfterCursor;
        var deadline = options.TimeoutSeconds is int limit ? DateTimeOffset.UtcNow.AddSeconds(limit) : (DateTimeOffset?)null;

        while (true)
        {
            var pollSeconds = TaskLeaseStore.DefaultWaitSeconds;
            if (deadline is DateTimeOffset end)
            {
                pollSeconds = (int)Math.Clamp(Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds), 1, pollSeconds);
            }

            var url = BuildEventsUrl(target.BaseUri, WorkspaceHttpEndpoints.WorkspaceEventsWaitPath, target.WorkspaceKey, options, cursor, pollSeconds);
            string body;
            try
            {
                using var response = await client.GetAsync(url, cancellationToken);
                body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    await error.WriteLineAsync($"Workspace '{target.WorkspaceKey}' was not found.");
                    return ExitError;
                }

                if (!response.IsSuccessStatusCode)
                {
                    await error.WriteLineAsync($"Cyberdyne returned {(int)response.StatusCode}: {body}");
                    return ExitError;
                }
            }
            catch (HttpRequestException exception)
            {
                await error.WriteLineAsync($"Cannot reach Cyberdyne at {target.BaseUri}: {exception.Message}. Is the Cyberdyne app running?");
                return ExitError;
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("cursor", out var cursorProp) && cursorProp.TryGetInt64(out var nextCursor))
            {
                cursor = nextCursor;
            }

            var matched = root.TryGetProperty("matched", out var matchedProp) && matchedProp.GetBoolean();
            if (matched || (deadline is DateTimeOffset due && DateTimeOffset.UtcNow >= due))
            {
                await output.WriteLineAsync(body);
                return matched ? ExitMatched : ExitTimedOut;
            }
        }
    }

    public static async Task<int> RunWatchAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        EventWaitOptions options;
        TaskWaitTarget target;
        try
        {
            options = EventWaitOptions.Parse(args);
            target = TaskWaitCommand.ResolveTarget(
                options.WorkspaceKey,
                options.BaseUrl,
                currentDirectory,
                Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message);
            await error.WriteLineAsync(WatchUsage);
            return ExitError;
        }

        await StreamEventsAsync(
            target,
            options,
            async (ev, ct) =>
            {
                var line = JsonSerializer.Serialize(ev, CyberdyneJson.Compact);
                await output.WriteLineAsync(line.AsMemory(), ct);
                await output.FlushAsync(ct);
            },
            error,
            handler,
            cancellationToken);

        return ExitMatched;
    }

    /// <summary>
    /// Streams <see cref="WorkspaceEvent"/> items from Cyberdyne's SSE endpoint with automatic
    /// cursor tracking and exponential backoff on transient disconnects.
    /// </summary>
    public static async Task StreamEventsAsync(
        TaskWaitTarget target,
        EventWaitOptions options,
        Func<WorkspaceEvent, CancellationToken, Task> onEvent,
        TextWriter error,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default,
        TimeSpan? initialReconnectDelay = null,
        int? maxReconnectAttempts = null)
    {
        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = Timeout.InfiniteTimeSpan;

        var cursor = options.AfterCursor;
        var reconnectDelay = initialReconnectDelay ?? TimeSpan.FromSeconds(1);
        var maxDelay = TimeSpan.FromSeconds(15);
        var attempts = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var url = BuildEventsUrl(target.BaseUri, WorkspaceHttpEndpoints.WorkspaceEventsStreamPath, target.WorkspaceKey, options, cursor, timeoutSeconds: null);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.ParseAdd("text/event-stream");
                if (cursor is long lastId)
                {
                    request.Headers.TryAddWithoutValidation("Last-Event-ID", lastId.ToString());
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    await error.WriteLineAsync($"Cyberdyne returned {(int)response.StatusCode}: {body}");
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return;
                    }
                }
                else
                {
                    reconnectDelay = initialReconnectDelay ?? TimeSpan.FromSeconds(1);
                    attempts = 0;

                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    var dataLines = new List<string>();
                    string? eventId = null;

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(cancellationToken);
                        if (line is null)
                        {
                            break;
                        }

                        if (line.Length == 0)
                        {
                            if (dataLines.Count > 0)
                            {
                                var payload = string.Join('\n', dataLines);
                                dataLines.Clear();
                                var ev = JsonSerializer.Deserialize<WorkspaceEvent>(payload, CyberdyneJson.Compact);
                                if (ev is not null)
                                {
                                    await onEvent(ev, cancellationToken);
                                    cursor = Math.Max(cursor ?? 0, ev.Cursor);
                                }
                                else if (long.TryParse(eventId, out var parsedId))
                                {
                                    cursor = Math.Max(cursor ?? 0, parsedId);
                                }
                            }

                            eventId = null;
                            continue;
                        }

                        if (line.StartsWith(':'))
                        {
                            // Comment / keepalive; capture initial cursor if sent by server.
                            const string connectedPrefix = ": connected cursor=";
                            if (cursor is null
                                && line.StartsWith(connectedPrefix, StringComparison.Ordinal)
                                && long.TryParse(line[connectedPrefix.Length..].Trim(), out var connectedCursor))
                            {
                                cursor = connectedCursor;
                            }

                            continue;
                        }

                        if (line.StartsWith("id:", StringComparison.Ordinal))
                        {
                            eventId = line[3..].Trim();
                        }
                        else if (line.StartsWith("data:", StringComparison.Ordinal))
                        {
                            var value = line[5..];
                            if (value.StartsWith(' '))
                            {
                                value = value[1..];
                            }

                            dataLines.Add(value);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                await error.WriteLineAsync($"Cyberdyne stream disconnected ({exception.Message}); reconnecting...");
            }

            attempts++;
            if (maxReconnectAttempts is int max && attempts >= max)
            {
                return;
            }

            try
            {
                await Task.Delay(reconnectDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            reconnectDelay = TimeSpan.FromMilliseconds(Math.Min(reconnectDelay.TotalMilliseconds * 2, maxDelay.TotalMilliseconds));
        }
    }

    public static Uri BuildEventsUrl(
        Uri baseUri,
        string pathTemplate,
        string workspaceKey,
        EventWaitOptions options,
        long? cursor,
        int? timeoutSeconds)
    {
        var path = pathTemplate.Replace("{workspaceKey}", Uri.EscapeDataString(workspaceKey), StringComparison.Ordinal);
        var query = new List<string>();

        if (cursor is long after)
        {
            query.Add($"after={after}");
        }

        if (options.EventPatterns.Count > 0)
        {
            query.Add($"events={Uri.EscapeDataString(string.Join(',', options.EventPatterns))}");
        }

        if (!string.IsNullOrWhiteSpace(options.TaskId))
        {
            query.Add($"taskId={Uri.EscapeDataString(options.TaskId)}");
        }

        if (!string.IsNullOrWhiteSpace(options.State))
        {
            query.Add($"state={Uri.EscapeDataString(options.State)}");
        }

        if (!string.IsNullOrWhiteSpace(options.AgentKey))
        {
            query.Add($"agentKey={Uri.EscapeDataString(options.AgentKey)}");
        }

        if (!string.IsNullOrWhiteSpace(options.ExcludeActor))
        {
            query.Add($"excludeActor={Uri.EscapeDataString(options.ExcludeActor)}");
        }

        if (timeoutSeconds is int timeout)
        {
            query.Add($"timeoutSeconds={timeout}");
        }

        var fullPath = query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
        return new Uri(baseUri, fullPath);
    }
}

public sealed record EventWaitOptions(
    IReadOnlyList<string> EventPatterns,
    string? TaskId,
    string? State,
    string? AgentKey,
    string? ExcludeActor,
    long? AfterCursor,
    string? WorkspaceKey,
    string? BaseUrl,
    int? TimeoutSeconds)
{
    public static EventWaitOptions Parse(string[] args)
    {
        var events = new List<string>();
        string? taskId = null;
        string? state = null;
        string? agentKey = null;
        string? excludeActor = null;
        long? afterCursor = null;
        string? workspaceKey = null;
        string? baseUrl = null;
        int? timeoutSeconds = null;

        var start = (EventWaitCommand.IsWaitCommand(args) || EventWaitCommand.IsWatchCommand(args)) ? 1 : 0;
        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--event":
                case "--events":
                    var parsed = WorkspaceEventFilter.ParsePatterns(ValueOf(args, ref i));
                    if (parsed is not null)
                    {
                        events.AddRange(parsed);
                    }
                    break;
                case "--task":
                    taskId = ValueOf(args, ref i);
                    break;
                case "--state":
                    state = ValueOf(args, ref i);
                    break;
                case "--agent-key":
                    agentKey = ValueOf(args, ref i);
                    break;
                case "--exclude-actor":
                    excludeActor = ValueOf(args, ref i);
                    break;
                case "--after":
                    var rawAfter = ValueOf(args, ref i);
                    afterCursor = long.TryParse(rawAfter, out var cursor) && cursor >= 0
                        ? cursor
                        : throw new ArgumentException($"'--after' must be a non-negative integer cursor, not '{rawAfter}'.");
                    break;
                case "--workspace":
                    workspaceKey = ValueOf(args, ref i);
                    break;
                case "--base-url":
                    baseUrl = ValueOf(args, ref i);
                    break;
                case "--timeout":
                    var rawTimeout = ValueOf(args, ref i);
                    timeoutSeconds = int.TryParse(rawTimeout, out var seconds) && seconds > 0
                        ? seconds
                        : throw new ArgumentException($"'--timeout' must be a positive number of seconds, not '{rawTimeout}'.");
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{arg}'.");
            }
        }

        return new EventWaitOptions(
            events.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            taskId,
            state,
            agentKey,
            excludeActor,
            afterCursor,
            workspaceKey,
            baseUrl,
            timeoutSeconds);
    }

    private static string ValueOf(string[] args, ref int i)
    {
        var name = args[i];
        if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
            throw new ArgumentException($"Missing value for '{name}'.");
        }

        return args[++i];
    }
}
