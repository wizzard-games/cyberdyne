using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

/// <summary>
/// Client-side CLI commands for running Cyberdyne as an Antigravity Sidecar:
/// <list type="bullet">
/// <item><c>cyberdyne antigravity watch</c>: streams workspace SSE events, persists cursor, evaluates extensible rules, and invokes <c>agentapi</c>.</item>
/// <item><c>cyberdyne antigravity install-sidecar</c>: writes <c>sidecar.json</c> and starter <c>watcher-config.json</c> under <c>~/.gemini/config/sidecars/</c>.</item>
/// <item><c>cyberdyne antigravity bind &lt;taskId&gt;</c>: records <c>taskId -&gt; conversationId</c> in sidecar-local state so future review/Ask events wake that conversation.</item>
/// </list>
/// </summary>
public static partial class AntigravitySidecarCommand
{
    public const string DefaultSidecarId = "cyberdyne-watcher";

    public const string Usage =
        """
        Usage:
          cyberdyne antigravity watch [--config <path>] [--state-dir <path>] [--dry-run]
          cyberdyne antigravity install-sidecar [--workspace <key>] [--base-url <url>] [--workspace-dir <path>] [--sidecar-id <id>] [--config-dir <path>] [--model <name>] [--force]
          cyberdyne antigravity bind <taskId> [--conversation-id <id>] [--state-dir <path>]
        """;

    public delegate Task<AgentApiResult> AgentApiRunner(IReadOnlyList<string> args, CancellationToken cancellationToken);

