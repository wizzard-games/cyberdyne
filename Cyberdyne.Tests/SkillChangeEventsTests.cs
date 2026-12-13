using Cyberdyne.Storage;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>
/// Over real Streamable HTTP: a client on <c>subscriptions/listen</c> hears about a
/// <c>knowledge_write</c> that creates a skill. The SDK's <c>SubscribeToResourceAsync</c> still sends
/// <c>resources/subscribe</c>, which the 2026-07-28 protocol removed, so the test sends the listen request itself.
/// </summary>
public sealed class SkillChangeEventsTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private const string Workspace = "skill-events-ws";
    private const string SkillUri = "skill://release-notes/SKILL.md";

    private readonly CyberdyneWebApplicationFactory _factory;

    public SkillChangeEventsTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task KnowledgeWrite_OfASkill_PushesUpdatedAndListChangedToListener()
    {
        using var temp = TestDataRoot.Create();
        var knowledgeRoot = temp.CreateKnowledgeRoot();
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        await store.CreateWorkspaceAsync("Skill Events", Workspace, knowledgeRoot);

        await using var client = await ConnectAsync();
        var acknowledged = Signal();
        var updated = Signal();
        var listChanged = Signal();
        await using var onAck = client.RegisterNotificationHandler(
            NotificationMethods.SubscriptionsAcknowledgedNotification,
            (_, _) => Set(acknowledged, "ack"));
        await using var onUpdated = client.RegisterNotificationHandler(
            NotificationMethods.ResourceUpdatedNotification,
            (notification, _) => Set(updated, notification.Params?["uri"]?.GetValue<string>() ?? ""));
        await using var onListChanged = client.RegisterNotificationHandler(
            NotificationMethods.ResourceListChangedNotification,
            (_, _) => Set(listChanged, "list"));

        using var listenCts = new CancellationTokenSource();
        var listen = client.SendRequestAsync<SubscriptionsListenRequestParams, EmptyResult>(
            RequestMethods.SubscriptionsListen,
            new SubscriptionsListenRequestParams
            {
                Notifications = new SubscriptionsListenNotifications
                {
                    ResourceSubscriptions = [SkillUri],
                    ResourcesListChanged = true
                }
            },
            McpJsonUtilities.DefaultOptions,
            cancellationToken: listenCts.Token).AsTask();
        await acknowledged.Task.WaitAsync(Timeout);

        var result = await client.CallToolAsync(
            "knowledge_write",
            new Dictionary<string, object?>
            {
                ["libraryKey"] = "workspace",
                ["relativePath"] = "skills/release-notes/SKILL.md",
                ["markdown"] =
                    """
                    ---
                    name: release-notes
                    description: Writes release notes from merged pull requests.
                    ---
                    # Release notes
                    """
            });
        Assert.NotEqual(true, result.IsError);

        Assert.Equal(SkillUri, await updated.Task.WaitAsync(Timeout));
        Assert.Equal("list", await listChanged.Task.WaitAsync(Timeout));

        await listenCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listen);
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static TaskCompletionSource<string> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ValueTask Set(TaskCompletionSource<string> signal, string value)
    {
        signal.TrySetResult(value);
        return ValueTask.CompletedTask;
    }

    private async Task<McpClient> ConnectAsync()
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_factory.Server.BaseAddress, $"workspaces/{Workspace}/mcp") },
            _factory.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions());
    }
}
