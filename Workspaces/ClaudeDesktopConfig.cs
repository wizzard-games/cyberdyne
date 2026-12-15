using System.Text.Json.Nodes;

namespace Cyberdyne.Workspaces;

/// <summary>
/// Adds a Workspace's MCP endpoint to Claude Desktop's own config file. Claude refuses the actions of an
/// MCP App widget when the server comes from a repo's <c>.mcp.json</c>, and runs them when it comes from here.
/// </summary>
public static class ClaudeDesktopConfig
{
    private const string FileName = "claude_desktop_config.json";

    // This file only starts commands, and Cyberdyne has no stdio transport. The version is pinned because
    // npx otherwise runs the newest release each time Claude starts.
    private const string StdioBridge = "mcp-remote@0.18.3";

    /// <summary>
    /// Finds the config that Claude Desktop uses, or null. The Windows Store app keeps its own copy under
    /// <c>Claude-Data</c>, so a machine can hold an old one too. The app rewrites its file, so the newest is live.
    /// </summary>
    public static string? Find(string? appData = null, string? localAppData = null)
    {
        appData ??= Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var storeRoot = Path.Combine(localAppData, "Claude-Data");
        var directories = Directory.Exists(storeRoot) ? Directory.GetDirectories(storeRoot) : [];
        return directories
            .Append(Path.Combine(appData, "Claude"))
            .Select(directory => Path.Combine(directory, FileName))
            .Where(File.Exists)
            .MaxBy(File.GetLastWriteTimeUtc);
    }

    /// <summary>The name of the server that already points at <paramref name="endpointUrl"/>, or null.</summary>
    public static async Task<string?> FindServerAsync(string path, string endpointUrl)
    {
        var (_, servers) = await ReadAsync(path);
        return servers
            .FirstOrDefault(server => server.Value?["args"] is JsonArray args
                && args.Any(arg => string.Equals(arg?.ToString(), endpointUrl, StringComparison.OrdinalIgnoreCase)))
            .Key;
    }

    /// <summary>Adds the server and returns its name. Every other setting in the file stays as it was.</summary>
    public static async Task<string> AddServerAsync(string path, string workspaceKey, string endpointUrl)
    {
        var (root, servers) = await ReadAsync(path);

        // Not plain "cyberdyne": the file serves every Workspace on this machine, and the widget
        // does not load when a server in the repo's .mcp.json has the same name.
        var name = $"cyberdyne-{workspaceKey}";
        servers[name] = new JsonObject
        {
            ["command"] = "npx",
            // The bridge refuses http://*.localhost without --allow-http.
            ["args"] = new JsonArray("-y", StdioBridge, endpointUrl, "--allow-http")
        };
        root["mcpServers"] = servers;
        await McpConfigInstaller.WriteObjectAsync(path, root, CancellationToken.None);
        return name;
    }

    // Strict: this file holds the user's other Claude settings, so one we cannot read is never replaced.
    private static async Task<(JsonObject Root, JsonObject Servers)> ReadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        if (await JsonNode.ParseAsync(stream) is JsonObject root)
        {
            switch (root["mcpServers"])
            {
                case null: return (root, new JsonObject());
                case JsonObject servers: return (root, servers);
            }
        }

        throw new InvalidOperationException($"'{path}' does not have the expected format.");
    }
}