    public static bool IsAntigravityCommand(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], "antigravity", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        HttpMessageHandler? handler = null,
        AgentApiRunner? agentApiRunner = null,
        CancellationToken cancellationToken = default)
    {
        if (args.Length < 2)
        {
            await error.WriteLineAsync(Usage);
            return 1;
        }

        var subcommand = args[1].ToLowerInvariant();
        return subcommand switch
        {
            "watch" => await RunWatchAsync(args[2..], output, error, currentDirectory, handler, agentApiRunner, cancellationToken),
            "install-sidecar" => await RunInstallSidecarAsync(args[2..], output, error, currentDirectory),
            "bind" => await RunBindAsync(args[2..], output, error),
            _ => await UnknownSubcommandAsync(args[1], error)
        };
    }

    private static async Task<int> UnknownSubcommandAsync(string subcommand, TextWriter error)
    {
        await error.WriteLineAsync($"Unknown antigravity subcommand '{subcommand}'.");
        await error.WriteLineAsync(Usage);
        return 1;
    }

    public static async Task<int> RunWatchAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory,
        HttpMessageHandler? handler = null,
        AgentApiRunner? agentApiRunner = null,
        CancellationToken cancellationToken = default)
    {
        string? configPath = null;
        string? stateDir = null;
        var dryRun = false;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--config":
                        configPath = ValueOf(args, ref i);
                        break;
                    case "--state-dir":
                        stateDir = ValueOf(args, ref i);
                        break;
                    case "--dry-run":
                        dryRun = true;
                        break;
                    default:
                        throw new ArgumentException($"Unknown argument '{args[i]}'.");
                }
            }
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync(Usage);
            return 1;
        }

        var effectiveConfigPath = configPath ?? Path.Combine(DefaultSidecarDirectory(DefaultSidecarId), "watcher-config.json");
        if (!File.Exists(effectiveConfigPath))
        {
            await error.WriteLineAsync($"Watcher config not found at '{effectiveConfigPath}'. Run 'cyberdyne antigravity install-sidecar' first.");
            return 1;
        }

        AntigravityWatcherConfig config;
        try
        {
            config = JsonSerializer.Deserialize<AntigravityWatcherConfig>(
                await File.ReadAllTextAsync(effectiveConfigPath, cancellationToken),
                CyberdyneJson.Compact)
                ?? throw new InvalidOperationException("Watcher config is empty.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            await error.WriteLineAsync($"Invalid watcher config '{effectiveConfigPath}': {ex.Message}");
            return 1;
        }

        TaskWaitTarget target;
        try
        {
            target = TaskWaitCommand.ResolveTarget(
                config.Workspace,
                config.BaseUrl,
                currentDirectory,
                Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            return 1;
        }

        var effectiveStateDir = stateDir
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(effectiveConfigPath))!, "state");
        var mapPath = Path.Combine(effectiveStateDir, "task-conversations.json");
        using var watcher = new SidecarWatcher(effectiveStateDir, dryRun);
        var runner = agentApiRunner ?? InvokeAgentApiAsync;
        await output.WriteLineAsync($"Watching Cyberdyne workspace '{target.WorkspaceKey}' at {target.BaseUri} (cursor={watcher.Cursor?.ToString() ?? "latest"}, rules={config.Rules.Count}, dryRun={dryRun}).");
        await output.FlushAsync(cancellationToken);
        await watcher.StreamAsync(target, config.Rules.SelectMany(r => r.Events ?? []), config.ExcludeActor,
            (ev, ct) => DispatchEventAsync(ev, config, mapPath, dryRun, runner, output, error, ct),
            error, handler, cancellationToken);
        return 0;
    }

    public static async Task DispatchEventAsync(
        WorkspaceEvent ev,
        AntigravityWatcherConfig config,
        string conversationMapPath,
        bool dryRun,
        AgentApiRunner runner,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken = default)
    {
        foreach (var rule in config.Rules)
        {
            if (!rule.Matches(ev))
            {
                continue;
            }

            var prompt = RenderPrompt(rule.Prompt, ev);
            var action = (rule.Action ?? AntigravityWatcherActions.NewConversation).Trim().ToLowerInvariant();
            var map = ReadConversationMap(conversationMapPath);
            string? existingConversationId = !string.IsNullOrWhiteSpace(ev.TaskId) && map.TryGetValue(ev.TaskId, out var mapped)
                ? mapped
                : null;

            IReadOnlyList<string>? agentApiArgs = null;
            var expectNewConversationId = false;

            switch (action)
            {
                case AntigravityWatcherActions.NewConversation:
                    agentApiArgs = BuildNewConversationArgs(rule.Model ?? config.Model, prompt);
                    expectNewConversationId = true;
                    break;
                case AntigravityWatcherActions.WakeOrNewConversation:
                    if (!string.IsNullOrWhiteSpace(existingConversationId))
                    {
                        agentApiArgs = BuildSendMessageArgs(existingConversationId, prompt);
                    }
                    else
                    {
                        agentApiArgs = BuildNewConversationArgs(rule.Model ?? config.Model, prompt);
                        expectNewConversationId = true;
                    }
                    break;
                case AntigravityWatcherActions.WakeOnly:
                    if (!string.IsNullOrWhiteSpace(existingConversationId))
                    {
                        agentApiArgs = BuildSendMessageArgs(existingConversationId, prompt);
                    }
                    else
                    {
                        await output.WriteLineAsync($"[skip] {ev.Type} on '{ev.TaskId}': no bound conversation.");
                    }
                    break;
                default:
                    await error.WriteLineAsync($"Unknown watcher action '{rule.Action}' for event '{ev.Type}'.");
                    break;
            }

            if (agentApiArgs is null)
            {
                continue;
            }

            if (dryRun)
            {
                await output.WriteLineAsync($"[dry-run] event={ev.Type} cursor={ev.Cursor} -> agentapi {string.Join(' ', agentApiArgs)}");
                await output.FlushAsync(cancellationToken);
                continue;
            }

            var result = await runner(agentApiArgs, cancellationToken);
            if (result.ExitCode != 0)
            {
                await error.WriteLineAsync($"agentapi exited {result.ExitCode} for event {ev.Type} (cursor={ev.Cursor}): {result.Stderr}");
                continue;
            }

            await output.WriteLineAsync($"[dispatched] event={ev.Type} task={ev.TaskId} cursor={ev.Cursor}");
            await output.FlushAsync();

            if (expectNewConversationId && !string.IsNullOrWhiteSpace(ev.TaskId))
            {
                var createdId = TryExtractConversationId(result.Stdout);
                if (!string.IsNullOrWhiteSpace(createdId))
                {
                    map[ev.TaskId] = createdId;
                    WriteConversationMap(conversationMapPath, map);
                }
            }
        }
    }

    public static async Task<int> RunInstallSidecarAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        string currentDirectory)
    {
        string? workspaceKey = null;
        string? baseUrl = null;
        string? workspaceDir = null;
        string? sidecarId = null;
        string? configDir = null;
        string? model = null;
        var force = false;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--workspace":
                        workspaceKey = ValueOf(args, ref i);
                        break;
                    case "--base-url":
                        baseUrl = ValueOf(args, ref i);
                        break;
                    case "--workspace-dir":
                        workspaceDir = ValueOf(args, ref i);
                        break;
                    case "--sidecar-id":
                        sidecarId = ValueOf(args, ref i);
                        break;
                    case "--config-dir":
                        configDir = ValueOf(args, ref i);
                        break;
                    case "--model":
                        model = ValueOf(args, ref i);
                        break;
                    case "--force":
                        force = true;
                        break;
                    default:
                        throw new ArgumentException($"Unknown argument '{args[i]}'.");
                }
            }
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync(Usage);
            return 1;
        }

        TaskWaitTarget target;
        try
        {
            target = TaskWaitCommand.ResolveTarget(
                workspaceKey,
                baseUrl,
                currentDirectory,
                Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            return 1;
        }

        var effectiveSidecarId = string.IsNullOrWhiteSpace(sidecarId) ? DefaultSidecarId : sidecarId.Trim();
        var effectiveConfigDir = string.IsNullOrWhiteSpace(configDir)
            ? DefaultAntigravityConfigDir()
            : Path.GetFullPath(configDir);
        var sidecarDir = Path.Combine(effectiveConfigDir, "sidecars", effectiveSidecarId);
        Directory.CreateDirectory(sidecarDir);

        var watcherConfigPath = Path.Combine(sidecarDir, "watcher-config.json");
        var sidecarManifestPath = Path.Combine(sidecarDir, "sidecar.json");
        var effectiveWorkspaceDir = Path.GetFullPath(workspaceDir ?? currentDirectory);
        var workspaceUri = new Uri(effectiveWorkspaceDir).AbsoluteUri;
        var displayName = $"Cyberdyne Watcher ({target.WorkspaceKey})";

        if (force || !File.Exists(watcherConfigPath))
        {
            var defaultConfig = CreateDefaultWatcherConfig(target.WorkspaceKey, target.BaseUri.ToString().TrimEnd('/'), model);
            await File.WriteAllTextAsync(watcherConfigPath, JsonSerializer.Serialize(defaultConfig, CyberdyneJson.Indented));
        }

        var manifest = new AntigravitySidecarManifest(
            Command: "cyberdyne",
            Args: ["antigravity", "watch", "--config", watcherConfigPath],
            RestartPolicy: "always",
            DisplayName: displayName,
            Description: $"Watches Cyberdyne workspace '{target.WorkspaceKey}' events and starts or wakes Antigravity conversations.",
            AgentPermissions: new AntigravitySidecarPermissions(
                WorkspaceUris: [workspaceUri],
                AccessGrants:
                [
                    "mcp(cyberdyne/workspace_index)",
                    "mcp(cyberdyne/task_list)",
                    "mcp(cyberdyne/task_get)",
                    "mcp(cyberdyne/task_claim)",
                    "mcp(cyberdyne/task_lease_renew)",
                    "mcp(cyberdyne/task_lease_release)",
                    "mcp(cyberdyne/task_submit_review)",
                    "mcp(cyberdyne/task_complete)",
                    "mcp(cyberdyne/task_ask)",
                    "mcp(cyberdyne/task_wait)"
                ]));

        await File.WriteAllTextAsync(sidecarManifestPath, JsonSerializer.Serialize(manifest, CyberdyneJson.Indented));

        await output.WriteLineAsync($"Installed Antigravity sidecar '{displayName}' ({effectiveSidecarId}).");
        await output.WriteLineAsync($"  Sidecar manifest: {sidecarManifestPath}");
        await output.WriteLineAsync($"  Watcher config:   {watcherConfigPath}");
        await output.WriteLineAsync("Enable it in Antigravity's Automations dashboard (sidecar://dashboard).");
        return 0;
    }

    public static async Task<int> RunBindAsync(string[] args, TextWriter output, TextWriter error)
    {
        string? taskId = null;
        string? conversationId = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID");
        string? stateDir = null;

        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--conversation-id":
                        conversationId = ValueOf(args, ref i);
                        break;
                    case "--state-dir":
                        stateDir = ValueOf(args, ref i);
                        break;
                    default:
                        if (args[i].StartsWith("--", StringComparison.Ordinal) || taskId is not null)
                        {
                            throw new ArgumentException($"Unknown argument '{args[i]}'.");
                        }

                        taskId = args[i];
                        break;
                }
            }
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync(ex.Message);
            await error.WriteLineAsync(Usage);
            return 1;
        }

        if (string.IsNullOrWhiteSpace(taskId))
        {
            await error.WriteLineAsync("Missing task id.");
            await error.WriteLineAsync(Usage);
            return 1;
        }

        if (string.IsNullOrWhiteSpace(conversationId))
        {
            await error.WriteLineAsync("No conversation id: pass --conversation-id or run inside an Antigravity shell with ANTIGRAVITY_CONVERSATION_ID set.");
            return 1;
        }

        var effectiveStateDir = stateDir ?? Path.Combine(DefaultSidecarDirectory(DefaultSidecarId), "state");
        Directory.CreateDirectory(effectiveStateDir);
        var mapPath = Path.Combine(effectiveStateDir, "task-conversations.json");
        var map = ReadConversationMap(mapPath);
        map[taskId.Trim()] = conversationId.Trim();
        WriteConversationMap(mapPath, map);

        await output.WriteLineAsync($"Bound task '{taskId.Trim()}' to Antigravity conversation '{conversationId.Trim()}'.");
        return 0;
    }

    public static AntigravityWatcherConfig CreateDefaultWatcherConfig(string workspaceKey, string baseUrl, string? model = null) =>
        new(
            Workspace: workspaceKey,
            BaseUrl: baseUrl,
            Model: model,
            ExcludeActor: null,
            Rules:
            [
                new AntigravityWatcherRule(
                    Events: [WorkspaceEventTypes.TaskCreated],
                    Action: AntigravityWatcherActions.NewConversation,
                    Prompt: "A new Cyberdyne task '{{taskId}}' ({{taskTitle}}) was created in workspace '{{workspaceKey}}'. Call workspace_index, load the worktree-task-loop skill, inspect task '{{taskId}}' with task_get, and work on it."),
                new AntigravityWatcherRule(
                    Events:
                    [
                        WorkspaceEventTypes.TaskReviewAccepted,
                        WorkspaceEventTypes.TaskReviewRejected,
                        WorkspaceEventTypes.TaskAskAnswered
                    ],
                    Action: AntigravityWatcherActions.WakeOrNewConversation,
                    Prompt: "Cyberdyne event '{{type}}' on task '{{taskId}}' ({{taskTitle}}): state is now '{{taskState}}'. Inspect task '{{taskId}}' with task_get and continue.")
            ]);

    public static string RenderPrompt(string template, WorkspaceEvent ev) =>
        (template ?? string.Empty)
            .Replace("{{type}}", ev.Type, StringComparison.Ordinal)
            .Replace("{{cursor}}", ev.Cursor.ToString(), StringComparison.Ordinal)
            .Replace("{{workspaceKey}}", ev.WorkspaceKey, StringComparison.Ordinal)
            .Replace("{{resourceUri}}", ev.ResourceUri, StringComparison.Ordinal)
            .Replace("{{taskId}}", ev.TaskId ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{taskTitle}}", ev.TaskTitle ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{taskState}}", ev.TaskState ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{requiredAgentKey}}", ev.RequiredAgentKey ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{actorId}}", ev.ActorId ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{fromState}}", ev.FromState ?? string.Empty, StringComparison.Ordinal)
            .Replace("{{toState}}", ev.ToState ?? string.Empty, StringComparison.Ordinal);

    public static IReadOnlyList<string> BuildNewConversationArgs(string? model, string prompt)
    {
        var args = new List<string> { "new-conversation" };
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add($"--model={model.Trim()}");
        }

        args.Add("--");
        args.Add(prompt);
        return args;
    }

    public static IReadOnlyList<string> BuildSendMessageArgs(string conversationId, string prompt) =>
        // agentapi stops reading flags at the first positional, so --as-user must come before the conversation id.
        ["send-message", "--as-user", conversationId, prompt];

    public static string? TryExtractConversationId(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("conversationId", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    return idProp.GetString();
                }

                if (doc.RootElement.TryGetProperty("id", out var flatId) && flatId.ValueKind == JsonValueKind.String)
                {
                    return flatId.GetString();
                }

                if (doc.RootElement.TryGetProperty("conversation", out var conv)
                    && conv.ValueKind == JsonValueKind.Object
                    && conv.TryGetProperty("id", out var nestedId)
                    && nestedId.ValueKind == JsonValueKind.String)
                {
                    return nestedId.GetString();
                }
            }
            catch (JsonException)
            {
                // Fall back to regex extraction below.
            }
        }

        var match = ConversationIdPattern().Match(trimmed);
        return match.Success ? match.Value : null;
    }

    private static Task<AgentApiResult> InvokeAgentApiAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var (executable, commandArgs) = ResolveAgentApi(Environment.GetEnvironmentVariable("ANTIGRAVITY_AGENTAPI_EXE"), args);
        return SidecarWatcher.RunProcessAsync(executable, commandArgs, ct);
    }

    /// <summary>
    /// Antigravity sets <c>ANTIGRAVITY_AGENTAPI_EXE</c> to a binary that takes <c>agentapi</c> as its first argument.
    /// On Windows the PATH entry is <c>agentapi.bat</c>, which <see cref="System.Diagnostics.Process"/> cannot start by its bare name.
    /// </summary>
    public static (string Executable, IReadOnlyList<string> Args) ResolveAgentApi(string? agentApiExe, IReadOnlyList<string> args) =>
        string.IsNullOrWhiteSpace(agentApiExe) ? ("agentapi", args) : (agentApiExe, ["agentapi", .. args]);

    internal static string DefaultAntigravityConfigDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config");

    private static string DefaultSidecarDirectory(string sidecarId) =>
        Path.Combine(DefaultAntigravityConfigDir(), "sidecars", sidecarId);

    internal static Dictionary<string, string> ReadConversationMap(string path)
    {
        if (!File.Exists(path))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(SidecarWatcher.ReadText(path), CyberdyneJson.Compact)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private static void WriteConversationMap(string path, Dictionary<string, string> map) =>
        SidecarWatcher.Save(path, JsonSerializer.Serialize(map, CyberdyneJson.Indented));

    private static string ValueOf(string[] args, ref int i)
    {
        var name = args[i];
        if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
            throw new ArgumentException($"Missing value for '{name}'.");
        }

        return args[++i];
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|conv_[A-Za-z0-9_-]+")]
    private static partial Regex ConversationIdPattern();
}

