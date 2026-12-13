using System.Globalization;
using System.Text;
using System.Text.Json;
using Cyberdyne.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Cyberdyne.Logging;

public sealed record McpRequestLogEntry(
    DateTimeOffset TimestampUtc,
    string? WorkspaceKey,
    string? AgentKey,
    string HttpMethod,
    string Path,
    string? QueryString,
    string? RpcMethod,
    string? Target,
    string? RpcId,
    int StatusCode,
    double DurationMs,
    IReadOnlyDictionary<string, string>? Headers,
    string? Error);

public sealed record McpDiagnosticsSnapshot(
    DateTimeOffset StartedAtUtc,
    string LogDirectory,
    string CurrentMcpLogFile,
    string CurrentAppLogFile,
    long TotalRequests,
    long ErrorCount,
    int BufferedCount,
    IReadOnlyList<McpRequestLogEntry> Entries);

public sealed record LogTailSnapshot(
    string Kind,
    string FilePath,
    bool Exists,
    int RequestedLines,
    IReadOnlyList<string> Lines);

/// <summary>
/// Captures structured MCP HTTP request diagnostics into an in-memory ring buffer
/// and daily JSONL files (<c>mcp-yyyyMMdd.jsonl</c>) under the Cyberdyne logs directory.
/// </summary>
public sealed class McpDiagnosticsStore
{
    public const int DefaultCapacity = 200;

    private readonly object _gate = new();
    private readonly string _logDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly int _capacity;
    private readonly DateTimeOffset _startedAtUtc;
    private readonly Queue<McpRequestLogEntry> _entries = new();
    private long _totalRequests;
    private long _errorCount;

    public McpDiagnosticsStore(
        CyberdyneStorageOptions storageOptions,
        TimeProvider? timeProvider = null,
        int capacity = DefaultCapacity)
        : this(Path.Combine(storageOptions.DataRoot, "logs"), timeProvider, capacity)
    {
    }

    public McpDiagnosticsStore(
        string logDirectory,
        TimeProvider? timeProvider = null,
        int capacity = DefaultCapacity)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
        {
            throw new ArgumentException("Log directory is required.", nameof(logDirectory));
        }

        _logDirectory = Path.GetFullPath(logDirectory.Trim());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _capacity = Math.Clamp(capacity, 1, 5000);
        _startedAtUtc = _timeProvider.GetUtcNow();
    }

    public string LogDirectory => _logDirectory;

    public string GetMcpLogFilePath(DateTimeOffset? timestamp = null)
    {
        var now = timestamp ?? _timeProvider.GetUtcNow();
        return Path.Combine(_logDirectory, $"mcp-{now:yyyyMMdd}.jsonl");
    }

    public string GetAppLogFilePath(DateTimeOffset? timestamp = null)
    {
        var now = timestamp ?? _timeProvider.GetUtcNow();
        return Path.Combine(_logDirectory, $"cyberdyne-{now:yyyyMMdd}.log");
    }

    public void Record(McpRequestLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var isError = entry.StatusCode >= StatusCodes.Status400BadRequest || !string.IsNullOrWhiteSpace(entry.Error);
        var line = JsonSerializer.Serialize(entry, CyberdyneJson.Compact) + Environment.NewLine;
        var file = GetMcpLogFilePath(entry.TimestampUtc);

        lock (_gate)
        {
            _totalRequests++;
            if (isError)
            {
                _errorCount++;
            }

            _entries.Enqueue(entry);
            while (_entries.Count > _capacity)
            {
                _entries.Dequeue();
            }

            try
            {
                Directory.CreateDirectory(_logDirectory);
                File.AppendAllText(file, line, Encoding.UTF8);
            }
            catch
            {
                // Diagnostics persistence must never break live MCP requests.
            }
        }
    }

    public McpDiagnosticsSnapshot GetSnapshot(
        int limit = 50,
        string? workspaceKey = null,
        string? agentKey = null,
        bool errorsOnly = false)
    {
        var clampedLimit = Math.Clamp(limit, 1, _capacity);
        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            IEnumerable<McpRequestLogEntry> query = _entries.Reverse();

            if (!string.IsNullOrWhiteSpace(workspaceKey))
            {
                query = query.Where(e => string.Equals(e.WorkspaceKey, workspaceKey, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(agentKey))
            {
                query = query.Where(e => string.Equals(e.AgentKey, agentKey, StringComparison.OrdinalIgnoreCase));
            }

            if (errorsOnly)
            {
                query = query.Where(e => e.StatusCode >= StatusCodes.Status400BadRequest || !string.IsNullOrWhiteSpace(e.Error));
            }

            var filtered = query.Take(clampedLimit).ToArray();
            return new McpDiagnosticsSnapshot(
                _startedAtUtc,
                _logDirectory,
                GetMcpLogFilePath(now),
                GetAppLogFilePath(now),
                _totalRequests,
                _errorCount,
                _entries.Count,
                filtered);
        }
    }

    public LogTailSnapshot ReadLogTail(string? kind = "mcp", int lines = 100)
    {
        var normalizedKind = string.Equals(kind, "app", StringComparison.OrdinalIgnoreCase) ? "app" : "mcp";
        var requested = Math.Clamp(lines, 1, 500);
        var filePath = normalizedKind == "app" ? GetAppLogFilePath() : GetMcpLogFilePath();

        if (!File.Exists(filePath))
        {
            return new LogTailSnapshot(normalizedKind, filePath, Exists: false, requested, Array.Empty<string>());
        }

        var buffer = new Queue<string>(requested);
        using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line)
            {
                if (buffer.Count == requested)
                {
                    buffer.Dequeue();
                }

                buffer.Enqueue(line);
            }
        }

        return new LogTailSnapshot(normalizedKind, filePath, Exists: true, requested, buffer.ToArray());
    }
}

