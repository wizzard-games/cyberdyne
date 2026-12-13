namespace Cyberdyne.Hosting;

/// <summary>
/// Decides whether an MCP request may proceed, from its <c>Origin</c> header. The MCP Streamable HTTP
/// spec requires a server to validate <c>Origin</c>: <c>AllowedHosts</c> stops DNS rebinding, but a page
/// on any site can still send a request to <c>http://localhost:9003</c> with a loopback <c>Host</c>.
/// Harnesses do not send <c>Origin</c>, so a request without one is allowed; a browser always sends it.
/// </summary>
public static class McpOriginPolicy
{
    public static bool IsAllowed(string? origin, CyberdyneEndpointOptions endpointOptions)
    {
        ArgumentNullException.ThrowIfNull(endpointOptions);

        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        // "null" is the origin of sandboxed frames and file pages: never trusted.
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        if (LoopbackAddresses.IsLoopbackHost(uri.Host))
        {
            return true;
        }

        var configured = endpointOptions.BaseUrl;
        return configured is not null
            && string.Equals(uri.Host, configured.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == configured.Port;
    }
}
