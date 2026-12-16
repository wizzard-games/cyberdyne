using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>
/// Over real Streamable HTTP: each workspace sends its own rules as the MCP server instructions, which a client
/// loads before any tool call.
/// </summary>
public sealed class ServerInstructionsTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private readonly CyberdyneWebApplicationFactory _factory;

    public ServerInstructionsTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("2025-11-25")]
    [InlineData("2026-07-28")]
    public async Task ServerInstructions_ComeFromTheWorkspaceThatTheUrlNames(string protocolVersion)
    {
        using var ruled = TestDataRoot.Create();
        using var plain = TestDataRoot.Create();
        var ruledKey = $"ruled-{protocolVersion}";
        var plainKey = $"plain-{protocolVersion}";
        var profilePath = await CreateWorkspaceAsync(ruled, ruledKey);
        await CreateWorkspaceAsync(plain, plainKey);
        await File.WriteAllTextAsync(profilePath,
            """
            ---
            type: workspace_index
            title: Index
            instructions: |
              - Never push to main.
              - Always run the tests.
            ---
            Body guidance.
            """);

        await using var ruledClient = await ConnectAsync(ruledKey, protocolVersion);
        await using var plainClient = await ConnectAsync(plainKey, protocolVersion);

        // The bootstrap text stays first, and the rules of one workspace never reach another.
        Assert.StartsWith(WorkspaceOnboardingProfile.DefaultIntro, ruledClient.ServerInstructions, StringComparison.Ordinal);
        Assert.EndsWith("- Never push to main.\n- Always run the tests.", ruledClient.ServerInstructions, StringComparison.Ordinal);
        Assert.Equal(WorkspaceOnboardingProfile.Default.ServerInstructions, plainClient.ServerInstructions);

        // Tools still resolve the workspace from the URL.
        var index = await ruledClient.CallToolAsync("workspace_index");
        Assert.Contains(ruledKey, index.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerInstructions_FallBackWhenTheWorkspaceIsUnknown()
    {
        await using var client = await ConnectAsync("no-such-workspace", "2026-07-28");

        Assert.Equal(WorkspaceOnboardingProfile.Default.ServerInstructions, client.ServerInstructions);
    }

    [Fact]
    public async Task ReadAsync_FallsBackWhenTheProfileIsLocked()
    {
        using var temp = TestDataRoot.Create();
        var profilePath = await CreateWorkspaceAsync(temp, "locked-profile");
        await File.WriteAllTextAsync(profilePath, "---\ninstructions: Never push to main.\n---\n");
        var workspace = await _factory.Services.GetRequiredService<WorkspaceStore>().GetWorkspaceAsync("locked-profile");

        await using (new FileStream(profilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Same(WorkspaceOnboardingProfile.Default, await WorkspaceOnboardingProfile.ReadAsync(workspace));
        }
    }

    [Fact]
    public async Task OnlyWorkspaceIndex_LoadsUpfront()
    {
        await using var client = await ConnectAsync("no-such-workspace", "2026-07-28");

        var upfront = (await client.ListToolsAsync())
            .Where(tool => tool.ProtocolTool.Meta?["anthropic/alwaysLoad"]?.GetValue<bool>() == true)
            .Select(tool => tool.Name);

        Assert.Equal(["workspace_index"], upfront);
    }

    [Theory]
    [InlineData("workspace_index", 4096, true)]
    [InlineData("workspace_index", 100, false)]
    [InlineData("wiki", 4096, false)]
    public void Validation_WarnsWhenTheInstructionsAreCut(string type, int length, bool warns)
    {
        var markdown = $"---\ntype: {type}\ntitle: Index\ninstructions: {new string('x', length)}\n---\nBody.\n";

        var result = new KnowledgeMarkdownParser().ValidateMarkdown(markdown, relativePath: ".cyberdyne/index.md", strict: false);

        Assert.Equal(warns, result.Diagnostics.Any(diagnostic => diagnostic.Code == "SERVER_INSTRUCTIONS_TOO_LONG"));
    }

    private async Task<string> CreateWorkspaceAsync(TestDataRoot temp, string key)
    {
        var workspace = await _factory.Services.GetRequiredService<WorkspaceStore>()
            .CreateWorkspaceAsync(key, key, temp.CreateKnowledgeRoot());
        return (await WorkspaceOnboardingProfile.EnsureAsync(workspace))!;
    }

    private async Task<McpClient> ConnectAsync(string workspace, string protocolVersion)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_factory.Server.BaseAddress, $"workspaces/{workspace}/mcp") },
            _factory.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = protocolVersion });
    }
}
