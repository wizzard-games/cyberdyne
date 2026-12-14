using ModelContextProtocol;

namespace Cyberdyne.Mcp;

public sealed class McpWorkspaceContext(IHttpContextAccessor httpContextAccessor)
{
    public string GetWorkspaceKey()
    {
        var value = httpContextAccessor.HttpContext?.Request.RouteValues["workspaceKey"]?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException("Workspace key was not present in the MCP route.");
        }

        return value;
    }

    /// <summary>
    /// The origin the MCP client reached this server on, for links from an MCP App view into the web app.
    /// </summary>
    public string? GetWebBaseUrl()
    {
        var request = httpContextAccessor.HttpContext?.Request;
        return request is null || !request.Host.HasValue
            ? null
            : $"{request.Scheme}://{request.Host}{request.PathBase}";
    }
}
