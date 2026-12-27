using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

/// <summary>
/// Registers all Cyberdyne MCP tool types in one place so server wiring and <see cref="McpCatalog"/>
/// stay aligned.
/// </summary>
public static class McpServerRegistration
{
    public static IMcpServerBuilder AddCyberdyneMcpTools(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .WithTools<WorkspaceTools>()
            .WithTools<TaskWorkflowTools>()
            .WithTools<ProjectTools>()
            .WithTools<GitTools>()
            .WithTools<McpAppUiTools>();
    }
}
