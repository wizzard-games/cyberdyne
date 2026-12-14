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
public sealed class WorkspaceSkillsService(KnowledgeIndexService knowledge)
{
    /// <summary>
    /// Built-in skills that ship with Cyberdyne (<c>DefaultSkills/</c>). Each one is served only when no kb skill
    /// has the same name, so a workspace or the Global kb can replace it.
    /// </summary>
    public static readonly string DefaultSkillsRoot = Path.Combine(AppContext.BaseDirectory, "DefaultSkills");

    public async Task<IReadOnlyList<McpServerSkillPackage>> LoadPackagesAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var records = await knowledge.ListSkillsAsync(workspace, cancellationToken);
        var packages = new List<McpServerSkillPackage>();
        var seenUris = new HashSet<string>(StringComparer.Ordinal);

        foreach (var record in records)
        {
            var root = WorkspaceKnowledgeRoots.FindRoot(workspace, record.LibraryKey, knowledge.GlobalKbRoot);
            if (root is null)
            {
                continue;
            }

            var fullPath = Path.GetFullPath(Path.Combine(root.Path, record.Path));
            if (!WorkspaceKnowledgeRoots.IsWithinRoot(root.Path, fullPath)
                || !string.Equals(Path.GetFileName(fullPath), SkillsProtocol.SkillFileName, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullPath))
            {
                continue;
            }

            var skillDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(skillDir))
            {
                TryAddPackage(skillDir, packages, seenUris);
            }
        }

        // After the kb skills, so a kb skill with the same name (and so the same URI) wins.
        if (Directory.Exists(DefaultSkillsRoot))
        {
            foreach (var skillDir in Directory.EnumerateDirectories(DefaultSkillsRoot))
            {
                TryAddPackage(skillDir, packages, seenUris);
            }
        }

        return packages
            .OrderBy(p => p.Skill.ProtocolSkill?.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void TryAddPackage(string skillDir, List<McpServerSkillPackage> packages, HashSet<string> seenUris)
    {
        try
        {
            var package = McpServerSkillPackage.CreateFromDirectory(skillDir);
            var uri = package.Skill.ProtocolSkill?.Uri;
            if (!string.IsNullOrWhiteSpace(uri) && seenUris.Add(uri))
            {
                packages.Add(package);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Skip malformed or unreadable skill directories so one bad doc never breaks skills/list.
        }
    }

    public async Task<IReadOnlyList<WorkspaceSkillSummary>> ListSkillSummariesAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var records = await knowledge.ListSkillsAsync(workspace, cancellationToken);
        return records
            .Select(record =>
            {
                var name = string.IsNullOrWhiteSpace(record.Title) ? record.ConceptId : record.Title!;
                return new WorkspaceSkillSummary(
                    name,
                    string.IsNullOrWhiteSpace(record.Description) ? null : record.Description,
                    record.ConceptId,
                    record.LibraryKey,
                    record.Path,
                    $"skill://{Uri.EscapeDataString(name)}/{SkillsProtocol.SkillFileName}");
            })
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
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
