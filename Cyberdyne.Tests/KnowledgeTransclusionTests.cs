using Cyberdyne.Knowledge;
using Cyberdyne.Markdown;
using Cyberdyne.Mcp;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class KnowledgeTransclusionTests
{
    [Fact]
    public void SectionExtractor_MatchesHeadingAndSlug_RespectsFencesAndStripsFrontMatter()
    {
        var markdown = """
            ---
            type: wiki
            title: Dev Loop
            ---
            # Dev Loop

            Intro paragraph.

            ## Build & Test

            Run build:

            ```bash
            # Not a heading inside fence
            dotnet build Cyberdyne.csproj
            ```

            ### Nested Substep

            Keep nested content.

            ## Deploy

            Deploy notes.
            """;

        var bodyOnly = MarkdownSectionExtractor.StripFrontMatter(markdown);
        Assert.DoesNotContain("type: wiki", bodyOnly, StringComparison.Ordinal);
        Assert.StartsWith("# Dev Loop", bodyOnly, StringComparison.Ordinal);

        var byExact = MarkdownSectionExtractor.ExtractSection(markdown, "Build & Test");
        Assert.NotNull(byExact);
        Assert.StartsWith("## Build & Test", byExact, StringComparison.Ordinal);
        Assert.Contains("# Not a heading inside fence", byExact, StringComparison.Ordinal);
        Assert.Contains("### Nested Substep", byExact, StringComparison.Ordinal);
        Assert.Contains("Keep nested content.", byExact, StringComparison.Ordinal);
        Assert.DoesNotContain("## Deploy", byExact, StringComparison.Ordinal);

        var bySlug = MarkdownSectionExtractor.ExtractSection(markdown, "build-test");
        Assert.Equal(byExact, bySlug);

        var withoutHeading = MarkdownSectionExtractor.ExtractSection(markdown, "Deploy", includeHeading: false);
        Assert.Equal("Deploy notes.", withoutHeading);

        Assert.Null(MarkdownSectionExtractor.ExtractSection(markdown, "Nonexistent"));
    }

    [Fact]
    public async Task QueryViewRenderer_SupportsSectionSelector()
    {
        using var temp = TestDataRoot.Create();
        var kbRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(kbRoot, "wiki"));
        Directory.CreateDirectory(Path.Combine(kbRoot, "views"));

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "wiki", "dev-loop.md"),
            """
            ---
            type: wiki
            title: Dev Loop
            ---
            # Dev Loop

            ## Build

            Run `dotnet build`.

            ## Ship

            Merge carefully.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "views", "build-only.md"),
            """
            ---
            type: view
            title: Build Only
            cyberdyne_resource: cyberdyne://views/build-only
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select c.concept as document_id, null as block_id, 'section' as selector, 'Build' as heading, c.title
              from concepts c
              where c.path = 'wiki/dev-loop.md'
            cyberdyne_row: |
              {{content}}
            ---
            # Build Only
            """);

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "views", "ship-inline.md"),
            """
            ---
            type: view
            title: Ship Inline
            cyberdyne_resource: cyberdyne://views/ship-inline
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select c.concept as document_id, null as block_id, 'section:Ship' as selector
              from concepts c
              where c.path = 'wiki/dev-loop.md'
            cyberdyne_row: |
              {{content}}
            ---
            # Ship Inline
            """);

        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync(
            "Repo",
            "repo",
            null,
            new WorkspaceKnowledgeConfig { Libraries = [new WorkspaceKnowledgeLibrary("kb", kbRoot)] });
        var index = temp.CreateKnowledgeIndex();
        var renderer = new KnowledgeQueryViewRenderer(index);

        var buildView = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/build-only");
        Assert.Contains("## Build", buildView, StringComparison.Ordinal);
        Assert.Contains("Run `dotnet build`.", buildView, StringComparison.Ordinal);
        Assert.DoesNotContain("## Ship", buildView, StringComparison.Ordinal);

        var shipView = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/ship-inline");
        Assert.Contains("## Ship", shipView, StringComparison.Ordinal);
        Assert.Contains("Merge carefully.", shipView, StringComparison.Ordinal);
        Assert.DoesNotContain("## Build", shipView, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransclusionService_ExpandsDocsSectionsViews_OverridesGlobal_AndGuardsCycles()
    {
        using var temp = TestDataRoot.Create();
        var globalKb = Path.Combine(temp.Root, "global");
        var localKb = temp.CreateKnowledgeRoot();
        var repoRoot = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(Path.Combine(globalKb, "wiki"));
        Directory.CreateDirectory(Path.Combine(localKb, "wiki"));
        Directory.CreateDirectory(Path.Combine(localKb, "views"));
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));

        await File.WriteAllTextAsync(
            Path.Combine(globalKb, "wiki", "dev-loop.md"),
            """
            ---
            type: wiki
            title: Global Dev Loop
            ---
            ## Build

            Global build step.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "dev-loop.md"),
            """
            ---
            type: wiki
            title: Workspace Dev Loop
            ---
            ## Build

            Workspace build step.

            ## Test

            Workspace test step.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "leaf.md"),
            """
            ---
            type: wiki
            title: Leaf
            ---
            Leaf note.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "middle.md"),
            """
            ---
            type: wiki
            title: Middle
            ---
            Middle before ![[wiki/leaf]] after.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "diamond.md"),
            """
            ---
            type: wiki
            title: Diamond
            ---
            First: ![[wiki/leaf]]
            Second: ![](/wiki/leaf.md)
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "cycle-a.md"),
            """
            ---
            type: wiki
            title: Cycle A
            ---
            A -> ![[wiki/cycle-b]]
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "wiki", "cycle-b.md"),
            """
            ---
            type: wiki
            title: Cycle B
            ---
            B -> ![[wiki/cycle-a]]
            """);

        await File.WriteAllTextAsync(
            Path.Combine(localKb, "views", "specs.md"),
            """
            ---
            type: view
            title: Specs View
            cyberdyne_resource: cyberdyne://views/specs
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select c.concept as document_id, null as block_id, 'none' as selector, c.title
              from concepts c
              where c.path = 'wiki/leaf.md'
            cyberdyne_row: "- Item: {{title}}"
            ---
            # Specs View
            """);

        await File.WriteAllTextAsync(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "task.review.accept",
                  "Rules": [
                    {
                      "RuleName": "DesignGate",
                      "ErrorMessage": "Human sign-off required.",
                      "Expression": "!(caller.Channel == \"mcp\" && task.HasAttachmentRole(\"design\"))"
                    }
                  ]
                }
              ]
            }
            """);

        var options = new CyberdyneStorageOptions(temp.Root, globalKb);
        var rulesEngine = new CyberdyneRulesEngine(options);
        var rulesView = new RulesViewRenderer(rulesEngine);
        var index = new KnowledgeIndexService(options, rulesEngine);
        var queryView = new KnowledgeQueryViewRenderer(index);
        var transclusion = new KnowledgeTransclusionService(index, queryView, rulesView);

        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync(
            "Repo",
            "repo",
            repoRoot,
            new WorkspaceKnowledgeConfig { Libraries = [new WorkspaceKnowledgeLibrary("kb", localKb)] });

        var input = """
            ---
            type: wiki
            title: Composite
            ---
            1. ![[wiki/dev-loop#Build]]
            2. ![](/wiki/dev-loop.md#test)
            3. ![](leaf.md)
            4. ![[wiki/middle]]
            5. ![[wiki/diamond]]
            6. ![diagram](diagram.png)
            7. `![[wiki/dev-loop#Build]]`
            8. ![[views/rules#task.review.accept]]
            9. ![](/views/specs.md)
            10. ![[wiki/cycle-a]]
            11. ![[wiki/missing]]
            12. ![[wiki/dev-loop#MissingSection]]

            ```markdown
            ![[wiki/dev-loop#Build]]
            ```
            """;

        var expanded = await transclusion.ExpandAsync(workspace, input, "wiki/composite.md", preserveFrontMatter: true);

        // Frontmatter preserved
        Assert.StartsWith("---\ntype: wiki\ntitle: Composite\n---", expanded, StringComparison.Ordinal);
        // Workspace overrides global for wiki/dev-loop
        Assert.Contains("Workspace build step.", expanded, StringComparison.Ordinal);
        Assert.DoesNotContain("Global build step.", expanded, StringComparison.Ordinal);
        Assert.Contains("Workspace test step.", expanded, StringComparison.Ordinal);
        // Relative embed resolved from wiki/composite.md
        Assert.Contains("3. Leaf note.", expanded, StringComparison.Ordinal);
        // Recursive embed expanded
        Assert.Contains("Middle before Leaf note. after.", expanded, StringComparison.Ordinal);
        // Diamond graph succeeds cleanly without false cycle error
        Assert.Contains("First: Leaf note.", expanded, StringComparison.Ordinal);
        Assert.Contains("Second: Leaf note.", expanded, StringComparison.Ordinal);
        // Regular image & inline/fenced code spans left untouched
        Assert.Contains("![diagram](diagram.png)", expanded, StringComparison.Ordinal);
        Assert.Contains("`![[wiki/dev-loop#Build]]`", expanded, StringComparison.Ordinal);
        Assert.Contains("```markdown\n![[wiki/dev-loop#Build]]\n```", expanded, StringComparison.Ordinal);
        // Live rules view & SQLite query view embedded
        Assert.Contains("DesignGate [workspace] (enabled)", expanded, StringComparison.Ordinal);
        Assert.Contains("- Item: Leaf", expanded, StringComparison.Ordinal);
        // Cycle & unresolved fallbacks
        Assert.Contains("Transclusion cycle detected: `wiki/cycle-a`", expanded, StringComparison.Ordinal);
        Assert.Contains("Unresolved transclusion: `wiki/missing`", expanded, StringComparison.Ordinal);
        Assert.Contains("Transclusion section not found: `wiki/dev-loop#MissingSection`", expanded, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transclusion_IntegratesWithSkillsContentViewMcpResourceAndValidation()
    {
        using var temp = TestDataRoot.Create();
        var kbRoot = temp.CreateKnowledgeRoot();
        var repoRoot = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(Path.Combine(kbRoot, "wiki"));
        Directory.CreateDirectory(Path.Combine(kbRoot, "skills", "build-helper"));
        Directory.CreateDirectory(Path.Combine(repoRoot, ".cyberdyne"));

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "wiki", "dev-loop.md"),
            """
            ---
            type: wiki
            title: Dev Loop
            ---
            ## Build

            Run `dotnet build`.
            """);

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "wiki", "guide.md"),
            """
            ---
            type: wiki
            title: Guide
            ---
            # Guide

            ![[wiki/dev-loop#Build]]

            ![[views/rules]]
            """);

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "skills", "build-helper", "SKILL.md"),
            """
            ---
            name: build-helper
            description: Build helper skill with live includes.
            ---
            # Build Helper

            ![[wiki/dev-loop#Build]]

            ![[views/rules]]
            """);

        await File.WriteAllTextAsync(
            Path.Combine(kbRoot, "skills", "build-helper", "notes.txt"),
            "Helper attachment");

        await File.WriteAllTextAsync(
            Path.Combine(repoRoot, ".cyberdyne", "rules.json"),
            """
            {
              "version": 1,
              "workflows": [
                {
                  "WorkflowName": "task.submit_review",
                  "Rules": [
                    {
                      "RuleName": "RequireTests",
                      "ErrorMessage": "Provide testsRun.",
                      "Expression": "!string.IsNullOrWhiteSpace(task.TestsRun)"
                    }
                  ]
                }
              ]
            }
            """);

        var options = new CyberdyneStorageOptions(temp.Root);
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<WorkspaceStore>();
        services.AddSingleton<CyberdyneRulesEngine>();
        services.AddSingleton<RulesViewRenderer>();
        services.AddSingleton<KnowledgeIndexService>();
        services.AddSingleton<KnowledgeQueryViewRenderer>();
        services.AddSingleton<KnowledgeTransclusionService>();
        services.AddSingleton<KnowledgeDocumentContentService>();
        services.AddSingleton<WorkspaceSkillsService>();
        using var sp = services.BuildServiceProvider();

        var store = sp.GetRequiredService<WorkspaceStore>();
        var workspace = await store.CreateWorkspaceAsync(
            "Repo",
            "repo",
            repoRoot,
            new WorkspaceKnowledgeConfig { Libraries = [new WorkspaceKnowledgeLibrary("kb", kbRoot)] });

        var index = sp.GetRequiredService<KnowledgeIndexService>();
        var summary = await index.RebuildWorkspaceAsync(workspace);
        var guideDoc = Assert.Single(summary.Documents, d => d.ConceptId == "wiki/guide");
        var validation = index.ValidateWorkspace(workspace);
        Assert.DoesNotContain(validation.Diagnostics, d => d.Code == "DEAD_LINK");

        // 1. KnowledgeDocumentContentService renders transcluded HTML while preserving Markdown
        var contentService = sp.GetRequiredService<KnowledgeDocumentContentService>();
        var contentView = await contentService.ReadAsync(workspace, guideDoc.Id, "repo", "", "");
        Assert.NotNull(contentView);
        Assert.Contains("![[wiki/dev-loop#Build]]", contentView!.Markdown, StringComparison.Ordinal);
        Assert.Contains("Run <code>dotnet build</code>.", contentView.RenderedHtml, StringComparison.Ordinal);
        Assert.Contains("RequireTests [workspace] (enabled)", contentView.RenderedHtml, StringComparison.Ordinal);

        // 2. MCP resource returns expanded Markdown
        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.RouteValues = new RouteValueDictionary { ["workspaceKey"] = "repo" };
        var mcpContext = new McpWorkspaceContext(new FixedHttpContextAccessor(httpContext));
        var conceptResource = await WorkspaceResources.KnowledgeConcept(
            "kb",
            "wiki/guide",
            store,
            index,
            mcpContext,
            CancellationToken.None);
        Assert.Contains("Run `dotnet build`.", conceptResource.Text, StringComparison.Ordinal);
        Assert.Contains("RequireTests [workspace] (enabled)", conceptResource.Text, StringComparison.Ordinal);

        // 3. WorkspaceSkillsService serves expanded SKILL.md and preserves sibling files
        var skillsService = sp.GetRequiredService<WorkspaceSkillsService>();
        var packages = await skillsService.LoadPackagesAsync(workspace);
        var pkg = Assert.Single(packages, p => p.Skill.ProtocolSkill?.Name == "build-helper");
        Assert.Equal(2, pkg.Resources.Count);

        var skillResource = pkg.Resources.Single(r => string.Equals(r.ProtocolResource?.Uri, "skill://build-helper/SKILL.md", StringComparison.Ordinal));
        await using var dummyServer = McpServer.Create(new NullServerTransport(), new McpServerOptions());
        var req = new RequestContext<ReadResourceRequestParams>(
            dummyServer,
            new JsonRpcRequest { Method = "resources/read" },
            new ReadResourceRequestParams { Uri = "skill://build-helper/SKILL.md" });
        var readResult = await skillResource.ReadAsync(req, CancellationToken.None);
        var text = Assert.IsType<TextResourceContents>(Assert.Single(readResult.Contents)).Text;
        Assert.Contains("Run `dotnet build`.", text, StringComparison.Ordinal);
        Assert.Contains("RequireTests [workspace] (enabled)", text, StringComparison.Ordinal);
    }
}
