using Cyberdyne.Hosting;
using Cyberdyne.Storage;

namespace Cyberdyne.Workspaces;

/// <summary>
/// Parsed options for the <c>init</c> command, which initializes Cyberdyne into a
/// repo in one shot: create a workspace, scaffold <c>.cyberdyne/</c>,
/// configure layered knowledge libraries, and write project-local MCP configs.
/// </summary>
public sealed record InitOptions(
    string WorkspaceKey,
    string Name,
    string Type,
    string ProjectLibraryPath,
    IReadOnlyList<SharedLibrary> SharedLibraries,
    string? DataRootOverride,
    string? SkillsLibrary,
    string? BaseUrl = null,
    bool ClaudeDesktop = false)
{
    public const string CentralDataRoot = "central";
    public const string LocalDataRoot = "local";
    public const string NoSkillsLibrary = "none";

    public static InitOptions FromArguments(IReadOnlyList<string> args, string projectDirectory)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);

        var offset = CommandOffset(args);
        var directoryName = DirectoryName(projectDirectory);

        var workspaceKey = (ReadOption(args, "--workspace-key", offset) ?? WorkspaceKeys.Slugify(directoryName)).Trim();
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            throw new InvalidOperationException(
                $"Workspace key '{workspaceKey}' is invalid. It must be 3-64 lowercase letters, numbers, or hyphens. Pass --workspace-key <key>.");
        }

        var name = (ReadOption(args, "--name", offset) ?? directoryName).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = workspaceKey;
        }

        var type = McpConfigInstaller.NormalizeHarnessType(ReadOption(args, "--type", offset) ?? "all");

        var projectLib = (ReadOption(args, "--project-lib", offset) ?? ".").Trim();
        var sharedLibraries = ReadOptions(args, "--shared-lib", offset)
            .Select(ParseSharedLibrary)
            .ToArray();

        var dataRoot = ReadOption(args, "--data-root", offset)?.Trim();
        var skillsLibrary = ReadOption(args, "--skills-lib", offset)?.Trim();
        var baseUrl = ReadOption(args, "--base-url", offset)?.Trim();
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            try
            {
                _ = new CyberdyneEndpointOptions(baseUrl);
            }
            catch (ArgumentException exception)
            {
                throw new InvalidOperationException($"Invalid --base-url '{baseUrl}': {exception.Message}", exception);
            }
        }

        return new InitOptions(
            workspaceKey,
            name,
            type,
            projectLib,
            sharedLibraries,
            string.IsNullOrWhiteSpace(dataRoot) ? null : dataRoot,
            string.IsNullOrWhiteSpace(skillsLibrary) ? null : skillsLibrary,
            string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl,
            args.Skip(offset).Contains("--claude-desktop", StringComparer.OrdinalIgnoreCase));
    }

    public static string? ResolveProjectDirectory(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var path = ReadOption(args, "--path", CommandOffset(args));
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());
    }

    public string ResolveDataRoot(
        string projectDirectory,
        Func<string>? resolveCentralDataRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);

        if (string.IsNullOrWhiteSpace(DataRootOverride)
            || string.Equals(DataRootOverride, CentralDataRoot, StringComparison.OrdinalIgnoreCase))
        {
            var central = resolveCentralDataRoot?.Invoke();
            return string.IsNullOrWhiteSpace(central)
                ? CyberdyneStorageOptions.FromEnvironment().DataRoot
                : Path.GetFullPath(central);
        }

        if (string.Equals(DataRootOverride, LocalDataRoot, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(Path.Combine(projectDirectory, ".cyberdyne", "data"));
        }

        return Path.GetFullPath(DataRootOverride);
    }

    public string ResolveProjectLibraryPath(string projectDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        return Path.GetFullPath(Path.Combine(projectDirectory, ProjectLibraryPath));
    }

    public string? ResolveSkillsLibraryPath(
        Func<string, string?>? getEnvironmentVariable = null,
        string? userProfileDirectory = null)
    {
        _ = userProfileDirectory;
        if (string.Equals(SkillsLibrary, NoSkillsLibrary, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var raw = string.IsNullOrWhiteSpace(SkillsLibrary)
            ? readEnv("CYBERDYNE_SKILLS_ROOT")
            : SkillsLibrary;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Path.GetFullPath(raw);
    }

    private static SharedLibrary ParseSharedLibrary(string value)
    {
        var separator = value.IndexOf('=');
        if (separator <= 0 || separator == value.Length - 1)
        {
            throw new InvalidOperationException($"--shared-lib must be <key>=<path>, got '{value}'.");
        }

        var key = value[..separator].Trim();
        var path = value[(separator + 1)..].Trim();

        if (!WorkspaceKeys.IsValid(key))
        {
            throw new InvalidOperationException(
                $"--shared-lib key '{key}' is invalid. It must be 3-64 lowercase letters, numbers, or hyphens.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException($"--shared-lib '{value}' is missing a path.");
        }

        return new SharedLibrary(key, path);
    }

    private static string DirectoryName(string projectDirectory)
    {
        var full = Path.GetFullPath(projectDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(full);
        return string.IsNullOrWhiteSpace(name) ? "workspace" : name;
    }

    /// <summary>True when <c>init</c> is the subcommand: the first argument, not an option value elsewhere.</summary>
    public static bool IsInitCommand(string[] args) =>
        args.Length > 0 && string.Equals(args[0], "init", StringComparison.OrdinalIgnoreCase);

    private static int CommandOffset(IReadOnlyList<string> args)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (string.Equals(args[index], "init", StringComparison.OrdinalIgnoreCase))
            {
                return index + 1;
            }
        }

        return 0;
    }

    private static string? ReadOption(IReadOnlyList<string> args, string name, int offset)
    {
        for (var index = offset; index < args.Count; index++)
        {
            var value = args[index];
            if (string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
            {
                return index + 1 < args.Count ? args[index + 1] : null;
            }

            if (value.StartsWith($"{name}=", StringComparison.OrdinalIgnoreCase))
            {
                return value[(name.Length + 1)..];
            }
        }

        return null;
    }

    private static IEnumerable<string> ReadOptions(IReadOnlyList<string> args, string name, int offset)
    {
        for (var index = offset; index < args.Count; index++)
        {
            var value = args[index];
            if (string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < args.Count)
                {
                    yield return args[index + 1];
                }
            }
            else if (value.StartsWith($"{name}=", StringComparison.OrdinalIgnoreCase))
            {
                yield return value[(name.Length + 1)..];
            }
        }
    }
}

public sealed record SharedLibrary(string Key, string Path);
