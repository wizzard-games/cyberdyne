using System.ComponentModel;
using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

[McpServerToolType]
public sealed class WorkspaceTools
{
    [McpServerTool]
    // Claude Code defers MCP tools behind a search step. Agents call this one first, so it loads upfront.
    [McpMeta("anthropic/alwaysLoad", true)]
    [Description("Returns a compact index of the current Cyberdyne workspace and available cyberdyne:// resources.")]
    public static async Task<string> workspace_index(
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return JsonSerializer.Serialize(new { error = "workspace_not_found", workspaceKey });
        }

        var knowledge = await knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        var onboarding = await WorkspaceOnboardingProfile.ReadAsync(workspace, cancellationToken);
        var resources = new List<string>(McpCatalog.Resources.DefaultIndexResources);
        // Query Snapshot Views fold into the one resource list; profile-only extras follow.
        resources.AddRange(knowledge.QueryViews
            .Select(queryView => queryView.ResourceUri)
            .Where(resourceUri => !string.IsNullOrWhiteSpace(resourceUri))!);
        resources.AddRange(onboarding.Resources);

        return JsonSerializer.Serialize(new
        {
            workspace = new { workspace.Key, workspace.Name, workspace.RootPath },
            onboarding = new
            {
                onboarding.Intro,
                guidance = string.IsNullOrWhiteSpace(onboarding.Body) ? null : onboarding.Body
            },
            resources = resources.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            tools = McpCatalog.AllToolNames,
            knowledge = KnowledgeIndexBrief.Create(knowledge)
        }, CyberdyneJson.Compact);
    }

    [McpServerTool(ReadOnly = true, UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeValidationResult))]
    [Description("Validates Markdown or the entire current workspace against OKF Knowledge rules without changing workspace state. Pass markdown to validate a single document, or omit markdown to validate the whole workspace. Defaults to strict=true so OKF compliance can be checked at will even in non-strict workspaces.")]
    public static async Task<KnowledgeValidationResult> knowledge_validate(
        WorkspaceStore store,
        KnowledgeIndexService knowledgeIndex,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Optional Markdown content to validate. Omit to validate the entire workspace on disk.")] string? markdown = null,
        [Description("Optional concept id or relative path (e.g. 'wiki/guide') when validating a single markdown document.")] string? target = null,
        [Description("When true (default), enforces strict OKF rules (frontmatter, type, title, reserved filenames). When false, checks structural rules only.")] bool strict = true)
    {
        if (markdown is not null)
        {
            return knowledgeIndex.ValidateMarkdown(markdown, target, strict);
        }

        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return new KnowledgeValidationResult(
                "fatal",
                1,
                0,
                0,
                0,
                [new KnowledgeDiagnostic("WORKSPACE_NOT_FOUND", "fatal", $"Workspace '{workspaceKey}' was not found.", WorkspaceKnowledgeRoots.FallbackRootKey, null, null, null, null, "workspace", null)]);
        }

        return knowledgeIndex.ValidateWorkspace(workspace, strict);
    }

    [McpServerTool(UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeMutationResult))]
    [Description("Creates or overwrites a Markdown document in a read-write Knowledge library (e.g. 'kb', 'global', or a mounted shared library). Validates before writing and rebuilds the workspace index.")]
    public static async Task<KnowledgeMutationResult> knowledge_write(
        [Description("Target library key (see cyberdyne://knowledge/index roots, e.g. 'kb' or 'global').")] string libraryKey,
        [Description("Relative path ending in '.md' inside the target library (e.g. 'wiki/notes.md').")] string relativePath,
        [Description("Full Markdown content.")] string markdown,
        WorkspaceStore store,
        KnowledgeMutationService mutations,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Optional override for strict OKF validation on this write. Defaults to the workspace's strict validation setting.")] bool? strict = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: $"Workspace '{workspaceKey}' was not found.");
        }

        return await mutations.WriteAsync(workspace, libraryKey, relativePath, markdown, cancellationToken, strict: strict);
    }

    [McpServerTool(UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeMutationResult))]
    [Description("Applies targeted oldText -> newText replacements to an existing Markdown document in a read-write Knowledge library. Each oldText must match uniquely. Validates before writing and rebuilds the workspace index.")]
    public static async Task<KnowledgeMutationResult> knowledge_patch(
        [Description("Target library key (e.g. 'kb' or 'global').")] string libraryKey,
        [Description("Relative path ending in '.md' inside the target library.")] string relativePath,
        [Description("Ordered list of exact oldText -> newText replacements to apply.")] KnowledgePatchEdit[] edits,
        WorkspaceStore store,
        KnowledgeMutationService mutations,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Optional override for strict OKF validation on this patch. Defaults to the workspace's strict validation setting.")] bool? strict = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: $"Workspace '{workspaceKey}' was not found.");
        }

        return await mutations.PatchAsync(workspace, libraryKey, relativePath, edits, cancellationToken, strict: strict);
    }

    [McpServerTool(Destructive = true, UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeMutationResult))]
    [Description("Deletes an existing Markdown document from a read-write Knowledge library and rebuilds the workspace index.")]
    public static async Task<KnowledgeMutationResult> knowledge_delete(
        [Description("Target library key (e.g. 'kb' or 'global').")] string libraryKey,
        [Description("Relative path ending in '.md' inside the target library.")] string relativePath,
        WorkspaceStore store,
        KnowledgeMutationService mutations,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: $"Workspace '{workspaceKey}' was not found.");
        }

        return await mutations.DeleteAsync(workspace, libraryKey, relativePath, cancellationToken);
    }

    [McpServerTool(UseStructuredContent = true, OutputSchemaType = typeof(KnowledgeSuggestionCreateResult))]
    [Description("Proposes a Knowledge write, targeted patch, or delete for human preview and one-click accept/reject in the Cyberdyne UI. Provide exactly one of: markdown, edits, or delete=true.")]
    public static async Task<KnowledgeSuggestionCreateResult> knowledge_suggest(
        [Description("Target library key (e.g. 'kb' or 'global').")] string libraryKey,
        [Description("Relative path ending in '.md' inside the target library.")] string relativePath,
        WorkspaceStore store,
        KnowledgeSuggestionStore suggestions,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Short summary or rationale shown to the reviewer.")] string? summary = null,
        [Description("Full OKF Markdown content for a suggested create/overwrite.")] string? markdown = null,
        [Description("Targeted oldText -> newText replacements for a suggested patch.")] KnowledgePatchEdit[]? edits = null,
        [Description("Set true to suggest deleting the target document.")] bool delete = false,
        [Description("Optional author or agent name.")] string? author = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, cancellationToken);
        if (workspace is null)
        {
            return new KnowledgeSuggestionCreateResult(false, Error: $"Workspace '{workspaceKey}' was not found.");
        }

        return await suggestions.CreateAsync(
            workspace,
            libraryKey,
            relativePath,
            markdown: markdown,
            edits: edits,
            delete: delete,
            summary: summary,
            author: author,
            cancellationToken: cancellationToken);
    }
}
