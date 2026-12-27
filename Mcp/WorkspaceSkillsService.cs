using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

/// <summary>
/// Summary of an indexed workspace skill for UI display.
/// </summary>
public sealed record WorkspaceSkillSummary(
    string Name,
    string? Description,
    string ConceptId,
    string LibraryKey,
    string Path,
    string SkillUri);

/// <summary>
/// Serves workspace-indexed Agent Skills (<c>SKILL.md</c> directories) over the standard
/// MCP Skills extension (<c>io.modelcontextprotocol/skills</c>, SEP-2640).
/// </summary>
public sealed class WorkspaceSkillsService(
    KnowledgeIndexService knowledge,
    KnowledgeTransclusionService? transclusion = null)
{
    /// <summary>
    /// The built-in entry skill. It is served only when no kb skill is named <c>cyberdyne</c>, so a workspace or the
    /// Global kb can replace it.
    /// </summary>
    public static readonly McpServerSkillPackage DefaultEntrySkill = McpServerSkillPackage.Create(
        [McpServerSkillFile.FromText(SkillsProtocol.SkillFileName, DefaultEntrySkillMarkdown, mimeType: null)],
        options: null);

    private const string DefaultEntrySkillMarkdown =
        """
        ---
        name: cyberdyne
        description: Start here in a Cyberdyne workspace. Says how to find the work and how to write a Knowledge doc. Use at the start of work in a repo that has a cyberdyne MCP server, and before you write to the kb.
        ---
        # Cyberdyne

        Cyberdyne holds this workspace's Knowledge (Markdown docs) and its Tasks, over the `cyberdyne` MCP server.

        ## Start

        1. Call `workspace_index`. It shows the workspace, its resources, and what waits on the user.
        2. Read only the resources your task needs. A doc at `/wiki/notes.md` is `cyberdyne://knowledge/concepts/<libraryKey>/wiki/notes`.
        3. Load another skill from this server when its description fits your task.

        ## Write a doc

        - Write with `knowledge_write` or `knowledge_patch`. Check a draft with `knowledge_validate`.
        - Start with frontmatter: `type`, `title`, `description`.
        - Link with a path from the kb root: `[Notes](/wiki/notes.md)`.
        - Put one concept in one file.

        This is the built-in default. A skill named `cyberdyne` in the workspace or Global kb replaces it.

        """;

    public async Task<IReadOnlyList<McpServerSkillPackage>> LoadPackagesAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        var packages = (await LoadKbSkillsAsync(workspace, cancellationToken)).Select(skill => skill.Package).ToList();

        // After the kb skills, so a kb skill named cyberdyne (and so the same URI) wins.
        if (!packages.Any(package => package.Skill.ProtocolSkill?.Uri == DefaultEntrySkill.Skill.ProtocolSkill?.Uri))
        {
            packages.Add(DefaultEntrySkill);
        }

        return packages
            .OrderBy(p => p.Skill.ProtocolSkill?.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The kb skills that are served, so the UI never shows one that another overrides.</summary>
    public async Task<IReadOnlyList<WorkspaceSkillSummary>> ListSkillSummariesAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default) =>
        (await LoadKbSkillsAsync(workspace, cancellationToken))
            .Select(skill => new WorkspaceSkillSummary(
                skill.Package.Skill.ProtocolSkill!.Name!,
                string.IsNullOrWhiteSpace(skill.Record.Description) ? null : skill.Record.Description,
                skill.Record.ConceptId,
                skill.Record.LibraryKey,
                skill.Record.Path,
                skill.Package.Skill.ProtocolSkill.Uri))
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Loads one skill for each name. The workspace's libraries come first, in their configured order, and the
    /// Global kb last, so a workspace skill always overrides a Global one (decision 0003).
    /// </summary>
    private async Task<IReadOnlyList<(KnowledgeSkillRecord Record, McpServerSkillPackage Package)>> LoadKbSkillsAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var records = await knowledge.ListSkillsAsync(workspace, cancellationToken);
        var skills = new List<(KnowledgeSkillRecord, McpServerSkillPackage)>();
        var seenUris = new HashSet<string>(StringComparer.Ordinal);

        var roots = WorkspaceKnowledgeRoots.Resolve(workspace, knowledge.GlobalKbRoot)
            .OrderBy(root => WorkspaceKnowledgeRoots.IsGlobal(root, knowledge.GlobalKbRoot));
        foreach (var (root, record) in roots.SelectMany(root => records
            .Where(record => string.Equals(record.LibraryKey, root.Key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(record => record.Path, StringComparer.OrdinalIgnoreCase)
            .Select(record => (root, record))))
        {
            var fullPath = Path.GetFullPath(Path.Combine(root.Path, record.Path));
            if (!WorkspaceKnowledgeRoots.IsWithinRoot(root.Path, fullPath)
                || !string.Equals(Path.GetFileName(fullPath), SkillsProtocol.SkillFileName, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullPath))
            {
                continue;
            }

            var skillDir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(skillDir))
            {
                continue;
            }

            try
            {
                var package = await BuildSkillPackageAsync(workspace, record, fullPath, skillDir, cancellationToken);
                var uri = package.Skill.ProtocolSkill?.Uri;
                if (!string.IsNullOrWhiteSpace(uri) && seenUris.Add(uri))
                {
                    skills.Add((record, package));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                // Skip malformed or unreadable skill directories so one bad doc never breaks skills/list.
            }
        }

        return skills;
    }

    public static void ConfigureSkills(McpSkillsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.ListSkillsHandler = async (request, cancellationToken) =>
        {
            var workspace = await ResolveWorkspaceAsync(request.Services, cancellationToken);
            if (workspace is null)
            {
                return new ListSkillsResult { Skills = [] };
            }

            var skillsService = request.Services!.GetRequiredService<WorkspaceSkillsService>();
            var packages = await skillsService.LoadPackagesAsync(workspace, cancellationToken);
            var skills = packages
                .Select(p => p.Skill.ProtocolSkill)
                .OfType<Skill>()
                .ToList();
            return new ListSkillsResult { Skills = skills };
        };

        options.GetSkillHandler = async (request, cancellationToken) =>
        {
            var requestedUri = request.Params?.Uri;
            if (string.IsNullOrWhiteSpace(requestedUri))
            {
                throw new McpProtocolException("Skill URI is required.", McpErrorCode.InvalidParams);
            }

            var workspace = await ResolveWorkspaceAsync(request.Services, cancellationToken);
            if (workspace is null)
            {
                throw new McpProtocolException($"Skill '{requestedUri}' was not found.", McpErrorCode.InvalidParams);
            }

            var skillsService = request.Services!.GetRequiredService<WorkspaceSkillsService>();
            var packages = await skillsService.LoadPackagesAsync(workspace, cancellationToken);
            var match = packages
                .Select(p => p.Skill.ProtocolSkill)
                .OfType<Skill>()
                .FirstOrDefault(skill => string.Equals(skill.Uri, requestedUri, StringComparison.Ordinal));
            if (match is null)
            {
                throw new McpProtocolException($"Skill '{requestedUri}' was not found.", McpErrorCode.InvalidParams);
            }

            return new GetSkillResult { Skill = match };
        };
    }

    /// <summary>
    /// Serves <c>resources/read</c> requests targeting a skill's <c>SKILL.md</c> or supporting files
    /// from the current workspace's authored <see cref="McpServerSkillPackage"/>s.
    /// </summary>
    public static McpRequestFilter<ReadResourceRequestParams, ReadResourceResult> CreateSkillResourceReadFilter() =>
        next => async (request, cancellationToken) =>
        {
            var uri = request.Params?.Uri;
            if (!string.IsNullOrWhiteSpace(uri)
                && uri.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
            {
                var workspace = await ResolveWorkspaceAsync(request.Services, cancellationToken);
                if (workspace is not null)
                {
                    var skillsService = request.Services!.GetRequiredService<WorkspaceSkillsService>();
                    var packages = await skillsService.LoadPackagesAsync(workspace, cancellationToken);
                    foreach (var package in packages)
                    {
                        var resource = package.Resources.FirstOrDefault(r =>
                            string.Equals(r.ProtocolResource?.Uri, uri, StringComparison.Ordinal));
                        if (resource is not null)
                        {
                            return await resource.ReadAsync(request, cancellationToken);
                        }
                    }
                }
            }

            return await next(request, cancellationToken);
        };

    private async Task<McpServerSkillPackage> BuildSkillPackageAsync(
        WorkspaceRecord workspace,
        KnowledgeSkillRecord record,
        string skillFilePath,
        string skillDir,
        CancellationToken cancellationToken)
    {
        if (transclusion is null)
        {
            return McpServerSkillPackage.CreateFromDirectory(skillDir);
        }

        var rawSkill = await File.ReadAllTextAsync(skillFilePath, cancellationToken);
        if (!KnowledgeTransclusionService.ContainsEmbedSyntax(rawSkill))
        {
            return McpServerSkillPackage.CreateFromDirectory(skillDir);
        }

        var expandedSkill = await transclusion.ExpandAsync(
            workspace,
            rawSkill,
            record.Path,
            preserveFrontMatter: true,
            cancellationToken);

        var files = new List<McpServerSkillFile>
        {
            McpServerSkillFile.FromText(SkillsProtocol.SkillFileName, expandedSkill, mimeType: null)
        };

        foreach (var file in Directory.EnumerateFiles(skillDir, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(skillFilePath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relPath = Path.GetRelativePath(skillDir, file).Replace('\\', '/');
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            files.Add(new McpServerSkillFile
            {
                Path = relPath,
                Content = bytes
            });
        }

        return McpServerSkillPackage.Create(files, options: null);
    }

    private static async Task<WorkspaceRecord?> ResolveWorkspaceAsync(
        IServiceProvider? services,
        CancellationToken cancellationToken)
    {
        var context = services?.GetService<McpWorkspaceContext>();
        var store = services?.GetService<WorkspaceStore>();
        if (context is null || store is null)
        {
            return null;
        }

        return await store.GetWorkspaceAsync(context.GetWorkspaceKey(), cancellationToken);
    }
}
