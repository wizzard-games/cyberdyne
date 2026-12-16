using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

public sealed class McpWorkspaceContext(IHttpContextAccessor httpContextAccessor, Hosting.CodexSidecar? sidecar = null)
{
    public IEnumerable<object> WakeTargets(IEnumerable<Workflows.AgentTask> tasks)
    {
        if (sidecar is null) return [];
        var snapshot = sidecar.Inspect(GetWorkspaceKey());
        return tasks.SelectMany(task => snapshot.Targets(task).Select(t => new
        {
            task.TaskId, t.Harness, t.Conversation, t.Status, t.Delivery, t.Tone
        }));
    }

    public string GetWorkspaceKey()
    {
        var value = httpContextAccessor.HttpContext?.Request.RouteValues["workspaceKey"]?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new McpException("Workspace key was not present in the MCP route.");
        }

        return value;
    }

    /// <summary>The Harness that makes this call, or null when nothing in the call names one.</summary>
    /// <param name="server">The request-scoped server, which carries the caller's <c>clientInfo</c>.</param>
    public string? GetHarness(McpServer? server) =>
        HarnessIdentity.Detect(
            server?.ClientInfo?.Name,
            httpContextAccessor.HttpContext?.Request.Headers.UserAgent.ToString());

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

    public T? GetService<T>() where T : class =>
        httpContextAccessor.HttpContext?.RequestServices?.GetService(typeof(T)) as T;
}
