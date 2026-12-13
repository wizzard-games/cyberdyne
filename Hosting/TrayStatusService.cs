using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

public sealed record TrayWorkspaceItem(
    string Key,
    string Name,
    string? RootPath,
    string UiUrl,
    string McpUrl);

public sealed record TrayStatusSnapshot(
    int WorkspaceCount,
    int ActiveLeaseCount,
    int AwaitingReviewCount,
    int OpenInputRequestCount,
    int InFlightMcpCalls,
    int McpCallsLastMinute,
    IReadOnlyList<TrayWorkspaceItem> Workspaces);

public sealed class TrayStatusService(
    WorkspaceStore workspaceStore,
    TaskLeaseStore taskLeaseStore,
    McpActivityTracker activityTracker,
    CyberdyneEndpointOptions endpointOptions,
    ILogger<TrayStatusService>? logger = null)
{
    public async Task<TrayStatusSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        var workspaces = await workspaceStore.ListWorkspacesAsync(cancellationToken);

        var activeLeases = 0;
        var awaitingReview = 0;
        var openRequests = 0;
        var items = new List<TrayWorkspaceItem>(workspaces.Count);

        foreach (var workspace in workspaces)
        {
            var uiUrl = endpointOptions.GetWorkspaceUiUrl(workspace.Key);
            var mcpUrl = endpointOptions.GetWorkspaceMcpEndpoint(workspace.Key);
            items.Add(new TrayWorkspaceItem(workspace.Key, workspace.Name, workspace.RootPath, uiUrl, mcpUrl));

            try
            {
                var tasks = await taskLeaseStore.ListTasksAsync(workspace.Key, take: 200, cancellationToken: cancellationToken);
                foreach (var task in tasks)
                {
                    if (task.HasActiveLease)
                    {
                        activeLeases++;
                    }

                    if (string.Equals(task.State, TaskLeaseStates.AwaitingReview, StringComparison.Ordinal))
                    {
                        awaitingReview++;
                    }

                    openRequests += task.OpenRequestCount;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Keep the tray responsive if a single workspace fails to read.
                logger?.LogWarning(ex, "Failed to read task status for workspace '{WorkspaceKey}' during tray snapshot.", workspace.Key);
            }
        }

        var activity = activityTracker.GetSnapshot();
        return new TrayStatusSnapshot(
            WorkspaceCount: items.Count,
            ActiveLeaseCount: activeLeases,
            AwaitingReviewCount: awaitingReview,
            OpenInputRequestCount: openRequests,
            InFlightMcpCalls: activity.InFlightCount,
            McpCallsLastMinute: activity.CallsLastMinute,
            Workspaces: items);
    }
}

public static class TrayStatusFormatter
{
    private const int MaxTooltipLength = 127;

    public static string FormatTooltip(TrayStatusSnapshot snapshot)
    {
        var parts = new List<string>(4);

        if (snapshot.ActiveLeaseCount > 0)
        {
            parts.Add($"{snapshot.ActiveLeaseCount} active");
        }

        if (snapshot.AwaitingReviewCount > 0)
        {
            parts.Add($"{snapshot.AwaitingReviewCount} review");
        }

        if (snapshot.OpenInputRequestCount > 0)
        {
            parts.Add($"{snapshot.OpenInputRequestCount} inbox");
        }

        if (snapshot.InFlightMcpCalls > 0)
        {
            parts.Add($"{snapshot.InFlightMcpCalls} live MCP");
        }
        else if (snapshot.McpCallsLastMinute > 0)
        {
            parts.Add($"{snapshot.McpCallsLastMinute} MCP/m");
        }

        var text = parts.Count == 0
            ? "Cyberdyne — Idle"
            : $"Cyberdyne — {string.Join(" · ", parts)}";

        return text.Length <= MaxTooltipLength ? text : text[..MaxTooltipLength];
    }

    public static string FormatStatsSummary(TrayStatusSnapshot snapshot)
    {
        return $"Active: {snapshot.ActiveLeaseCount} · Review: {snapshot.AwaitingReviewCount} · Inbox: {snapshot.OpenInputRequestCount} · MCP/m: {snapshot.McpCallsLastMinute}";
    }
}
