using System.Text;
using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class KnowledgeTests
{
    [Fact]
    public async Task KnowledgeIndex_SkipsMissingLibraryWithWarning()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "guide.md"),
            """
            ---
            type: wiki
            title: Guide
            description: A guide.
            ---
            # Guide
            """);
        var missingPath = Path.Combine(temp.Root, "missing-skills");

        var store = temp.CreateStore();
        var knowledge = new WorkspaceKnowledgeConfig
        {
            Libraries =
            [
                new WorkspaceKnowledgeLibrary("project", projectRoot, "/", "repo", "readwrite"),
                new WorkspaceKnowledgeLibrary("skills", missingPath, "/skills", "shared", "readonly")
            ]
        };
        await store.CreateWorkspaceAsync("Example Project", "example-project", projectRoot, knowledge);
        var workspace = await store.GetWorkspaceAsync("example-project");

        var summary = await temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace!);

        Assert.Equal("indexed", summary.State);
        Assert.Contains(summary.Documents, document => document.ConceptId == "guide");
        Assert.Contains(summary.DiagnosticPreview, diagnostic => diagnostic.Code == "KNOWLEDGE_LIBRARY_MISSING");
    }

    [Fact]
    public void KnowledgeParser_ExtractsBlocksAndLinks()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
        File.WriteAllText(Path.Combine(sourceRoot, "wiki", "mcp-resources.md"),
            """
            ---
            id: wiki.mcp.resources
            type: wiki
            title: MCP Resources
            status: active
            topics: [mcp, resources]
            ---
            # MCP Resources

            MCP resources can expose workspace views. ^mcp-resource-view

            See [Workflow](../workflow.md) and [[workflow#Claude Hooks]].
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "workflow.md"),
            """
            ---
            id: wiki.claude.workflow
            type: wiki
            title: Claude Workflow
            ---
            ## Claude Hooks

            Hooks register sessions.
            """);

        var documents = new KnowledgeMarkdownParser().ParseDirectory(sourceRoot);
        var mcp = documents.Single(document => document.Id == "wiki.mcp.resources");
        var workflow = documents.Single(document => document.Id == "wiki.claude.workflow");

        Assert.Equal(2, mcp.Edges.Count(edge => edge.Kind == "links_to"));
        Assert.Contains(mcp.Edges, edge => edge.ToDocumentId == workflow.Id);
    }

    [Fact]
    public void KnowledgeParser_RejectsLinksOutsideWorkspaceRoot()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
        File.WriteAllText(Path.Combine(sourceRoot, "outside.md"),
            """
            ---
            id: wiki.outside
            ---
            # Outside
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "wiki", "mcp-resources.md"),
            """
            ---
            id: wiki.mcp.resources
            ---
            # MCP Resources

            This path escapes the workspace before landing on an in-workspace-looking path: [Outside](../../outside.md).
            """);

        var mcp = new KnowledgeMarkdownParser()
            .ParseDirectory(sourceRoot)
            .Single(document => document.Id == "wiki.mcp.resources");

        Assert.All(mcp.Edges, edge => Assert.Null(edge.ToDocumentId));
    }

    [Fact]
    public void KnowledgeParser_IgnoresClaudeWorktreesButKeepsSkills()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, ".claude", "worktrees", "sleepy-moser", "wiki"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, ".claude", "skills", "okf-author"));

        File.WriteAllText(Path.Combine(sourceRoot, "PLAN.md"),
            """
            ---
            id: cyberdyne.plan
            type: wiki
            title: Plan
            ---
            # Plan
            """);
        File.WriteAllText(Path.Combine(sourceRoot, ".claude", "worktrees", "sleepy-moser", "PLAN.md"),
            """
            ---
            id: cyberdyne.plan
            type: wiki
            title: Copied Plan
            ---
            # Copied Plan
            """);
        File.WriteAllText(Path.Combine(sourceRoot, ".claude", "skills", "okf-author", "SKILL.md"),
            """
            ---
            name: okf-author
            description: Writes OKF documents.
            ---
            # okf-author
            """);

        var documents = new KnowledgeMarkdownParser().ParseDirectory(sourceRoot);

        Assert.Equal(1, documents.Count(document => document.Id == "cyberdyne.plan"));
        Assert.DoesNotContain(documents, document => document.RelativePath.StartsWith(".claude/worktrees/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(documents, document => document.Kind == "skill" && document.Id == ".claude/skills/okf-author/SKILL");
    }

    [Fact]
    public async Task KnowledgeIndex_StoresGraphAndQueryViews()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        WriteKnowledgeFixture(sourceRoot, sourceBlockHash: null);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);

        Assert.Equal("indexed", summary.State);
        Assert.Equal(3, summary.DocumentCount);
        Assert.True(summary.EdgeCount >= 2);
        Assert.Equal(1, summary.QueryViewCount);
        Assert.True(File.Exists(summary.IndexPath));

        var detail = await knowledgeIndex.GetDocumentDetailAsync(workspace, "views.mcp.summary");
        Assert.NotNull(detail);
        Assert.Contains(detail!.OutgoingEdges, edge => edge.ToDocumentId == "wiki.mcp.resources");

        var rendered = await new KnowledgeQueryViewRenderer(knowledgeIndex).RenderByIdAsync(workspace, "views.build-plugin");
        Assert.Contains("MCP Summary", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeIndex_RebuildsQueryViewsRepeatedly()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        WriteKnowledgeFixture(sourceRoot, sourceBlockHash: null);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();

        var first = await knowledgeIndex.RebuildWorkspaceAsync(workspace);
        var second = await knowledgeIndex.RebuildWorkspaceAsync(workspace);

        Assert.Equal("indexed", first.State);
        Assert.Equal("indexed", second.State);
        Assert.Equal(1, second.QueryViewCount);
        var queryView = Assert.Single(second.QueryViews);
        Assert.Single(queryView.Sources);

        var rendered = await new KnowledgeQueryViewRenderer(knowledgeIndex).RenderByIdAsync(workspace, "views.build-plugin");
        Assert.Contains("MCP Summary", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeIndex_RebuildsQueryViewsConcurrently()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        WriteKnowledgeFixture(sourceRoot, sourceBlockHash: null);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);

        var summaries = await Task.WhenAll(Enumerable
            .Range(0, 8)
            .Select(_ => temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace)));

        Assert.All(summaries, summary => Assert.Equal("indexed", summary.State));
        var finalSummary = await temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace);
        Assert.Equal("indexed", finalSummary.State);
        Assert.Equal(1, finalSummary.QueryViewCount);
        var queryView = Assert.Single(finalSummary.QueryViews);
        Assert.Single(queryView.Sources);
    }

    [Fact]
    public async Task KnowledgeIndex_SupportsConfiguredRootsAndMetadata()
    {
        using var temp = TestDataRoot.Create();
        var repoRoot = temp.CreateKnowledgeRoot();
        var privateRoot = Path.Combine(temp.Root, "private-knowledge");
        Directory.CreateDirectory(privateRoot);
        File.WriteAllText(Path.Combine(repoRoot, "task.md"),
            """
            ---
            id: task.repo
            type: task
            title: Repo Task
            status: active
            priority: 5
            ---
            # Repo Task
            """);
        File.WriteAllText(Path.Combine(privateRoot, "task.md"),
            """
            ---
            id: task.private
            type: task
            title: Private Task
            status: private
            priority: 10
            ---
            # Private Task
            """);
        var workspace = await temp.CreateWorkspaceAsync(
            "Knowledge Project",
            "knowledge-project",
            @"C:\project",
            new WorkspaceKnowledgeConfig
            {
                Roots =
                [
                    new WorkspaceKnowledgeRoot("repo", repoRoot, "repo"),
                    new WorkspaceKnowledgeRoot("private", privateRoot, "private")
                ]
            });

        var knowledgeIndex = temp.CreateKnowledgeIndex();
        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);

        Assert.Equal("indexed", summary.State);
        Assert.Equal(2, summary.Roots.Count);
        Assert.Contains(summary.Documents, document => document.Id == "task.repo" && document.RootKey == "repo");
        Assert.Contains(summary.Documents, document => document.Id == "task.private" && document.RootKey == "private");

        var repoDetail = await knowledgeIndex.GetDocumentDetailAsync(workspace, "task.repo");
        var privateDetail = await knowledgeIndex.GetDocumentDetailAsync(workspace, "task.private");
        Assert.NotNull(repoDetail);
        Assert.Equal("repo", repoDetail!.RootKey);
        Assert.Equal("active", repoDetail.Status);
        Assert.NotNull(privateDetail);
        Assert.Equal("private", privateDetail!.RootKey);
        Assert.Equal("private", privateDetail.Status);
    }

    [Fact]
    public void OkfParser_UsesConceptIdsAndBundleAbsoluteLinks()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tables"));
        File.WriteAllText(Path.Combine(sourceRoot, "tables", "users.md"),
            """
            ---
            type: table
            title: Users
            description: User table.
            ---
            # Users
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "tables", "orders.md"),
            """
            ---
            type: table
            title: Orders
            description: Order table.
            ---
            # Orders

            See [Users](/tables/users.md) and [OKF](https://example.com/okf).
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "index.md"),
            """
            ---
            type: index
            title: Directory Index
            description: Directory listing.
            ---
            # Directory
            """);

        var result = new KnowledgeMarkdownParser().ParseRootsWithDiagnostics(
            [new ResolvedKnowledgeRoot("workspace", sourceRoot, "repo", "/")],
            strict: true);
        var users = result.Documents.Single(document => document.ConceptId == "tables/users");
        var orders = result.Documents.Single(document => document.ConceptId == "tables/orders");

        Assert.Equal("tables/users", users.Id);
        Assert.Equal("tables/users.md", users.VirtualPath);
        Assert.Contains(orders.Edges, edge => edge.Kind == "links_to" && edge.Target == "/tables/users.md" && edge.ToDocumentId == users.Id);
        Assert.Contains(orders.Edges, edge => edge.Kind == "cites" && edge.Target == "https://example.com/okf");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "OKF_RESERVED_FILENAME" && diagnostic.Severity == "warning");
    }

    [Fact]
    public void OkfParser_ReportsStrictFrontmatterDiagnostics()
    {
        var validation = new KnowledgeMarkdownParser().ValidateMarkdown(
            """
            ---
            title: Broken
            this is not yaml
            ---
            # Broken
            """,
            relativePath: "wiki/broken.md");

        Assert.Equal("errors", validation.ValidationState);
        Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == "OKF_FRONTMATTER_INVALID_LINE");
        Assert.Contains(validation.Diagnostics, diagnostic => diagnostic.Code == "OKF_TYPE_MISSING");
    }

    [Fact]
    public async Task PlainMarkdown_IndexesWithH1TitleAndIgnoresAssetLinks()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "notes"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, ".obsidian"));

        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "index.md"),
            """
            # Home Notes

            See [Architecture](notes/arch.md), [Diagram](./diagram.png), and [Config](../appsettings.json).
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "notes", "arch.md"),
            """
            # Architecture Overview

            Plain markdown without frontmatter.
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, ".obsidian", "scratch.md"),
            "# Ignored Obsidian Note\n");

        var workspace = await temp.CreateWorkspaceAsync("Plain Notes", "plain-notes", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);

        Assert.Equal("indexed", summary.State);
        Assert.Equal("ok", summary.ValidationState);
        Assert.Equal(0, summary.ErrorCount);
        Assert.Equal(0, summary.WarningCount);
        Assert.Equal(2, summary.DocumentCount);

        var home = Assert.Single(summary.Documents, d => d.ConceptId == "index");
        var arch = Assert.Single(summary.Documents, d => d.ConceptId == "notes/arch");
        Assert.Equal("Home Notes", home.Title);
        Assert.Equal("Architecture Overview", arch.Title);
        Assert.DoesNotContain(summary.Documents, d => d.RelativePath.Contains(".obsidian", StringComparison.OrdinalIgnoreCase));

        // On-demand strict validation flags plain docs even when the workspace is not strict.
        var strictCheck = knowledgeIndex.ValidateWorkspace(workspace, strict: true);
        Assert.Equal("errors", strictCheck.ValidationState);
        Assert.Contains(strictCheck.Diagnostics, d => d.Code == "OKF_FRONTMATTER_MISSING");
        Assert.Contains(strictCheck.Diagnostics, d => d.Code == "OKF_RESERVED_FILENAME");
    }

    [Fact]
    public void FrontMatter_ParsesCommentsNestedMapsAndStandardYaml()
    {
        var markdown =
            """
            ---
            # Obsidian / Hugo style frontmatter
            title: "External Note"
            tags:
              - notes
              - obsidian
            author:
              name: Alice
              role: engineer
            summary: |
              Line one
              Line two
            ...
            # Ignored Heading Because Title Is Set

            Body text.
            """;

        var loose = new KnowledgeMarkdownParser().ValidateMarkdown(markdown, relativePath: "notes/external.md", strict: false);
        Assert.Equal("ok", loose.ValidationState);
        Assert.Empty(loose.Diagnostics);

        var parsed = Cyberdyne.Markdown.FrontMatter.Parse(markdown, out var body);
        Assert.True(parsed.HasBlock);
        Assert.True(parsed.IsTerminated);
        Assert.Empty(parsed.InvalidLines);
        Assert.Equal("External Note", parsed.GetScalar("title"));
        Assert.Equal(["notes", "obsidian"], parsed.GetList("tags"));
        Assert.Equal("Line one\nLine two", parsed.GetScalar("summary"));
        Assert.Contains("Body text.", body, StringComparison.Ordinal);

        // Strict validation still flags missing OKF type, without false YAML parse errors.
        var strict = new KnowledgeMarkdownParser().ValidateMarkdown(markdown, relativePath: "notes/external.md", strict: true);
        Assert.DoesNotContain(strict.Diagnostics, d => d.Code == "OKF_FRONTMATTER_INVALID_LINE");
        Assert.Contains(strict.Diagnostics, d => d.Code == "OKF_TYPE_MISSING");
    }

    [Fact]
    public void SkillManifest_IndexesAsSkillType()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "skills", "okf-author"));
        File.WriteAllText(Path.Combine(sourceRoot, "skills", "okf-author", "SKILL.md"),
            """
            ---
            name: okf-author
            description: Author OKF concepts.
            ---
            # OKF Author

            Use this skill to author OKF concepts.
            """);

        var result = new KnowledgeMarkdownParser().ParseRootsWithDiagnostics(
            [new ResolvedKnowledgeRoot("workspace", sourceRoot, "repo", "/")],
            strict: true);
        var skill = result.Documents.Single(document => document.ConceptId == "skills/okf-author/SKILL");

        Assert.Equal("skill", skill.Kind);
        Assert.Equal("okf-author", skill.Title);
        Assert.DoesNotContain(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "OKF_TYPE_MISSING" && diagnostic.RelativePath == "skills/okf-author/SKILL.md");
        Assert.DoesNotContain(
            result.Diagnostics,
            diagnostic => diagnostic.Code == "OKF_TITLE_MISSING" && diagnostic.RelativePath == "skills/okf-author/SKILL.md");
    }

    [Fact]
    public void SkillManifest_TypeOptionalByFilename()
    {
        var parser = new KnowledgeMarkdownParser();
        const string manifest =
            """
            ---
            name: okf-author
            description: Author OKF concepts.
            ---
            # OKF Author
            """;

        var asSkill = parser.ValidateMarkdown(manifest, relativePath: "skills/okf-author/SKILL.md");
        Assert.DoesNotContain(asSkill.Diagnostics, diagnostic => diagnostic.Code == "OKF_TYPE_MISSING");

        var asWiki = parser.ValidateMarkdown(manifest, relativePath: "wiki/okf-author.md");
        Assert.Contains(asWiki.Diagnostics, diagnostic => diagnostic.Code == "OKF_TYPE_MISSING");
    }

    [Fact]
    public async Task KnowledgeIndex_SupportsMountedOkfLibraries()
    {
        using var temp = TestDataRoot.Create();
        var personalRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(personalRoot, "notes"));
        File.WriteAllText(Path.Combine(personalRoot, "notes", "today.md"),
            """
            ---
            type: wiki
            title: Today
            description: Personal notes.
            ---
            # Today
            """);

        var sharedRoot = Path.Combine(temp.Root, "shared");
        Directory.CreateDirectory(Path.Combine(sharedRoot, "notes"));
        File.WriteAllText(Path.Combine(sharedRoot, "notes", "today.md"),
            """
            ---
            type: wiki
            title: Shared Today
            description: Shared notes.
            ---
            # Shared Today
            """);

        var workspace = await temp.CreateWorkspaceAsync(
            "Knowledge Project",
            "knowledge-project",
            null,
            new WorkspaceKnowledgeConfig
            {
                Libraries =
                [
                    new WorkspaceKnowledgeLibrary("personal", personalRoot, "/personal", "private", "readwrite", Title: "Personal"),
                    new WorkspaceKnowledgeLibrary("shared", sharedRoot, "/personal", "repo", "readonly", SourceUri: "file://shared", Title: "Shared")
                ]
            });

        var knowledgeIndex = temp.CreateKnowledgeIndex();
        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);
        var personal = summary.Documents.Single(document => document.LibraryKey == "personal");
        var shared = summary.Documents.Single(document => document.LibraryKey == "shared");

        Assert.Equal("indexed", summary.State);
        Assert.Equal(2, summary.Roots.Count);
        Assert.Contains(summary.Roots, root => root.Key == "shared" && root.Mount == "/personal" && root.Access == "readonly");
        Assert.Equal("personal/notes/today", personal.ConceptId);
        Assert.Equal("personal/notes/today.md", personal.VirtualPath);
        Assert.Equal("personal:personal/notes/today", personal.Id);
        Assert.Equal(shared.ConceptId, personal.ConceptId);
        Assert.True(summary.WarningCount > 0);
        Assert.Contains(summary.DiagnosticPreview, diagnostic => diagnostic.Code == "OKF_CONCEPT_COLLISION");

        Assert.NotNull(await knowledgeIndex.GetDocumentDetailAsync(workspace, personal.Id));
        Assert.NotNull(await knowledgeIndex.GetDocumentDetailAsync(workspace, shared.Id));
    }

    [Fact]
    public async Task QueryView_RendersTaskDocuments()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tasks"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "tasks", "review.md"),
            """
            ---
            id: task.review
            type: task
            title: Review Query Views
            status: awaiting-user-review
            priority: 10
            ---
            # Review Query Views

            Confirm the generated query view output.
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "tasks.md"),
            """
            ---
            id: workspace.tasks
            type: view
            title: Current Tasks
            description: Current task documents.
            sources:
              - tasks/review.md
            cyberdyne_resource: cyberdyne://views/tasks
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select
                d.id as document_id,
                null as block_id,
                'document' as selector,
                d.title,
                d.status,
                coalesce(p.value, '0') as priority,
                d.path
              from documents d
              left join document_metadata p
                on p.document_id = d.id and p.key = 'priority'
              where d.kind = 'task'
              order by cast(priority as integer) desc, d.status, d.title
            cyberdyne_row: |
              ## {{title}}

              Status: {{status}}
              Priority: {{priority}}
              Source: `{{path}}`

              {{content}}
            ---
            # Current Tasks
            """);
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        var renderer = new KnowledgeQueryViewRenderer(knowledgeIndex);

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);
        var rendered = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/tasks");
        var resource = await WorkspaceResources.WorkspaceQueryView("tasks", store, renderer, TestHttpContext.ContextFor("knowledge-project"), CancellationToken.None);
        var indexJson = await WorkspaceTools.workspace_index(store, knowledgeIndex, TestHttpContext.ContextFor("knowledge-project"), CancellationToken.None);

        Assert.Contains(summary.QueryViews, queryView => queryView.DocumentId == "workspace.tasks" && queryView.ResourceUri == "cyberdyne://views/tasks");
        Assert.Contains("# Current Tasks", rendered, StringComparison.Ordinal);
        Assert.Contains("Review Query Views", rendered, StringComparison.Ordinal);
        Assert.Contains("awaiting-user-review", rendered, StringComparison.Ordinal);
        Assert.Contains("Confirm the generated query view output.", rendered, StringComparison.Ordinal);
        Assert.Contains("Review Query Views", resource.Text, StringComparison.Ordinal);
        Assert.Contains("cyberdyne://views/tasks", indexJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuerySchema_ExposesPropertiesTagsReferencesAndSearch()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tasks"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tags"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "tags", "frontend.md"), "---\ntype: tag\ntitle: frontend\n---\n# frontend\n");
        File.WriteAllText(Path.Combine(sourceRoot, "tags", "css.md"), "---\ntype: tag\ntitle: css\ncyberdyne_parent: frontend\n---\n# css\n");
        File.WriteAllText(Path.Combine(sourceRoot, "wiki", "spec.md"), "---\ntype: spec\ntitle: Spec\n---\n# Spec\n");
        File.WriteAllText(Path.Combine(sourceRoot, "tasks", "oauth.md"),
            """
            ---
            type: task
            title: Add OAuth
            state: in_progress
            labels: [alpha, beta]
            tags: [css]
            spec: /wiki/spec.md
            ---
            # Add OAuth

            The zebra crossing.
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "board.md"),
            """
            ---
            type: view
            title: Board
            cyberdyne_resource: cyberdyne://views/board
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select c.concept as document_id, null as block_id, 'none' as selector, c.title, c.path,
                (select value from properties p where p.concept = c.concept and p.name = 'state') as state,
                (select value from properties p where p.concept = c.concept and p.name = 'labels' and p.ordinal = 1) as second_label,
                (select tag || '<' || parent_tag from tags t where t.concept = c.concept) as tag,
                (select count(*) from links l where l.from_concept = c.concept and l.kind = 'references' and l.label = 'spec' and l.resolved) as refs,
                (select count(*) from search s where s.text match 'zebra' and s.concept = c.concept) as hits,
                (select count(*) from claims) + (select count(*) from comments) + (select count(*) from asks) as local
              from concepts c
              where c.type = 'task'
            cyberdyne_row: "ROW {{title}} state={{state}} label={{second_label}} tag={{tag}} refs={{refs}} hits={{hits}} local={{local}} path={{path}}"
            ---
            # Board
            """);
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        var renderer = new KnowledgeQueryViewRenderer(knowledgeIndex);

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);
        var rendered = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/board");

        Assert.DoesNotContain(summary.DiagnosticPreview, diagnostic => diagnostic.Code == "VIEW_RAW_TABLE");
        Assert.Contains("ROW Add OAuth state=in_progress label=beta tag=css<frontend refs=1 hits=1 local=0", rendered, StringComparison.Ordinal);
        Assert.Contains("tasks/oauth.md", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryView_OnRawIndexTable_GetsWarning()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        File.WriteAllText(Path.Combine(sourceRoot, "raw.md"),
            """
            ---
            type: view
            title: Raw
            cyberdyne_view: sqlite
            cyberdyne_query: select id as document_id from documents
            ---
            # Raw
            """);
        var store = temp.CreateStore();
        var workspace = await store.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);

        var summary = await temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace);

        var diagnostic = Assert.Single(summary.DiagnosticPreview, diagnostic => diagnostic.Code == "VIEW_RAW_TABLE");
        Assert.Equal("warning", diagnostic.Severity);
        Assert.Contains("'documents'", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuerySnapshotView_RendersFromFrontMatter()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tasks"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "tasks", "review.md"),
            """
            ---
            type: task
            title: Review Query Snapshots
            status: active
            priority: 10
            ---
            # Review Query Snapshots

            Confirm query snapshot views render through Cyberdyne.
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "active-tasks.md"),
            """
            ---
            type: view
            title: Active Tasks
            description: Query snapshot of active task documents.
            status: generated
            cyberdyne_resource: cyberdyne://views/active-tasks
            sources:
              - tasks/review.md
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select
                d.id as document_id,
                null as block_id,
                'document' as selector,
                d.title,
                d.status
              from documents d
              where d.kind = 'task'
              order by d.title
            cyberdyne_row: |
              ## {{title}}

              Status: {{status}}

              {{content}}
            ---
            # Active Tasks

            _Last refreshed: 2026-06-14T00:00:00Z._

            - Old snapshot content for Markdown-only clients.
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var knowledgeIndex = temp.CreateKnowledgeIndex();
        var renderer = new KnowledgeQueryViewRenderer(knowledgeIndex);

        var summary = await knowledgeIndex.RebuildWorkspaceAsync(workspace);
        var rendered = await renderer.RenderByResourceAsync(workspace, "cyberdyne://views/active-tasks");
        var sourceDetail = await knowledgeIndex.GetDocumentDetailAsync(workspace, "views/active-tasks");

        Assert.Contains(summary.Documents, document => document.Id == "views/active-tasks" && document.Kind == "view");
        Assert.Contains(summary.QueryViews, queryView => queryView.DocumentId == "views/active-tasks" && queryView.ResourceUri == "cyberdyne://views/active-tasks");
        Assert.Contains("# Active Tasks", rendered, StringComparison.Ordinal);
        Assert.Contains("Review Query Snapshots", rendered, StringComparison.Ordinal);
        Assert.Contains("Confirm query snapshot views render through Cyberdyne.", rendered, StringComparison.Ordinal);
        Assert.NotNull(sourceDetail);
        Assert.Contains("Old snapshot content", sourceDetail!.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryView_RejectsMutationQueries()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "views", "unsafe.md"),
            """
            ---
            id: views.unsafe
            type: view
            title: Unsafe Query View
            cyberdyne_view: sqlite
            cyberdyne_query: delete from documents
            ---
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var renderer = new KnowledgeQueryViewRenderer(temp.CreateKnowledgeIndex());

        var rendered = await renderer.RenderByIdAsync(workspace, "views.unsafe");

        Assert.Contains("only one read-only SELECT/CTE statement is allowed", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryView_CapsRowsFromUnboundedQuery()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "views", "endless.md"),
            """
            ---
            id: views.endless
            type: view
            title: Endless Rows
            cyberdyne_view: sqlite
            cyberdyne_query: with recursive c(x) as (select 1 union all select x + 1 from c) select x, 'none' as selector from c
            cyberdyne_row: "row {{x}}"
            ---
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var renderer = new KnowledgeQueryViewRenderer(temp.CreateKnowledgeIndex());

        var rendered = await renderer.RenderByIdAsync(workspace, "views.endless");

        Assert.Contains($"row {KnowledgeQueryViewRenderer.MaxRows}", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain($"row {KnowledgeQueryViewRenderer.MaxRows + 1}", rendered, StringComparison.Ordinal);
        Assert.Contains($"Showing the first {KnowledgeQueryViewRenderer.MaxRows} rows", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryView_InterruptsQueryThatNeverYieldsARow()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "views", "spin.md"),
            """
            ---
            id: views.spin
            type: view
            title: Spin
            cyberdyne_view: sqlite
            cyberdyne_query: with recursive c(x) as (select 1 union all select x + 1 from c) select count(*) as n from c
            ---
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var renderer = new KnowledgeQueryViewRenderer(temp.CreateKnowledgeIndex());

        var rendered = await renderer.RenderByIdAsync(workspace, "views.spin");

        Assert.Contains("Query view was stopped after", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryView_SupportsSelectorModes()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "task.md"),
            """
            ---
            id: task.selector
            type: task
            title: Selector Task
            status: active
            ---
            # Selector Task

            Render this selected document.
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "selectors.md"),
            """
            ---
            id: views.selectors
            type: view
            title: Selector Query View
            cyberdyne_view: sqlite
            cyberdyne_query: |
              select 'document' as label, d.id as document_id, 'document' as selector
              from documents d where d.id = 'task.selector'
              union all
              select 'preview' as label, d.id as document_id, 'preview' as selector
              from documents d where d.id = 'task.selector'
              union all
              select 'none' as label, d.id as document_id, 'none' as selector
              from documents d where d.id = 'task.selector'
            cyberdyne_row: "{{label}}: {{content}}"
            ---
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var renderer = new KnowledgeQueryViewRenderer(temp.CreateKnowledgeIndex());

        var rendered = await renderer.RenderByIdAsync(workspace, "views.selectors");

        Assert.Contains("document:", rendered, StringComparison.Ordinal);
        Assert.Contains("# Selector Task", rendered, StringComparison.Ordinal);
        Assert.Contains("preview: # Selector Task", rendered, StringComparison.Ordinal);
        Assert.Contains("none:", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeIndex_ReportsDuplicateDocumentIds()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
        File.WriteAllText(Path.Combine(sourceRoot, "first.md"),
            """
            ---
            id: wiki.duplicate
            ---
            # First
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "wiki", "second.md"),
            """
            ---
            id: wiki.duplicate
            ---
            # Second
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);

        var summary = await temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace);

        Assert.Equal("invalid", summary.State);
        Assert.Contains("Duplicate Markdown document id", summary.Reason!, StringComparison.Ordinal);
        Assert.Contains("first.md", summary.Reason!, StringComparison.Ordinal);
        Assert.Contains("wiki/second.md", summary.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeIndex_RetrievesDocumentDetails()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        WriteKnowledgeFixture(sourceRoot, sourceBlockHash: null);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);

        var service = temp.CreateKnowledgeIndex();
        await service.RebuildWorkspaceAsync(workspace);

        var detail = await service.GetDocumentDetailAsync(workspace, "views.mcp.summary");
        Assert.NotNull(detail);
        Assert.Equal("views.mcp.summary", detail!.Id);
        Assert.Equal("view", detail.Kind);
        Assert.Equal("MCP Summary", detail.Title);
        Assert.Equal("generated", detail.Status);
        Assert.Contains("# MCP Summary", detail.Content, StringComparison.Ordinal);
        Assert.Contains(detail.OutgoingEdges, e => e.ToDocumentId == "wiki.mcp.resources");
    }

    [Fact]
    public async Task KnowledgeIndex_ListsDeadLinks()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "source.md"),
            """
            ---
            id: doc.source
            title: Source Doc
            ---
            # Source

            See [Target](target.md), [Missing](missing.md), and [[missing-wiki|Missing Wiki]].
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "target.md"),
            """
            ---
            id: doc.target
            ---
            # Target
            """);

        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var index = temp.CreateKnowledgeIndex();
        await index.RebuildWorkspaceAsync(workspace);

        var deadLinks = await index.GetDeadLinksAsync(workspace);

        Assert.Equal(2, deadLinks.Count);
        Assert.All(deadLinks, link => Assert.Equal("doc.source", link.FromDocumentId));
        Assert.Contains(deadLinks, link => link.Target == "missing.md" && link.Label == "Missing");
        Assert.Contains(deadLinks, link => link.Target == "missing-wiki" && link.Label == "Missing Wiki");
    }

    [Fact]
    public async Task KnowledgeDocumentView_ExposesLinkPreviews()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "source.md"),
            """
            ---
            id: doc.source
            title: Source
            ---
            # Source

            See [Target](target.md).
            """);
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "target.md"),
            """
            ---
            id: doc.target
            title: Target
            status: active
            ---
            # Target

            Preview text. ^target-preview
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var index = temp.CreateKnowledgeIndex();
        await index.RebuildWorkspaceAsync(workspace);

        var view = await new KnowledgeDocumentContentService(index).ReadAsync(
            workspace,
            "doc.source",
            "knowledge-project",
            "",
            "");

        Assert.NotNull(view);
        var preview = Assert.Single(view!.LinkPreviews);
        Assert.Equal("target.md", preview.Target);
        Assert.Equal("doc.target", preview.DocumentId);
        Assert.Equal("Target", preview.Title);
        Assert.Contains("Preview text.", preview.Preview!, StringComparison.Ordinal);
        Assert.Contains("class=\"knowledge-link resolved\"", view.RenderedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeDocumentView_NeutralizesScriptLinks()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "source.md"),
            """
            ---
            id: doc.source
            title: Source
            ---
            # Source

            [plain](javascript:alert(1))
            [titled](javascript:alert(2) "title")
            [entity](java&#115;cript:alert(3))
            [data](data:text/html;base64,PHNjcmlwdD4=)
            <javascript:alert(4)>
            [safe](https://example.com/page)
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var index = temp.CreateKnowledgeIndex();
        await index.RebuildWorkspaceAsync(workspace);

        var view = await new KnowledgeDocumentContentService(index).ReadAsync(
            workspace,
            "doc.source",
            "knowledge-project",
            "",
            "");

        Assert.NotNull(view);
        Assert.DoesNotContain("href=\"javascript", view!.RenderedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"data:", view.RenderedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://example.com/page\"", view.RenderedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KnowledgeDocumentView_DropsGenericAttributeEventHandlers()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "source.md"),
            """
            ---
            id: doc.source
            title: Source
            ---
            # Source {onmouseover=alert(1)}

            ![img](https://invalid.example/x.png){onerror=alert(2)}
            [link](https://example.com){onclick=alert(3)}
            """);
        var workspace = await temp.CreateWorkspaceAsync("Knowledge Project", "knowledge-project", sourceRoot);
        var index = temp.CreateKnowledgeIndex();
        await index.RebuildWorkspaceAsync(workspace);

        var view = await new KnowledgeDocumentContentService(index).ReadAsync(
            workspace,
            "doc.source",
            "knowledge-project",
            "",
            "");

        Assert.NotNull(view);
        Assert.DoesNotContain("onmouseover=\"", view!.RenderedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror=\"", view.RenderedHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick=\"", view.RenderedHtml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TagParser_MergesTagsAndTopicsAndDedupes()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        File.WriteAllText(Path.Combine(sourceRoot, "guide.md"),
            """
            ---
            type: wiki
            title: Guide
            tags: [Alpha, beta]
            topics: [beta, gamma]
            ---
            # Guide
            """);

        var doc = new KnowledgeMarkdownParser().ParseDirectory(sourceRoot)
            .Single(document => document.ConceptId == "guide");

        Assert.Equal(3, doc.Tags.Count);
        Assert.Contains("Alpha", doc.Tags);
        Assert.Contains("gamma", doc.Tags);
        Assert.Equal(1, doc.Tags.Count(tag => string.Equals(tag, "beta", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void TagGraph_BuildsParentTreeAndDefaultTags()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        Directory.CreateDirectory(Path.Combine(sourceRoot, "tags"));
        File.WriteAllText(Path.Combine(sourceRoot, "tags", "frontend.md"),
            """
            ---
            type: tag
            title: Frontend
            ---
            # Frontend
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "tags", "css.md"),
            """
            ---
            type: tag
            title: CSS
            cyberdyne_parent: frontend
            ---
            # CSS
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "guide.md"),
            """
            ---
            type: wiki
            title: Guide
            tags: [css, loose-default]
            ---
            # Guide
            """);

        var documents = new KnowledgeMarkdownParser().ParseDirectory(sourceRoot);
        var model = KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Name);

        Assert.Equal(3, model.TagCount);
        Assert.Equal(2, model.DocumentedTagCount);
        Assert.Equal(1, model.DefaultTagCount);
        Assert.Equal(1, model.TaggedItemCount);

        var frontend = model.Roots.Single(node => node.Tag.Key == "frontend");
        var child = Assert.Single(frontend.Children);
        Assert.Equal("css", child.Tag.Key);
        Assert.Equal(1, frontend.TotalItemCount);
        Assert.Contains(child.Tag.Items, item => item.Title == "Guide");

        var loose = model.Roots.Single(node => node.Tag.Key == "loose-default");
        Assert.False(loose.Tag.HasDocument);
    }

    [Fact]
    public void TagGraph_SortsByNameCountAndManualOrder()
    {
        var documents = new List<KnowledgeDocument>
        {
            MakeTagDoc("tags/apple", "Apple", order: 3),
            MakeTagDoc("tags/banana", "Banana", order: 1),
            MakeTagDoc("tags/cherry", "Cherry", order: 2),
            MakeItemDoc("one", "One", "banana"),
            MakeItemDoc("two", "Two", "banana"),
            MakeItemDoc("three", "Three", "cherry")
        };

        var byName = KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Name).Roots.Select(node => node.Tag.Key).ToArray();
        Assert.Equal("apple,banana,cherry", string.Join(',', byName));

        var byOrder = KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Order).Roots.Select(node => node.Tag.Key).ToArray();
        Assert.Equal("banana,cherry,apple", string.Join(',', byOrder));

        var byCount = KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Count).Roots.Select(node => node.Tag.Key).ToArray();
        Assert.Equal("banana,cherry,apple", string.Join(',', byCount));
    }

    [Fact]
    public void TagGraph_BreaksParentCyclesWithoutLooping()
    {
        var documents = new List<KnowledgeDocument>
        {
            MakeTagDoc("tags/alpha", "Alpha", parent: "beta"),
            MakeTagDoc("tags/beta", "Beta", parent: "alpha")
        };

        var model = KnowledgeTagGraph.Build(documents, KnowledgeTagSort.Name);
        var keys = FlattenTagKeys(model.Roots);

        Assert.Equal(2, model.TagCount);
        Assert.Equal(2, keys.Count);
        Assert.Contains("alpha", keys);
        Assert.Contains("beta", keys);
    }

    [Fact]
    public void KnowledgeParser_SkipsFencedLinksAndTreatsFileUrisAsExternal()
    {
        using var temp = TestDataRoot.Create();
        var sourceRoot = temp.CreateKnowledgeRoot();
        File.WriteAllText(Path.Combine(sourceRoot, "README.md"),
            """
            # Example

            ```md
            See [Escaping](../wiki/mcp-resources.md).
            See [[wiki.mcp.resources#^mcp-resource-view]].
            ```

            Real citation: [Code](file:///C:/code/cyberdyne/Program.cs).
            """);

        var result = new KnowledgeMarkdownParser().ParseRootsWithDiagnostics(
            [new ResolvedKnowledgeRoot(WorkspaceKnowledgeRoots.FallbackRootKey, sourceRoot, "repo", "/")]);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "LINK_ESCAPES_ROOT" or "LINK_UNRESOLVED");
        var readme = result.Documents.Single(d => d.RelativePath == "README.md");
        Assert.Contains(readme.Edges, e => e.Kind == "cites" && e.Target == "file:///C:/code/cyberdyne/Program.cs");
    }

    [Fact]
    public async Task KnowledgeIndex_InheritsGlobalKbAcrossWorkspaces()
    {
        using var temp = TestDataRoot.Create();
        var storage = new CyberdyneStorageOptions(temp.Root);
        var globalSkillsDir = Path.Combine(storage.GlobalKbRoot, "skills");
        Directory.CreateDirectory(globalSkillsDir);
        await File.WriteAllTextAsync(Path.Combine(globalSkillsDir, "code-review.md"),
            """
            ---
            type: skill
            title: Global Code Review
            description: Shared review checklist across workspaces.
            status: active
            ---
            # Global Code Review

            Check tests and docs.
            """);

        var repoA = Path.Combine(temp.Root, "repo-a");
        var repoB = Path.Combine(temp.Root, "repo-b");
        Directory.CreateDirectory(repoA);
        Directory.CreateDirectory(repoB);
        await File.WriteAllTextAsync(Path.Combine(repoA, "README.md"), "# Repo A\n");
        await File.WriteAllTextAsync(Path.Combine(repoB, "README.md"), "# Repo B\n");

        var store = temp.CreateStore();
        var wsA = await store.CreateWorkspaceAsync("Repo A", "repo-a", repoA);
        var wsB = await store.CreateWorkspaceAsync("Repo B", "repo-b", repoB);
        var knowledge = new KnowledgeIndexService(storage);

        var indexA = await knowledge.RebuildWorkspaceAsync(wsA);
        var indexB = await knowledge.RebuildWorkspaceAsync(wsB);

        Assert.Contains(indexA.Roots, r => r.Key == WorkspaceKnowledgeRoots.GlobalRootKey && r.Mount == WorkspaceKnowledgeRoots.GlobalMount);
        Assert.Contains(indexB.Roots, r => r.Key == WorkspaceKnowledgeRoots.GlobalRootKey && r.Mount == WorkspaceKnowledgeRoots.GlobalMount);
        Assert.Contains(indexA.Documents, d => d.LibraryKey == "global" && d.Kind == "skill" && d.Title == "Global Code Review");
        Assert.Contains(indexB.Documents, d => d.LibraryKey == "global" && d.Kind == "skill" && d.Title == "Global Code Review");

        var globalSkillDoc = indexA.Documents.Single(d => d.LibraryKey == "global" && d.Kind == "skill");
        var detail = await knowledge.GetDocumentDetailAsync(wsA, globalSkillDoc.Id);
        Assert.NotNull(detail);
        Assert.Contains("Check tests and docs.", detail!.Content, StringComparison.Ordinal);
    }

    private static void WriteKnowledgeFixture(string sourceRoot, string? sourceBlockHash)
    {
        Directory.CreateDirectory(Path.Combine(sourceRoot, "wiki"));
        Directory.CreateDirectory(Path.Combine(sourceRoot, "views"));
        File.WriteAllText(Path.Combine(sourceRoot, "wiki", "mcp-resources.md"),
            """
            ---
            id: wiki.mcp.resources
            type: wiki
            title: MCP Resources
            status: active
            ---
            ## MCP Resources

            MCP resources can expose workspace views. ^mcp-resource-view
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "mcp-summary.md"),
            $$"""
            ---
            id: views.mcp.summary
            type: view
            title: MCP Summary
            status: generated
            sources:
              - wiki.mcp.resources
            generated:
              at: 2026-06-10T12:00:00Z
              by: kb.distill/v1
              inputs:
                - id: wiki.mcp.resources#^mcp-resource-view
                  hash: {{sourceBlockHash ?? "sha256:unknown"}}
            ---
            # MCP Summary

            Distilled from [MCP Resources](../wiki/mcp-resources.md).
            """);
        File.WriteAllText(Path.Combine(sourceRoot, "views", "build-plugin.md"),
            """
            ---
            id: views.build-plugin
            type: view
            title: Build Plugin
            description: Give an agent enough context to build the plugin.
            sources:
              - views.mcp.summary
            cyberdyne_view: sqlite
            cyberdyne_query: "select id as document_id, null as block_id, 'preview' as selector, title from documents where id = 'views.mcp.summary'"
            ---
            # Build Plugin Query View
            """);
    }

    private static KnowledgeDocument MakeTagDoc(string conceptId, string title, string? parent = null, int? order = null)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = "tag",
            ["title"] = title
        };
        if (parent is not null)
        {
            metadata["cyberdyne_parent"] = parent;
        }
        if (order is not null)
        {
            metadata["cyberdyne_order"] = order.Value.ToString();
        }

        return new KnowledgeDocument(
            conceptId,
            "workspace",
            conceptId + ".md",
            "tag",
            title,
            "active",
            "hash",
            DateTimeOffset.UnixEpoch,
            metadata,
            [],
            null)
        {
            ConceptId = conceptId
        };
    }

    private static KnowledgeDocument MakeItemDoc(string conceptId, string title, params string[] tags) =>
        new KnowledgeDocument(
            conceptId,
            "workspace",
            conceptId + ".md",
            "wiki",
            title,
            "active",
            "hash",
            DateTimeOffset.UnixEpoch,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            [],
            null)
        {
            ConceptId = conceptId,
            Tags = tags
        };

    private static IReadOnlyList<string> FlattenTagKeys(IReadOnlyList<KnowledgeTagNode> nodes)
    {
        var keys = new List<string>();

        void Walk(IReadOnlyList<KnowledgeTagNode> current)
        {
            foreach (var node in current)
            {
                keys.Add(node.Tag.Key);
                Walk(node.Children);
            }
        }

        Walk(nodes);
        return keys;
    }
}
