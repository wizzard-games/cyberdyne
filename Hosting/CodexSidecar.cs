using System.Text.Json;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

/// <summary>One binding per Task. Creation cursor distinguishes deleted and re-created Task IDs.</summary>
public sealed record CodexBinding(Guid Thread, long Created, long After, long? Pending = null,
    string? LastEventType = null, DateTimeOffset? LastDispatchedAt = null, string? LastOutcome = null,
    string? LastError = null, int DispatchedCount = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Delivery => Pending.HasValue ? LastOutcome switch
    {
        "failed" => "Failed",
        "timed_out" => "Uncertain · Timed out",
        _ => "Uncertain"
    } : LastOutcome switch
    {
        "queue_accepted" => "Queue accepted",
        "cleared" => "Pending cleared",
        _ => "Bound · Idle"
    };
}

public sealed partial class CodexSidecar(CyberdyneStorageOptions storage, TaskLeaseStore tasks, ILogger<CodexSidecar> log)
{
    public string Root => Path.Combine(storage.DataRoot, "sidecars", "codex");

    // Injectable so tests never send messages to Desktop unless explicitly requested.
    public Func<IReadOnlyList<string>, CancellationToken, Task<AgentApiResult>> Queue { get; init; } =
        QueueAsync;

    public static async Task<AgentApiResult> QueueAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var executable = Environment.GetEnvironmentVariable("CYBERDYNE_CODEX_CLI");
        if (string.IsNullOrWhiteSpace(executable))
        {
            executable = Environment.GetEnvironmentVariable("CODEX_APP_RUNTIME_CLI_PATH");
            if (!File.Exists(executable) && OperatingSystem.IsWindows())
            {
                // The Desktop package is versioned and doesn't register codex.exe on the tray's PATH.
                var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(powershell))
                {
                    var package = await SidecarWatcher.RunProcessAsync(powershell,
                        ["-NoProfile", "-NonInteractive", "-Command", "(Get-AppxPackage -Name OpenAI.Codex).InstallLocation"], ct);
                    var root = package.Stdout.Trim();
                    if (package.ExitCode == 0 && Path.IsPathFullyQualified(root))
                        executable = Path.Combine(root, "app", "resources", "codex.exe");
                }
            }
            if (!File.Exists(executable))
            {
                var name = OperatingSystem.IsWindows() ? "codex.exe" : "codex";
                executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists)
                    ?? throw new InvalidOperationException("Cannot find Codex. Set CYBERDYNE_CODEX_CLI to its absolute path.");
            }
        }
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("CYBERDYNE_CODEX_CLI must be an absolute path.");
        return await SidecarWatcher.RunProcessAsync(executable, args, ct);
    }

    private string DirectoryFor(string workspace)
    {
        if (!WorkspaceKeys.IsValid(workspace)) throw new ArgumentException("Invalid workspace key.");
        return Path.Combine(Root, workspace);
    }

    private static string MapPath(string directory) => Path.Combine(directory, "bindings.json");
    private static Dictionary<string, CodexBinding> Read(string directory) =>
        File.Exists(MapPath(directory))
            ? JsonSerializer.Deserialize<Dictionary<string, CodexBinding>>(
                SidecarWatcher.ReadText(MapPath(directory)), CyberdyneJson.Compact)
                ?? throw new InvalidDataException("Invalid Codex bindings.")
            : [];

    private static void Save(string directory, Dictionary<string, CodexBinding> map) =>
        SidecarWatcher.Save(MapPath(directory), JsonSerializer.Serialize(map, CyberdyneJson.Indented));

    public IEnumerable<string> Workspaces() => Directory.Exists(Root)
        ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(MapPath(d)) && Enabled(d))
            .Select(d => Path.GetFileName(d)).Where(WorkspaceKeys.IsValid)
        : [];

    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        string currentDirectory, CancellationToken ct = default)
    {
        const string usage = "Usage: cyberdyne codex (bind TASK [--thread UUID] | unbind TASK | clear-pending TASK | retry TASK | status | watch) [--workspace KEY]";
        try
        {
            if (args.Length < 2) throw new ArgumentException(usage);
            var action = args[1];
            string? workspace = null, taskId = null, thread = null;
            for (int i = 2; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--workspace" when i + 1 < args.Length: workspace = args[++i]; break;
                    case "--thread" when action == "bind" && i + 1 < args.Length: thread = args[++i]; break;
                    default:
                        if (taskId != null || args[i].StartsWith("--")) throw new ArgumentException(usage);
                        taskId = TaskLeaseValidation.NormalizeTaskId(args[i]);
                        break;
                }
            }
            workspace ??= TaskWaitCommand.ResolveTarget(null, null, currentDirectory, null).WorkspaceKey;
            var directory = DirectoryFor(workspace);
            if (action == "watch" && taskId is null)
            {
                if (!File.Exists(MapPath(directory))) throw new ArgumentException("Bind a Task before watching.");
                if (!Enabled(directory)) throw new ArgumentException("Watcher disabled.");
                await output.WriteLineAsync($"Watching bound Codex Tasks in {workspace}.");
                await WatchAsync(workspace, ct);
                return 0;
            }
            using var watcher = new SidecarWatcher(directory);
            var map = Read(directory);
            if (action == "status" && taskId is null)
            {
                await output.WriteLineAsync($"Workspace {workspace}, cursor {watcher.Cursor ?? 0}, watching {(Enabled(directory) ? "enabled" : "disabled")}");
                await output.WriteLineAsync(JsonSerializer.Serialize(map, CyberdyneJson.Indented));
                return 0;
            }
            if (taskId is null) throw new ArgumentException(usage);
            map.TryGetValue(taskId, out var prior);
            switch (action)
            {
                case "bind":
                    thread ??= Environment.GetEnvironmentVariable("CODEX_THREAD_ID");
                    if (!Guid.TryParseExact(thread, "D", out var id) || id == Guid.Empty)
                        throw new ArgumentException("Pass --thread UUID or bind inside a Codex thread with CODEX_THREAD_ID.");
                    var task = await tasks.GetTaskAsync(workspace, taskId, ct)
                        ?? throw new ArgumentException($"Unknown local Task {workspace}/{taskId}.");
                    var created = task.Events.First().EventId;
                    if (prior?.Created == created && prior.Thread != id)
                        throw new ArgumentException("Task already bound to another thread. Unbind it first.");
                    if (prior?.Created != created)
                    {
                        var after = task.Events.Last().EventId;
                        if (map.Count == 0) watcher.Advance(after);
                        map[taskId] = new(id, created, after);
                        Save(directory, map);
                    }
                    await output.WriteLineAsync($"Bound {workspace}/{taskId} to {id}. {(Enabled(directory) ? "Cyberdyne watches automatically." : "Watcher disabled.")}");
                    break;
                case "unbind" when prior is null:
                    break;
                case "unbind" or "retry" or "clear-pending":
                    await ApplyAsync(directory, map, taskId, action, ct);
                    await output.WriteLineAsync($"Completed {action} for {workspace}/{taskId}.");
                    break;
                default: throw new ArgumentException(usage);
            }
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 0; }
        catch (Exception e) when (e is ArgumentException or IOException or JsonException or InvalidOperationException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }
    }

    private static bool IsWake(string type) => type is WorkspaceEventTypes.TaskReviewAccepted
        or WorkspaceEventTypes.TaskReviewRejected or WorkspaceEventTypes.TaskAskAnswered or WorkspaceEventTypes.TaskAskWithdrawn;

    public static bool IsCurrent(AgentTask task, CodexBinding binding, long cursor) =>
        task.Events.FirstOrDefault()?.EventId == binding.Created &&
        task.State is not (TaskLeaseStates.Completed or TaskLeaseStates.Cancelled) &&
        TaskWaitResult.GateOf(task) is null &&
        task.Events.LastOrDefault(e => e.FromState != e.ToState ||
            IsWake(WorkspaceEventTypes.FromTaskAction(e.Action)) ||
            WorkspaceEventTypes.FromTaskAction(e.Action) == WorkspaceEventTypes.TaskLeaseTakenOver)?.EventId == cursor;

    public async Task WatchAsync(string workspace, CancellationToken ct)
    {
        var directory = DirectoryFor(workspace);
        while (!ct.IsCancellationRequested)
        {
            long? cursor;
            using (var watcher = new SidecarWatcher(directory))
            {
                if (!Enabled(directory) || Read(directory).Count == 0) return;
                Workers[workspace] = new("Watching");
                cursor = watcher.Cursor ?? 0;
            }
            var batch = await tasks.WaitForEventsAsync(workspace, null, cursor, TimeSpan.FromSeconds(30), cancellationToken: ct);
            if (batch.Matched) await DeliverAsync(workspace, batch.Events, ct);
        }
    }

    public async Task DeliverAsync(string workspace, IReadOnlyList<WorkspaceEvent> events, CancellationToken ct)
    {
        var directory = DirectoryFor(workspace);
        using var watcher = new SidecarWatcher(directory);
        var map = Read(directory);
        if (!Enabled(directory)) return;
        foreach (var item in events)
        {
            if (item.WorkspaceKey != workspace) throw new InvalidDataException("Wrong workspace event.");
            await watcher.DeliverAsync(item, async (ev, token) =>
            {
                if (!IsWake(ev.Type) || ev.TaskId is not { } taskId || !map.TryGetValue(taskId, out var binding)
                    || ev.Cursor <= binding.After) return;
                var task = await tasks.GetTaskAsync(workspace, taskId, token);
                if (task is null || !IsCurrent(task, binding, ev.Cursor)) return;
                await SendAsync(directory, map, taskId, binding, ev.Cursor, ev.Type, token);
            }, ct);
        }
    }

    private async Task SendAsync(string directory, Dictionary<string, CodexBinding> map,
        string taskId, CodexBinding binding, long cursor, string type, CancellationToken ct)
    {
        // queue has no idempotency key. Reserve before the external call so even a crash
        // after enqueue but before the checkpoint cannot cause an automatic second wake.
        map[taskId] = binding with
        {
            After = cursor, Pending = cursor, LastEventType = type, LastDispatchedAt = DateTimeOffset.UtcNow,
            LastOutcome = "uncertain", LastError = null
        };
        Save(directory, map);
        var workspace = Path.GetFileName(directory);
        var prompt = $"Cyberdyne {type} for {workspace}/{taskId} (event {cursor}). Call workspace_index and task_get, verify the current gates and lease, then continue the existing brief. Do not merge or approve.";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        AgentApiResult result;
        try
        {
            result = await Queue(["queue", "--thread", binding.Thread.ToString(), "--message", prompt], timeout.Token);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Codex queue failed for {taskId} ({result.ExitCode}). Check the thread before retrying. {result.Stderr}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var timedOut = ex is OperationCanceledException or TimeoutException;
            var message = timedOut ? $"Timed out queueing {taskId} after 20s. Check the thread before retrying." : ex.Message;
            map[taskId] = map[taskId] with { LastOutcome = timedOut ? "timed_out" : "failed", LastError = message };
            Save(directory, map);
            throw new InvalidOperationException(message, ex);
        }
        map[taskId] = map[taskId] with
        {
            Pending = null, LastOutcome = "queue_accepted", DispatchedCount = binding.DispatchedCount + 1
        };
        Save(directory, map);
        log.LogInformation("Queued Codex wake for {Workspace}/{TaskId} at {Cursor}", workspace, taskId, cursor);
    }
}