public static class AntigravityWatcherActions
{
    public const string NewConversation = "new_conversation";
    public const string WakeOrNewConversation = "wake_or_new_conversation";
    public const string WakeOnly = "wake_only";
}

public sealed record AntigravityWatcherConfig(
    string? Workspace,
    string? BaseUrl,
    string? Model,
    string? ExcludeActor,
    IReadOnlyList<AntigravityWatcherRule> Rules);

public sealed record AntigravityWatcherRule(
    IReadOnlyList<string> Events,
    string Action,
    string Prompt,
    string? State = null,
    string? AgentKey = null,
    string? Model = null)
{
    public bool Matches(WorkspaceEvent ev)
    {
        var filter = new WorkspaceEventFilter(Events, TaskId: null, State, AgentKey, ExcludeActor: null);
        return filter.Matches(ev);
    }
}

public sealed record AntigravitySidecarManifest(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] IReadOnlyList<string> Args,
    [property: JsonPropertyName("restart_policy")] string RestartPolicy,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("agent_permissions")] AntigravitySidecarPermissions AgentPermissions);

public sealed record AntigravitySidecarPermissions(
    [property: JsonPropertyName("workspace_uris")] IReadOnlyList<string> WorkspaceUris,
    [property: JsonPropertyName("access_grants")] IReadOnlyList<string> AccessGrants);
