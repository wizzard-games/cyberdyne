using System.Collections.Concurrent;
using System.Text.Json;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

public sealed record WatcherStatus(string State, string? Error = null);
public sealed record ExternalWatcher(string Name, int Rules, Dictionary<string, string> Bindings,
    long? Cursor, DateTimeOffset? Modified);
public sealed record WakeTarget(string Harness, string Conversation, string Status, string Delivery,
    long? Event = null, string? Error = null)
{
    public string ShortId => Conversation[..Math.Min(8, Conversation.Length)];
    public string Tone => Delivery switch
    {
        "Failed" => "changes_requested",
        "Queue accepted" => "approved",
        _ when Delivery.StartsWith("Uncertain") => "awaiting_review",
        _ => "open"
    };
}

public sealed record SidecarStatus(bool Enabled, WatcherStatus Watcher, long? Cursor,
    Dictionary<string, CodexBinding> Bindings, List<ExternalWatcher> External, string? DiscoveryError)
{
    public IEnumerable<WakeTarget> Targets(AgentTask task)
    {
        if (Bindings.TryGetValue(task.TaskId, out var b) && task.Events.FirstOrDefault()?.EventId == b.Created)
            yield return new("Codex", b.Thread.ToString(), Watcher.State, b.Delivery,
                b.LastEventType != null ? b.After : b.Pending, b.LastError);
        foreach (var watcher in External)
            if (watcher.Bindings.TryGetValue(task.TaskId, out var id) && !string.IsNullOrWhiteSpace(id))
                yield return new("Antigravity", id, "Status unavailable", "External");
    }
}

public sealed partial class CodexSidecar
{
    internal ConcurrentDictionary<string, WatcherStatus> Workers { get; } = new();
    public string ExternalRoot { get; init; } = Path.Combine(AntigravitySidecarCommand.DefaultAntigravityConfigDir(), "sidecars");
    private static bool Enabled(string directory) => !File.Exists(Path.Combine(directory, "disabled"));

    public void SetEnabled(string workspace, bool enabled)
    {
        var directory = DirectoryFor(workspace);
        using var owner = new SidecarWatcher(directory);
        var path = Path.Combine(directory, "disabled");
        if (enabled) File.Delete(path);
        else SidecarWatcher.Save(path, DateTimeOffset.UtcNow.ToString("O"));
    }

    private static long? CursorAt(string directory)
    {
        var path = Path.Combine(directory, "cursor.txt");
        return File.Exists(path) && long.TryParse(SidecarWatcher.ReadText(path), out var cursor) ? cursor : null;
    }

    public SidecarStatus Inspect(string workspace)
    {
        var directory = DirectoryFor(workspace);
        var enabled = Enabled(directory);
        var status = Workers.GetValueOrDefault(workspace) ?? new WatcherStatus("Idle");
        Dictionary<string, CodexBinding> bindings = [];
        long? cursor = null;
        try
        {
            bindings = Read(directory);
            foreach (var (key, value) in bindings)
                if (value is null) throw new InvalidDataException($"Missing binding for {key}.");
            cursor = CursorAt(directory);
            if (!enabled) status = new("Disabled");
            else if (bindings.Count == 0) status = new("Idle");
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            bindings = [];
            status = new("Error", ex.Message);
        }

        List<ExternalWatcher> external = [];
        string? error = null;
        try
        {
            var folders = Directory.Exists(ExternalRoot) ? Directory.EnumerateDirectories(ExternalRoot) : [];
            foreach (var folder in folders)
            {
                try
                {
                    var path = Path.Combine(folder, "watcher-config.json");
                    if (!File.Exists(path)) continue;
                    var config = JsonSerializer.Deserialize<AntigravityWatcherConfig>(File.ReadAllText(path), CyberdyneJson.Compact);
                    if (config?.Workspace != workspace) continue;
                    var state = Path.Combine(folder, "state");
                    var map = AntigravitySidecarCommand.ReadConversationMap(Path.Combine(state, "task-conversations.json"));
                    var file = new FileInfo(Path.Combine(state, "cursor.txt"));
                    external.Add(new(Path.GetFileName(folder), config.Rules?.Count ?? 0, map, CursorAt(state),
                        file.Exists ? file.LastWriteTimeUtc : null));
                }
                catch (Exception ex) when (IsReadError(ex)) { error = ex.Message; }
            }
        }
        catch (Exception ex) when (IsReadError(ex)) { error = ex.Message; }
        return new(enabled, status, cursor, bindings, external, error);
    }

    private static bool IsReadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    // Reject actions from a stale browser view, including a retry of a different pending event.
    public async Task ChangeAsync(string workspace, string taskId, string action, Guid thread, long created,
        long? pending, CancellationToken ct = default)
    {
        var directory = DirectoryFor(workspace);
        using var owner = new SidecarWatcher(directory);
        var map = Read(directory);
        if (!map.TryGetValue(taskId, out var b) || b.Thread != thread || b.Created != created || b.Pending != pending)
            throw new ArgumentException("The binding changed. Refresh Sidecars.");
        await ApplyAsync(directory, map, taskId, action, ct);
    }

    private async Task ApplyAsync(string directory, Dictionary<string, CodexBinding> map, string taskId,
        string action, CancellationToken ct)
    {
        if (action == "unbind")
        {
            map.Remove(taskId);
            if (map.Count == 0) File.Delete(MapPath(directory));
            else Save(directory, map);
            return;
        }
        if (!map.TryGetValue(taskId, out var prior) || prior.Pending is not long pending)
            throw new ArgumentException("No uncertain delivery.");
        if (action == "clear-pending")
        {
            map[taskId] = prior with { Pending = null, LastOutcome = "cleared", LastError = null };
            Save(directory, map);
            return;
        }
        if (action != "retry") throw new ArgumentException("Unknown action.");
        if (!Enabled(directory)) throw new ArgumentException("Watcher disabled.");
        var current = await tasks.GetTaskAsync(Path.GetFileName(directory), taskId, ct);
        var ev = current?.Events.FirstOrDefault(e => e.EventId == pending);
        if (current == null || ev == null || !IsWake(WorkspaceEventTypes.FromTaskAction(ev.Action)) ||
            !IsCurrent(current, prior, pending))
            throw new ArgumentException("The event is stale or still gated.");
        await SendAsync(directory, map, taskId, prior, pending, WorkspaceEventTypes.FromTaskAction(ev.Action), ct);
    }
}
