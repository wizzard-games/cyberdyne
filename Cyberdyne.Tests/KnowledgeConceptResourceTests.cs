using Cyberdyne.Storage;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>
/// Over real Streamable HTTP: a doc in a folder reads by its plain kb path, the form a skill links it by,
/// and by the escaped form that older clients send.
/// </summary>
public sealed class KnowledgeConceptResourceTests : IClassFixture<CyberdyneWebApplicationFactory>
{
    private readonly CyberdyneWebApplicationFactory _factory;

    public KnowledgeConceptResourceTests(CyberdyneWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("concept-uri-plain", "cyberdyne://knowledge/concepts/workspace/wiki/dev-loop")]
    [InlineData("concept-uri-escaped", "cyberdyne://knowledge/concepts/workspace/wiki%2Fdev-loop")]
    public async Task KnowledgeConcept_ReadsANestedDocByPlainOrEscapedPath(string workspace, string uri)
    {
        using var temp = TestDataRoot.Create();
        var knowledgeRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(knowledgeRoot, "wiki"));
        await File.WriteAllTextAsync(Path.Combine(knowledgeRoot, "wiki", "dev-loop.md"),
            """
            ---
            type: wiki
            title: Dev Loop
            description: How to build and test.
            ---
            # Dev Loop

            Run the tests.
            """);
        var store = _factory.Services.GetRequiredService<WorkspaceStore>();
        await store.CreateWorkspaceAsync("Concept URIs", workspace, knowledgeRoot);

        await using var client = await ConnectAsync(workspace);
        var result = await client.ReadResourceAsync(uri);

        var text = Assert.IsType<TextResourceContents>(Assert.Single(result.Contents)).Text;
        Assert.Contains("Run the tests.", text, StringComparison.Ordinal);
    }

    private async Task<McpClient> ConnectAsync(string workspace)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_factory.Server.BaseAddress, $"workspaces/{workspace}/mcp") },
            _factory.CreateClient(),
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions());
    }
}