/// <summary>
/// Inspects MCP HTTP requests (JSON-RPC envelope, safe headers, timing, status)
/// and records them to <see cref="McpDiagnosticsStore"/> and <see cref="ILogger"/>.
/// </summary>
public static class McpDiagnosticsMiddleware
{
    private const long MaxInspectableBodyBytes = 256 * 1024;
    private const int MaxHeaderValueLength = 512;

    private static readonly HashSet<string> AllowedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent",
        "Accept",
        "Content-Type",
        "Origin",
        "Mcp-Protocol-Version",
        "Mcp-Session-Id",
        "Mcp-Method",
        "Mcp-Name",
        "X-Request-Id",
        "Traceparent"
    };

    // Routing also matches "/mcp/", which must not skip the Origin check.
    public static bool IsMcpPath(PathString path) =>
        path.Value?.TrimEnd('/').EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) == true;

    public static async Task InvokeAsync(
        HttpContext context,
        RequestDelegate next,
        McpDiagnosticsStore diagnostics,
        TimeProvider timeProvider,
        ILogger logger)
    {
        var startedAt = timeProvider.GetUtcNow();
        var startedTimestamp = timeProvider.GetTimestamp();
        var headers = ExtractSafeHeaders(context.Request.Headers);
        var rpc = await TryInspectJsonRpcAsync(context.Request, context.RequestAborted);
        string? error = null;

        try
        {
            await next(context);
        }
        catch (Exception exception)
        {
            error = $"{exception.GetType().Name}: {exception.Message}";
            throw;
        }
        finally
        {
            var durationMs = Math.Round(timeProvider.GetElapsedTime(startedTimestamp).TotalMilliseconds, 2);
            var statusCode = error is not null && context.Response.StatusCode < StatusCodes.Status500InternalServerError
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;

            var (workspaceKey, agentKey) = ResolveRouteIdentity(context);
            var queryString = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : null;

            var entry = new McpRequestLogEntry(
                TimestampUtc: startedAt,
                WorkspaceKey: workspaceKey,
                AgentKey: agentKey,
                HttpMethod: context.Request.Method,
                Path: context.Request.Path.Value ?? string.Empty,
                QueryString: queryString,
                RpcMethod: rpc.Method,
                Target: rpc.Target,
                RpcId: rpc.Id,
                StatusCode: statusCode,
                DurationMs: durationMs,
                Headers: headers.Count > 0 ? headers : null,
                Error: error);

            diagnostics.Record(entry);

            var level = statusCode >= StatusCodes.Status500InternalServerError || error is not null
                ? LogLevel.Error
                : statusCode >= StatusCodes.Status400BadRequest
                    ? LogLevel.Warning
                    : LogLevel.Information;

            logger.Log(
                level,
                "MCP {HttpMethod} {Path} workspace={WorkspaceKey} agent={AgentKey} rpc={RpcMethod} target={Target} status={StatusCode} durationMs={DurationMs}",
                entry.HttpMethod,
                entry.Path,
                entry.WorkspaceKey ?? "-",
                entry.AgentKey ?? "-",
                entry.RpcMethod ?? "-",
                entry.Target ?? "-",
                entry.StatusCode,
                entry.DurationMs.ToString("0.##", CultureInfo.InvariantCulture));
        }
    }

    public static IReadOnlyDictionary<string, string> ExtractSafeHeaders(IHeaderDictionary headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in headers)
        {
            if (!AllowedHeaders.Contains(pair.Key)
                && !pair.Key.StartsWith("X-Cyberdyne-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = pair.Value.ToString();
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            result[pair.Key] = value.Length > MaxHeaderValueLength
                ? value[..MaxHeaderValueLength] + "..."
                : value;
        }

        return result;
    }

    public static (string? Method, string? Target, string? Id) ParseJsonRpcEnvelope(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return (null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                return ("batch", $"{root.GetArrayLength()} requests", null);
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            string? method = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String
                ? methodProp.GetString()
                : null;

            string? id = root.TryGetProperty("id", out var idProp)
                ? idProp.ValueKind switch
                {
                    JsonValueKind.String => idProp.GetString(),
                    JsonValueKind.Number => idProp.GetRawText(),
                    _ => null
                }
                : null;

            string? target = null;
            if (root.TryGetProperty("params", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Object)
            {
                if (paramsProp.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    target = nameProp.GetString();
                }
                else if (paramsProp.TryGetProperty("uri", out var uriProp) && uriProp.ValueKind == JsonValueKind.String)
                {
                    target = uriProp.GetString();
                }
            }

            return (method, target, id);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static async Task<(string? Method, string? Target, string? Id)> TryInspectJsonRpcAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return (null, null, null);
        }

        if (request.ContentLength is > MaxInspectableBodyBytes)
        {
            return (null, null, null);
        }

        request.EnableBuffering();
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            long totalRead = 0;

            while (true)
            {
                var read = await request.Body.ReadAsync(chunk, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxInspectableBodyBytes)
                {
                    return (null, null, null);
                }

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0)
            {
                return (null, null, null);
            }

            return ParseJsonRpcEnvelope(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        }
        finally
        {
            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }
        }
    }

    private static (string? WorkspaceKey, string? AgentKey) ResolveRouteIdentity(HttpContext context)
    {
        var workspaceKey = context.Request.RouteValues["workspaceKey"]?.ToString();
        var agentKey = context.Request.RouteValues["agent"]?.ToString();

        if (!string.IsNullOrWhiteSpace(workspaceKey))
        {
            return (workspaceKey, string.IsNullOrWhiteSpace(agentKey) ? null : agentKey);
        }

        // Fallback for unmatched routes: /workspaces/{workspaceKey}/mcp or /workspaces/{workspaceKey}/a/{agent}/mcp
        var segments = (context.Request.Path.Value ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 3 && string.Equals(segments[0], "workspaces", StringComparison.OrdinalIgnoreCase))
        {
            workspaceKey = segments[1];
            if (segments.Length >= 5 && string.Equals(segments[2], "a", StringComparison.OrdinalIgnoreCase))
            {
                agentKey = segments[3];
            }
        }

        return (
            string.IsNullOrWhiteSpace(workspaceKey) ? null : workspaceKey,
            string.IsNullOrWhiteSpace(agentKey) ? null : agentKey);
    }
}
