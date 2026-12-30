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
    public async Task GlobalInstructions_FollowTheWorkspaceRulesUntilSwitchedOff()
    {
        using var ruled = TestDataRoot.Create();
        using var plain = TestDataRoot.Create();
        await File.WriteAllTextAsync(await CreateWorkspaceAsync(ruled, "global-ruled"), "---\ninstructions: Workspace rule.\n---\n");
        await CreateWorkspaceAsync(plain, "global-plain");
        var globalRoot = _factory.Services.GetRequiredService<CyberdyneStorageOptions>().GlobalKbRoot;
        var globalIndex = Path.Combine(globalRoot, WorkspaceOnboardingProfile.GlobalRelativePath);
        Directory.CreateDirectory(globalRoot);
        try
        {
            await File.WriteAllTextAsync(globalIndex, "---\ntype: workspace_index\ninstructions: Global rule.\n---\n");
            await using (var ruledClient = await ConnectAsync("global-ruled", "2026-07-28"))
            await using (var plainClient = await ConnectAsync("global-plain", "2026-07-28"))
            {
                Assert.Equal(WorkspaceOnboardingProfile.ComposeServerInstructions("Workspace rule.", "Global rule."), ruledClient.ServerInstructions);
                Assert.True(ruledClient.ServerInstructions!.IndexOf("Workspace rule.", StringComparison.Ordinal)
                    < ruledClient.ServerInstructions.IndexOf("Global rule.", StringComparison.Ordinal));
                Assert.EndsWith("Global rule.", plainClient.ServerInstructions, StringComparison.Ordinal);
            }

            await File.WriteAllTextAsync(globalIndex, "---\ntype: workspace_index\ninstructions_enabled: false\ninstructions: Global rule.\n---\n");
            await using var offClient = await ConnectAsync("global-plain", "2026-07-28");
            Assert.Equal(WorkspaceOnboardingProfile.Default.ServerInstructions, offClient.ServerInstructions);
        }
        finally
        {
            Directory.Delete(globalRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(2500, true)]
    [InlineData(100, false)]
    public async Task Validation_WarnsWhenWorkspaceAndGlobalRulesTogetherAreCut(int length, bool warns)
    {
        using var temp = TestDataRoot.Create();
        var storage = new CyberdyneStorageOptions(temp.Root);
        var repo = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(storage.GlobalKbRoot);
        var workspace = await temp.CreateStore().CreateWorkspaceAsync("Repo", "combined-rules", repo);
        var markdown = $"---\ntype: workspace_index\ntitle: Index\ninstructions: {new string('x', length)}\n---\nBody.\n";
        await File.WriteAllTextAsync((await WorkspaceOnboardingProfile.EnsureAsync(workspace))!, markdown);
        await File.WriteAllTextAsync(Path.Combine(storage.GlobalKbRoot, WorkspaceOnboardingProfile.GlobalRelativePath), markdown);

        var codes = new KnowledgeIndexService(storage).ValidateWorkspace(workspace).Diagnostics.Select(diagnostic => diagnostic.Code).ToArray();

        Assert.Equal(warns, codes.Contains("COMBINED_INSTRUCTIONS_TOO_LONG"));
        Assert.DoesNotContain("SERVER_INSTRUCTIONS_TOO_LONG", codes);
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
