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
}
