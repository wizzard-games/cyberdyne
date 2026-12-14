using Cyberdyne.Workflows;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class TaskToolRefusalTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private const string Workspace = "refusal-ws";

    private readonly CyberdyneWebApplicationFactory _factory;

    public TaskToolRefusalTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task TaskComplete_OverHttp_OnAnUnapprovedTask_ReturnsTheReason()
    {
        var tasks = _factory.Services.GetRequiredService<TaskLeaseStore>();
        var created = await tasks.CreateTaskAsync(Workspace, "Build the page", "Review me", priority: 1);
        var claim = await tasks.ClaimTaskAsync(Workspace, created.TaskId, "session-refusal");
        await tasks.SubmitForReviewAsync(Workspace, created.TaskId, claim.LeaseToken!, "Built it.");
        await using var client = await ConnectAsync();

        var result = await client.CallToolAsync(
            "task_complete",
            new Dictionary<string, object?> { ["taskId"] = created.TaskId, ["actorId"] = "session-refusal" });

        Assert.True(result.IsError);
        var text = result.Content.OfType<TextContentBlock>().Single().Text;
        Assert.Contains("must be in state 'approved'", text, StringComparison.Ordinal);
        Assert.Contains("current state: 'awaiting_review'", text, StringComparison.Ordinal);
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
