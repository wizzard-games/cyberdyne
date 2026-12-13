using System.Text;
using Cyberdyne.Storage;

namespace Cyberdyne.Workspaces;

/// <summary>
/// Core orchestration for the <c>init</c> command. Creates (or reuses) a workspace pointed at the
/// repo, scaffolds <c>.cyberdyne/</c>, configures layered knowledge libraries, ensures the data dir
/// is gitignored, and writes project-local MCP configs. Idempotent.
/// </summary>
public static class InitCommand
{
    private const string GitignoreDataLine = ".cyberdyne/data/";

    public static async Task<InitResult> RunAsync(
        string projectDirectory,
        InitOptions options,
        WorkspaceStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(store);

        projectDirectory = Path.GetFullPath(projectDirectory);
        Directory.CreateDirectory(projectDirectory);

        var knowledge = BuildKnowledgeConfig(options, projectDirectory);
        if (ShouldAddDefaultSkills(options) && options.ResolveSkillsLibraryPath() is { } skillsPath)
        {
            Directory.CreateDirectory(skillsPath);
        }

        var (workspace, createdWorkspace) = await EnsureWorkspaceAsync(options, projectDirectory, store, knowledge, cancellationToken);

        var written = new List<string>();
        var messages = new List<string>();

        var profilePath = await WorkspaceOnboardingProfile.EnsureAsync(workspace, cancellationToken);
        if (profilePath is not null)
        {
            written.Add(profilePath);
        }

        var agentsDirectory = Path.Combine(projectDirectory, ".cyberdyne", "agents");
        Directory.CreateDirectory(agentsDirectory);
        written.Add(agentsDirectory);

        var (gitignorePath, gitignoreChanged) = EnsureGitignore(projectDirectory);
        if (gitignoreChanged)
        {
            written.Add(gitignorePath);
        }
        else
        {
            messages.Add($".gitignore already excludes {GitignoreDataLine}");
        }

        EnsureBootstrapPointers(projectDirectory, options, written, messages);

        var mcpResult = await new McpConfigInstaller(store).InstallAsync(
            options.Type,
            options.WorkspaceKey,
            projectDirectory,
            options.BaseUrl,
            cancellationToken,
            ensureOnboardingProfile: false);
        written.AddRange(mcpResult.WrittenFiles);
        messages.AddRange(mcpResult.Messages);

        if (!createdWorkspace)
        {
            messages.Insert(0, $"Using existing workspace '{workspace.Key}'.");
        }

        return new InitResult(
            workspace.Key,
            workspace.Name,
            store.DataRoot,
            createdWorkspace,
            knowledge.Libraries,
            written.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            messages,
            mcpResult.EndpointUrl);
    }

    private static async Task<(WorkspaceRecord Workspace, bool Created)> EnsureWorkspaceAsync(
        InitOptions options,
        string projectDirectory,
        WorkspaceStore store,
        WorkspaceKnowledgeConfig knowledge,
        CancellationToken cancellationToken)
    {
        var existing = await store.GetWorkspaceAsync(options.WorkspaceKey, cancellationToken);
        if (existing is not null)
        {
            return (existing, false);
        }

        try
        {
            var created = await store.CreateWorkspaceAsync(
                options.Name,
                options.WorkspaceKey,
                projectDirectory,
                knowledge,
                cancellationToken);
            return (created, true);
        }
        catch (ArgumentException)
        {
            var raced = await store.GetWorkspaceAsync(options.WorkspaceKey, cancellationToken);
            if (raced is not null)
            {
                return (raced, false);
            }

            throw;
        }
    }

    private static bool ShouldAddDefaultSkills(InitOptions options) =>
        options.ResolveSkillsLibraryPath() is not null
        && !options.SharedLibraries.Any(shared => string.Equals(shared.Key, "skills", StringComparison.OrdinalIgnoreCase));

