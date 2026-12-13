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

    public static string ServerInstructions =>
        $"{DefaultIntro} Start with the compact index, then progressively disclose only relevant resources.";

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

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        return Parse(text);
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
                body.Trim());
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
        builder.AppendLine("Use OKF concept ids as mounted virtual paths without `.md`, such as `wiki/dev-loop`.");
        builder.AppendLine("Use bundle-absolute OKF links like `[Dev Loop](/wiki/dev-loop.md)` when linking inside a mounted library.");
        builder.AppendLine("Edit Markdown docs directly on your git/worktree branch and validate with `knowledge_validate`.");
        return builder.ToString();
    }

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
