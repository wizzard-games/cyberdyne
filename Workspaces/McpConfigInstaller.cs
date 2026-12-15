using System.Text;
using System.Text.Json.Nodes;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;

namespace Cyberdyne.Workspaces;

/// <summary>
/// Writes project-local MCP server configuration files (no lifecycle hooks) for supported harnesses:
/// Claude Code (<c>.mcp.json</c>), Codex (<c>.codex/config.toml</c>), and Antigravity (<c>.agents/mcp_config.json</c>).
/// Every config points the harness at the workspace's Streamable HTTP MCP endpoint.
/// </summary>
public sealed class McpConfigInstaller(
    WorkspaceStore store,
    string? defaultBaseUrl = null,
    Func<string, string?>? getEnvironmentVariable = null)
{
    public static string NormalizeHarnessType(string type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);

        var normalized = type.Trim().ToLowerInvariant();
        if (normalized is not ("codex" or "claude" or "antigravity" or "all"))
        {
            throw new InvalidOperationException("Harness type must be codex, claude, antigravity, or all.");
        }

        return normalized;
    }

    public async Task<McpConfigInstallResult> InstallAsync(
        string type,
        string? workspaceKey,
        string projectDirectory,
        string? baseUrl = null,
        CancellationToken cancellationToken = default,
        bool ensureOnboardingProfile = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);

        var normalizedType = NormalizeHarnessType(type);
        var workspace = await ResolveWorkspaceAsync(workspaceKey, projectDirectory, cancellationToken);
        var profilePath = ensureOnboardingProfile
            ? await WorkspaceOnboardingProfile.EnsureAsync(workspace, cancellationToken)
            : null;
        var endpointUrl = ResolveEndpointUrl(workspace.Key, baseUrl);
        var written = new List<string>();
        var messages = new List<string>();

        if (normalizedType is "all" or "codex")
        {
            var configFile = Path.Combine(projectDirectory, ".codex", "config.toml");
            await EnsureCodexMcpServerAsync(configFile, endpointUrl, cancellationToken);
            written.Add(configFile);
        }

        if (normalizedType is "all" or "claude")
        {
            var mcpFile = Path.Combine(projectDirectory, ".mcp.json");
            var mcpRoot = await ReadObjectAsync(mcpFile, cancellationToken);
            var servers = GetObject(mcpRoot, "mcpServers");
            servers["cyberdyne"] = BuildClaudeHttpMcpServerObject(endpointUrl);
            await WriteObjectAsync(mcpFile, mcpRoot, cancellationToken);
            written.Add(mcpFile);
        }

        if (normalizedType is "all" or "antigravity")
        {
            var mcpFile = Path.Combine(projectDirectory, ".agents", "mcp_config.json");
            var mcpRoot = await ReadObjectAsync(mcpFile, cancellationToken);
            var servers = GetObject(mcpRoot, "mcpServers");
            servers["cyberdyne"] = BuildAntigravityHttpMcpServerObject(endpointUrl);
            await WriteObjectAsync(mcpFile, mcpRoot, cancellationToken);
            written.Add(mcpFile);
        }

        if (profilePath is not null)
        {
            written.Add(profilePath);
        }

        return new McpConfigInstallResult(
            workspace.Key,
            written.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            messages,
            endpointUrl);
    }

    private async Task<WorkspaceRecord> ResolveWorkspaceAsync(
        string? workspaceKey,
        string projectDirectory,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(workspaceKey))
        {
            var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
            return workspace ?? throw new InvalidOperationException($"Workspace '{workspaceKey}' was not found.");
        }

        var current = Path.GetFullPath(projectDirectory);
        var mainRepoRoot = GitWorktreeResolver.Resolve(current)?.MainRepoRoot;
        var matches = (await store.ListWorkspacesAsync(cancellationToken))
            .Where(workspace => WorkspaceKnowledgeRoots.IsWithinRoot(workspace.RootPath, current, allowEqual: true)
                || (mainRepoRoot is not null && WorkspaceKnowledgeRoots.IsWithinRoot(workspace.RootPath, mainRepoRoot, allowEqual: true)))
            .ToArray();

        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException("Could not infer a Cyberdyne workspace from the current directory. Pass --workspace <key>."),
            _ => throw new InvalidOperationException($"Multiple Cyberdyne workspaces match the current directory: {string.Join(", ", matches.Select(workspace => workspace.Key))}. Pass --workspace <key>.")
        };
    }

    private string ResolveEndpointUrl(string workspaceKey, string? baseUrl)
    {
        var resolvedBaseUrl = !string.IsNullOrWhiteSpace(baseUrl)
            ? baseUrl
            : !string.IsNullOrWhiteSpace(defaultBaseUrl)
                ? defaultBaseUrl
                : (getEnvironmentVariable ?? Environment.GetEnvironmentVariable)("CYBERDYNE_BASE_URL");
        var endpointOptions = new CyberdyneEndpointOptions(resolvedBaseUrl);
        return endpointOptions.GetWorkspaceMcpEndpoint(workspaceKey, CyberdyneEndpointOptions.DefaultBaseUrl);
    }

    private static JsonObject BuildClaudeHttpMcpServerObject(string endpointUrl) =>
        new()
        {
            ["type"] = "http",
            ["url"] = endpointUrl
        };

    private static JsonObject BuildAntigravityHttpMcpServerObject(string endpointUrl) =>
        new()
        {
            ["serverUrl"] = endpointUrl
        };

    private static async Task EnsureCodexMcpServerAsync(
        string configFile,
        string endpointUrl,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
        var existing = File.Exists(configFile)
            ? await File.ReadAllTextAsync(configFile, cancellationToken)
            : string.Empty;
        var urlLine = $"url = {TomlString(endpointUrl)}";

        if (existing.Contains("[mcp_servers.cyberdyne]", StringComparison.Ordinal))
        {
            var updated = UpsertCodexSectionUrl(existing, urlLine);
            await File.WriteAllTextAsync(configFile, updated, cancellationToken);
            return;
        }

        var builder = new StringBuilder(existing);
        if (existing.Length > 0 && !existing.EndsWith('\n'))
        {
            builder.Append('\n');
        }

        if (existing.Length > 0)
        {
            builder.Append('\n');
        }

        builder.Append(BuildCodexHttpMcpToml(endpointUrl));
        await File.WriteAllTextAsync(configFile, builder.ToString(), cancellationToken);
    }

    private static string UpsertCodexSectionUrl(string existing, string urlLine)
    {
        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var endsWithNewline = existing.EndsWith('\n');
        var lines = existing
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n')
            .ToList();
        if (endsWithNewline && lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var headerIndex = lines.FindIndex(line => string.Equals(line.Trim(), "[mcp_servers.cyberdyne]", StringComparison.Ordinal));
        if (headerIndex < 0)
        {
            return existing;
        }

        var sectionEnd = lines.Count;
        var urlIndex = -1;
        for (var index = headerIndex + 1; index < lines.Count; index++)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.StartsWith('['))
            {
                sectionEnd = index;
                break;
            }

            if (IsTomlUrlAssignment(trimmed))
            {
                urlIndex = index;
                break;
            }
        }

        if (urlIndex >= 0)
        {
            lines[urlIndex] = urlLine;
        }
        else
        {
            lines.Insert(Math.Min(headerIndex + 1, sectionEnd), urlLine);
        }

        return string.Join(newline, lines) + (endsWithNewline ? newline : "");
    }

    private static bool IsTomlUrlAssignment(string trimmedLine)
    {
        if (!trimmedLine.StartsWith("url", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = trimmedLine[3..].TrimStart();
        return rest.StartsWith('=');
    }

    private static string BuildCodexHttpMcpToml(string endpointUrl)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[mcp_servers.cyberdyne]");
        builder.AppendLine($"url = {TomlString(endpointUrl)}");
        return builder.ToString();
    }

    private static string TomlString(string value) =>
        value.Contains('\'', StringComparison.Ordinal)
            ? "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : $"'{value}'";

    private static JsonObject GetObject(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static async Task<JsonObject> ReadObjectAsync(string file, CancellationToken cancellationToken)
    {
        if (!File.Exists(file))
        {
            return new JsonObject();
        }

        await using var stream = File.OpenRead(file);
        var node = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken);
        return node as JsonObject ?? new JsonObject();
    }

    internal static async Task WriteObjectAsync(string file, JsonObject root, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tempFile = Path.Combine(Path.GetDirectoryName(file)!, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(
            tempFile,
            root.ToJsonString(CyberdyneJson.Indented),
            cancellationToken);
        File.Move(tempFile, file, overwrite: true);
    }
}

public sealed record McpConfigInstallResult(
    string WorkspaceKey,
    IReadOnlyList<string> WrittenFiles,
    IReadOnlyList<string> Messages,
    string EndpointUrl);
