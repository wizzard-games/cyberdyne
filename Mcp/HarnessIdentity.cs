using Cyberdyne.Storage;

namespace Cyberdyne.Mcp;

/// <summary>
/// Names the Harness behind an MCP call from what its client sends, so an agent does not have to say.
/// This is a label for people to read, not authentication: any client can send any name.
/// </summary>
public static class HarnessIdentity
{
    // Codex and older clients send no clientInfo with a stateless call, so the User-Agent has to do.
    // It often names only an HTTP library (undici, Go-http-client, curl), so accept known Harnesses only.
    private static readonly HashSet<string> KnownUserAgents = ["claude-code", "codex", "antigravity"];

    /// <param name="clientName">The MCP <c>clientInfo.name</c>, sent with each call from protocol 2026-07-28.</param>
    /// <param name="userAgent">The HTTP <c>User-Agent</c> header.</param>
    public static string? Detect(string? clientName, string? userAgent)
    {
        if (NormalizeName(clientName) is { } fromClient)
        {
            return fromClient;
        }

        var fromUserAgent = NormalizeName(userAgent?.Split('/')[0]);
        return fromUserAgent is not null && KnownUserAgents.Contains(fromUserAgent) ? fromUserAgent : null;
    }

    /// <summary>The default actor id: <c>harness:worktree-folder</c>, or the Harness alone without a worktree.</summary>
    public static string? DefaultActorId(string? harness, string? worktreePath)
    {
        var folder = worktreePath?.Trim().TrimEnd('/', '\\').Split('/', '\\')[^1];
        return harness is null || string.IsNullOrEmpty(folder) ? harness : $"{harness}:{folder}";
    }

    /// <summary>The key form of a Harness name: <c>Claude Code</c> becomes <c>claude-code</c>, <c>codex-mcp-client</c> becomes <c>codex</c>.</summary>
    public static string? NormalizeName(string? name)
    {
        // A bridge adds itself: "claude-ai (via mcp-remote 0.1.37)".
        var key = WorkspaceKeys.Slugify((name ?? "").Split(" (")[0]);
        foreach (var suffix in (string[])["-mcp-client", "-client"])
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal))
            {
                key = key[..^suffix.Length];
                break;
            }
        }

        return key.Length == 0 ? null : key;
    }
}
