using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

/// <summary>
/// Handles MCP <c>subscriptions/listen</c> (SEP-2575) for real-time push notifications over
/// stateless Streamable HTTP:
/// <list type="bullet">
/// <item><c>resourceSubscriptions</c> for <c>cyberdyne://tasks</c>, <c>cyberdyne://tasks/{taskId}</c> and
/// <c>skill://...</c> URIs get <c>notifications/resources/updated</c> when that task or skill file changes.</item>
/// <item><c>resourcesListChanged</c> gets <c>notifications/resources/list_changed</c> when a skill file changes,
/// so a Skills client knows to call <c>skills/list</c> again.</item>
/// </list>
/// </summary>
public static class ResourceSubscriptionHandler
{
    public static async ValueTask<EmptyResult> HandleListenAsync(
        RequestContext<SubscriptionsListenRequestParams> request,
        CancellationToken cancellationToken)
    {
        var requested = request.Params?.Notifications;
        var granted = requested?.ResourceSubscriptions is { } uris
            ? uris
                .Where(ResourceChangeNotifier.IsSupportedResourceUri)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];
        var listChanged = requested?.ResourcesListChanged == true;

        var meta = CreateSubscriptionMeta(request.JsonRpcRequest.Id);

        var ackNode = JsonSerializer.SerializeToNode(
            new SubscriptionsAcknowledgedNotificationParams
            {
                Notifications = new SubscriptionsListenNotifications
                {
                    ResourceSubscriptions = granted,
                    ResourcesListChanged = listChanged ? true : null
                }
            },
            McpJsonUtilities.DefaultOptions) as JsonObject ?? new JsonObject();
        ackNode["_meta"] = CloneMeta(meta);

        await request.Server.SendMessageAsync(
            new JsonRpcNotification
            {
                Method = NotificationMethods.SubscriptionsAcknowledgedNotification,
                Params = ackNode
            },
            cancellationToken).ConfigureAwait(false);

        if (granted.Count == 0 && !listChanged)
        {
            return new EmptyResult();
        }

        var context = request.Services?.GetService<McpWorkspaceContext>();
        var notifier = request.Services?.GetService<ResourceChangeNotifier>();
        if (context is null || notifier is null)
        {
            return new EmptyResult();
        }

        var workspaceKey = context.GetWorkspaceKey();
        using var subscription = notifier.Subscribe(workspaceKey, granted, listChanged);

        try
        {
            await foreach (var change in subscription.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (change.IsListChanged)
                {
                    await request.Server.SendNotificationAsync(
                        NotificationMethods.ResourceListChangedNotification,
                        new ResourceListChangedNotificationParams { Meta = CloneMeta(meta) },
                        McpJsonUtilities.DefaultOptions,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await request.Server.SendNotificationAsync(
                    NotificationMethods.ResourceUpdatedNotification,
                    new ResourceUpdatedNotificationParams
                    {
                        Uri = change.Uri!,
                        Meta = CloneMeta(meta)
                    },
                    McpJsonUtilities.DefaultOptions,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal termination when the client disconnects or cancels the subscription stream.
        }

        return new EmptyResult();
    }

    private static JsonObject CreateSubscriptionMeta(RequestId requestId) =>
        new()
        {
            [MetaKeys.SubscriptionId] = JsonSerializer.SerializeToNode(requestId, McpJsonUtilities.DefaultOptions)
        };

    private static JsonObject CloneMeta(JsonObject meta) =>
        (JsonObject)meta.DeepClone();
}