    private static WorkspaceKnowledgeConfig BuildKnowledgeConfig(InitOptions options, string projectDirectory)
    {
        var libraries = new List<WorkspaceKnowledgeLibrary>
        {
            new(
                Key: "project",
                Path: options.ResolveProjectLibraryPath(projectDirectory),
                Mount: "/",
                Visibility: "repo",
                Access: "readwrite")
        };

        foreach (var shared in options.SharedLibraries)
        {
            libraries.Add(new WorkspaceKnowledgeLibrary(
                Key: shared.Key,
                Path: Path.GetFullPath(shared.Path),
                Mount: $"/{shared.Key}",
                Visibility: "shared",
                Access: "readonly"));
        }

        if (ShouldAddDefaultSkills(options) && options.ResolveSkillsLibraryPath() is { } skillsPath)
        {
            libraries.Add(new WorkspaceKnowledgeLibrary(
                Key: "skills",
                Path: skillsPath,
                Mount: "/skills",
                Visibility: "shared",
                Access: "readonly"));
        }

        return new WorkspaceKnowledgeConfig { Libraries = libraries };
    }

    private static (string Path, bool Changed) EnsureGitignore(string projectDirectory)
    {
        var path = Path.Combine(projectDirectory, ".gitignore");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, GitignoreDataLine + Environment.NewLine);
            return (path, true);
        }

        var lines = File.ReadAllLines(path);
        if (lines.Any(line => string.Equals(line.Trim().TrimEnd('/'), GitignoreDataLine.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
        {
            return (path, false);
        }

        var builder = new StringBuilder();
        var existing = File.ReadAllText(path);
        builder.Append(existing);
        if (existing.Length > 0 && !existing.EndsWith('\n'))
        {
            builder.Append(Environment.NewLine);
        }

        builder.Append(GitignoreDataLine).Append(Environment.NewLine);
        File.WriteAllText(path, builder.ToString());
        return (path, true);
    }

    private static void EnsureBootstrapPointers(
        string projectDirectory,
        InitOptions options,
        List<string> written,
        List<string> messages)
    {
        var wantsAgents = options.Type is "all" or "codex" or "antigravity";
        var wantsClaude = options.Type is "all" or "claude";

        if (wantsAgents)
        {
            EnsureBootstrapFile(Path.Combine(projectDirectory, "AGENTS.md"), AgentsBootstrap(options.Name), written, messages);
        }

        if (wantsClaude)
        {
            EnsureBootstrapFile(Path.Combine(projectDirectory, "CLAUDE.md"), ClaudeBootstrap(options.Name, wantsAgents), written, messages);
            EnsureBootstrapFile(Path.Combine(projectDirectory, WorkspaceSkill.RelativePath), WorkspaceSkill.Markdown(options.Name), written, messages);
        }
    }

    private static void EnsureBootstrapFile(string path, string content, List<string> written, List<string> messages)
    {
        if (File.Exists(path))
        {
            messages.Add($"{Path.GetFileName(path)} already exists; left unchanged.");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        written.Add(path);
    }

    private static string AgentsBootstrap(string name) =>
        string.Join("\n", new[]
        {
            $"# {name} - Agent Bootstrap",
            "",
            "This repository uses a Cyberdyne workspace for durable project knowledge and instructions.",
            "",
            "Use the MCP server named `cyberdyne` and call `workspace_index` first, then read only the",
            "listed `cyberdyne://` resources relevant to the task.",
            "",
            "If the `cyberdyne` MCP server is unavailable, ask the user to start the Cyberdyne app or run",
            "`cyberdyne init`, rather than loading broad repo context from this file.",
            ""
        });

    private static string ClaudeBootstrap(string name, bool importsAgents) =>
        importsAgents
            ? string.Join("\n", new[] { $"# {name}", "", "@AGENTS.md", "" })
            : string.Join("\n", new[]
            {
                $"# {name} - Agent Bootstrap",
                "",
                "This repository uses a Cyberdyne workspace. Use the MCP server named `cyberdyne` and call",
                "`workspace_index` first, then read only the relevant `cyberdyne://` resources.",
                ""
            });
}

public sealed record InitResult(
    string WorkspaceKey,
    string WorkspaceName,
    string DataRoot,
    bool CreatedWorkspace,
    IReadOnlyList<WorkspaceKnowledgeLibrary> Libraries,
    IReadOnlyList<string> WrittenFiles,
    IReadOnlyList<string> Messages,
    string EndpointUrl);
