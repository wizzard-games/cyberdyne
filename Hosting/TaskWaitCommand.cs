using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

/// <summary>
/// <c>cyberdyne task wait &lt;taskId&gt;</c>: blocks until no human gate holds the task, for a harness
/// that runs shell commands but has no MCP Tasks support. It long-polls
/// <see cref="WorkspaceHttpEndpoints.TaskWaitPath"/> on the running app, prints the final
/// <see cref="TaskWaitResult"/> as JSON, and exits 0 when settled, 2 on timeout, 1 on error.
/// </summary>
public static partial class TaskWaitCommand
{
    public const int ExitSettled = 0;
    public const int ExitError = 1;
    public const int ExitTimedOut = 2;

    public const string Usage =
        "Usage: cyberdyne task wait <taskId> [--workspace <key>] [--base-url <url>] [--timeout <seconds>]";

    public static bool IsTaskWaitCommand(string[] args) =>
        args.Length >= 2
        && string.Equals(args[0], "task", StringComparison.OrdinalIgnoreCase)
        && string.Equals(args[1], "wait", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        TaskWaitOptions options;
        TaskWaitTarget target;
        try
        {
            options = TaskWaitOptions.Parse(args);
            target = ResolveTarget(options, currentDirectory, Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync(exception.Message);
            await error.WriteLineAsync(Usage);
            return ExitError;
        }

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(TaskLeaseStore.DefaultWaitSeconds + 30);

        var deadline = options.TimeoutSeconds is int limit ? DateTimeOffset.UtcNow.AddSeconds(limit) : (DateTimeOffset?)null;
        while (true)
        {
            var pollSeconds = TaskLeaseStore.DefaultWaitSeconds;
            if (deadline is DateTimeOffset end)
            {
                pollSeconds = (int)Math.Clamp(Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds), 1, pollSeconds);
            }

            var url = new Uri(target.BaseUri, WaitPath(target.WorkspaceKey, options.TaskId, pollSeconds));
            string body;
            try
            {
                using var response = await client.GetAsync(url, cancellationToken);
                body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    await error.WriteLineAsync($"Task '{options.TaskId}' was not found in workspace '{target.WorkspaceKey}'.");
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

            var settled = JsonDocument.Parse(body).RootElement.GetProperty("settled").GetBoolean();
            if (settled || (deadline is DateTimeOffset due && DateTimeOffset.UtcNow >= due))
            {
                await output.WriteLineAsync(body);
                return settled ? ExitSettled : ExitTimedOut;
            }
        }
    }

    private static string WaitPath(string workspaceKey, string taskId, int timeoutSeconds) =>
        WorkspaceHttpEndpoints.TaskWaitPath
            .Replace("{workspaceKey}", Uri.EscapeDataString(workspaceKey), StringComparison.Ordinal)
            .Replace("{taskId}", Uri.EscapeDataString(taskId), StringComparison.Ordinal)
        + $"?timeoutSeconds={timeoutSeconds}";

    /// <summary>
    /// Takes the workspace key and app URL from the options, then <c>CYBERDYNE_BASE_URL</c>, then the
    /// Cyberdyne URL in the nearest <c>.mcp.json</c> (written by <c>cyberdyne init</c>), then the default.
    /// </summary>
    public static TaskWaitTarget ResolveTarget(TaskWaitOptions options, string currentDirectory, string? baseUrlFromEnvironment) =>
        ResolveTarget(options.WorkspaceKey, options.BaseUrl, currentDirectory, baseUrlFromEnvironment);

    public static TaskWaitTarget ResolveTarget(
        string? workspaceKeyOption,
        string? baseUrlOption,
        string currentDirectory,
        string? baseUrlFromEnvironment)
    {
        var needsConfig = workspaceKeyOption is null || (baseUrlOption is null && baseUrlFromEnvironment is null);
        var fromConfig = needsConfig ? FindMcpEndpoint(currentDirectory) : null;
        var workspaceKey = workspaceKeyOption
            ?? fromConfig?.WorkspaceKey
            ?? throw new ArgumentException("No workspace key: pass --workspace, or run inside a repo whose .mcp.json points at Cyberdyne.");

        var baseUrl = baseUrlOption ?? baseUrlFromEnvironment ?? fromConfig?.Origin;
        var endpoint = new CyberdyneEndpointOptions(baseUrl);
        return new TaskWaitTarget(workspaceKey, endpoint.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl));
    }

    private static (string WorkspaceKey, string Origin)? FindMcpEndpoint(string currentDirectory)
    {
        for (var directory = new DirectoryInfo(currentDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, ".mcp.json");
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("mcpServers", out var servers)
                    && servers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var server in servers.EnumerateObject())
                    {
                        if (server.Value.ValueKind == JsonValueKind.Object
                            && server.Value.TryGetProperty("url", out var url)
                            && url.ValueKind == JsonValueKind.String
                            && WorkspaceMcpUrl().Match(url.GetString()!) is { Success: true } match)
                        {
                            return (Uri.UnescapeDataString(match.Groups["key"].Value), match.Groups["origin"].Value);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A broken or unreadable .mcp.json is not ours to fix; keep looking upward.
            }
        }

        return null;
    }

    [GeneratedRegex(@"^(?<origin>https?://[^/]+)/workspaces/(?<key>[^/]+)/(a/[^/]+/)?mcp/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceMcpUrl();
}

public sealed record TaskWaitTarget(string WorkspaceKey, Uri BaseUri);

public sealed record TaskWaitOptions(string TaskId, string? WorkspaceKey, string? BaseUrl, int? TimeoutSeconds)
{
    public static TaskWaitOptions Parse(string[] args)
    {
        string? taskId = null;
        string? workspaceKey = null;
        string? baseUrl = null;
        int? timeoutSeconds = null;

        var start = TaskWaitCommand.IsTaskWaitCommand(args) ? 2 : 0;
        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--workspace":
                    workspaceKey = ValueOf(args, ref i);
                    break;
                case "--base-url":
                    baseUrl = ValueOf(args, ref i);
                    break;
                case "--timeout":
                    var raw = ValueOf(args, ref i);
                    timeoutSeconds = int.TryParse(raw, out var seconds) && seconds > 0
                        ? seconds
                        : throw new ArgumentException($"'--timeout' must be a positive number of seconds, not '{raw}'.");
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal) || taskId is not null)
                    {
                        throw new ArgumentException($"Unknown argument '{arg}'.");
                    }

                    taskId = arg;
                    break;
            }
        }

        return new TaskWaitOptions(
            taskId ?? throw new ArgumentException("Missing task id."),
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
