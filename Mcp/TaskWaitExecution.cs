using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Cyberdyne.Workflows;

namespace Cyberdyne.Mcp;

/// <summary>
/// Runs <c>task_wait</c> as an MCP Task (the <c>io.modelcontextprotocol/tasks</c> extension) for a
/// client that declares the extension, so the client waits in the background instead of in the
/// tool call. Every other tool stays synchronous. A client without the extension gets the plain
/// long poll.
/// </summary>
public static class TaskWaitExecution
{
    public const string ToolName = nameof(TaskWorkflowTools.task_wait);

    /// <summary>How long a finished MCP Task keeps its result for the client to fetch.</summary>
    private static readonly TimeSpan TaskTimeToLive = TimeSpan.FromSeconds(TaskLeaseStore.MaxWaitSeconds) + TimeSpan.FromHours(1);

    public static bool RunsAsTask(ClientCapabilities? capabilities) =>
        capabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId) == true;

    public static IMcpServerBuilder WithTaskWait(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // In memory: a wait does not survive a restart either, and the client calls task_wait again.
        var store = new InMemoryMcpTaskStore { DefaultTimeToLive = TaskTimeToLive };
        return builder.WithTasks(store, options => options.ExecutionModeSelector = SelectMode);
    }

    public static McpTaskExecutionMode SelectMode(RequestContext<CallToolRequestParams> context) =>
        string.Equals(context.Params?.Name, ToolName, StringComparison.Ordinal)
            ? McpTaskExecutionMode.Optional
            : McpTaskExecutionMode.Synchronous;
}
