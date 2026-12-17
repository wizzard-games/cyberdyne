using System.Text;
using Cyberdyne.Knowledge;
using Cyberdyne.Markdown;
using Cyberdyne.Storage;

namespace Cyberdyne.Workspaces;

public sealed record WorkspaceOnboardingProfile(
    string Intro,
    IReadOnlyList<string> Resources,
    string Body)
{
    public const string RelativePath = ".cyberdyne/index.md";

    /// <summary>Claude Code cuts server instructions past this many characters (v2.1.296 and later; 2,048 before).</summary>
    public const int ServerInstructionsLimit = 4096;

    public const string DefaultIntro =
        "You are working in a Cyberdyne workspace. Call workspace_index first, then read only the listed cyberdyne:// resources that are relevant.";

    public static readonly string[] DefaultResources =
    [
        "cyberdyne://workspace",
        "cyberdyne://workspace/plan",
        "cyberdyne://knowledge/index",
        "cyberdyne://knowledge/diagnostics",
        "cyberdyne://knowledge/todo"
    ];

    public static WorkspaceOnboardingProfile Default { get; } = new(
        DefaultIntro,
        DefaultResources,
        "Use Cyberdyne as the project boundary before loading broader context.");

    private const string BaseServerInstructions =
        $"{DefaultIntro} Start with the compact index, then progressively disclose only relevant resources.";

    /// <summary>The workspace's own rules, from the <c>instructions:</c> frontmatter field.</summary>
    public string? Instructions { get; init; }

    /// <summary>
    /// The MCP server instructions. A client loads them at session start, before any tool call, so this is where
    /// a workspace's strict rules go. The bootstrap text always comes first: a workspace can add to it, not drop it.
    /// </summary>
    public string ServerInstructions => ComposeServerInstructions(Instructions);

    public static string ComposeServerInstructions(string? instructions) =>
        Clean(instructions) is { } rules ? $"{BaseServerInstructions}\n\n{rules}" : BaseServerInstructions;

    public string ToAgentContext()
    {
        var builder = new StringBuilder();
        builder.AppendLine(Intro);
        builder.AppendLine();
        builder.AppendLine("Available Cyberdyne resources:");
        foreach (var resource in Resources)
        {
            builder.AppendLine($"- {resource}");
        }

        if (!string.IsNullOrWhiteSpace(Body))
        {
            builder.AppendLine();
            builder.AppendLine(Body.Trim());
        }

        return builder.ToString().Trim();
    }

    public static async Task<WorkspaceOnboardingProfile> ReadAsync(
        WorkspaceRecord? workspace,
        CancellationToken cancellationToken = default)
    {
        var path = ProfilePath(workspace);
        if (path is null || !File.Exists(path))
        {
            return Default;
        }

        try
        {
            return Parse(await File.ReadAllTextAsync(path, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Every MCP request reads the profile, so a locked file must not fail the request.
            return Default;
        }
    }

    public static WorkspaceOnboardingProfile Parse(string text)
    {
        try
        {
            var frontMatter = FrontMatter.Parse(text, out var body);
            var intro = Clean(frontMatter.GetScalar("intro")) ?? DefaultIntro;
            var resources = frontMatter.GetList("resources")
                .Where(resource => !string.IsNullOrWhiteSpace(resource))
                .Select(resource => resource.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return new WorkspaceOnboardingProfile(
                intro,
                resources.Length == 0 ? DefaultResources : resources,
                body.Trim())
            {
                Instructions = Clean(frontMatter.GetScalar("instructions"))
            };
        }
        catch
        {
            return Default;
        }
    }

    public static async Task<string?> EnsureAsync(
        WorkspaceRecord workspace,
        CancellationToken cancellationToken = default)
    {
        var path = ProfilePath(workspace);
        if (path is null)
        {
            return null;
        }

        if (File.Exists(path))
        {
            return path;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, DefaultMarkdown(), cancellationToken);
        return path;
    }

    public static string? ProfilePath(WorkspaceRecord? workspace)
    {
        if (workspace is null)
        {
            return null;
        }

        return WorkspaceKnowledgeRoots.ResolveDocumentPath(
            workspace,
            workspace.Knowledge?.Onboarding,
            RelativePath);
    }

    private static string DefaultMarkdown()
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine("id: cyberdyne.workspace.index");
        builder.AppendLine("type: workspace_index");
        builder.AppendLine($"intro: {DefaultIntro}");
        builder.AppendLine("resources:");
        foreach (var resource in DefaultResources)
        {
            builder.AppendLine($"  - {resource}");
        }
        builder.AppendLine("---");
        builder.AppendLine();
        builder.AppendLine("Use this workspace profile as the short onboarding layer for agents.");
        builder.AppendLine("Keep `PLAN.md`, `TODO.md` and `skills/<name>/SKILL.md` in `.cyberdyne/`. Keep Knowledge docs in `wiki/`.");
        builder.AppendLine("Use OKF concept ids as mounted virtual paths without `.md`, such as `wiki/dev-loop`.");
        builder.AppendLine("Use bundle-absolute OKF links like `[Dev Loop](/wiki/dev-loop.md)` when linking inside a mounted library.");
        builder.AppendLine("Edit Markdown docs directly on your git/worktree branch and validate with `knowledge_validate`.");
        return builder.ToString();
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
