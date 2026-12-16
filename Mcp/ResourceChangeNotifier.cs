using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Cyberdyne.Mcp;

/// <summary>
/// In-process pub/sub for MCP resource changes in a workspace: task state, review, attachment and
/// input-request changes, and skill file changes. Drives MCP <c>subscriptions/listen</c> push
/// notifications (<c>notifications/resources/updated</c> and <c>notifications/resources/list_changed</c>)
/// without polling.
/// </summary>
public sealed class ResourceChangeNotifier
{
    public const string TasksBoardUri = "cyberdyne://tasks";
    public const string TaskDetailUriPrefix = "cyberdyne://tasks/";
    public const string SkillUriPrefix = "skill://";

    private readonly ConcurrentDictionary<Guid, SubscriptionEntry> _subscriptions = new();

    public static string TaskUri(string taskId) =>
        $"{TaskDetailUriPrefix}{Uri.EscapeDataString(taskId)}";

    public static bool IsSupportedResourceUri(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return false;
        }

        if (string.Equals(uri, TasksBoardUri, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (uri.StartsWith(SkillUriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return uri.Length > SkillUriPrefix.Length;
        }

        return uri.StartsWith(TaskDetailUriPrefix, StringComparison.OrdinalIgnoreCase)
            && uri.Length > TaskDetailUriPrefix.Length
            && uri.IndexOf('/', TaskDetailUriPrefix.Length) < 0;
    }

    /// <param name="resourcesListChanged">Also receive <see cref="ResourceChange.ListChanged"/> when the workspace's skill files change.</param>
    public ResourceChangeSubscription Subscribe(
        string workspaceKey,
        IEnumerable<string> resourceUris,
        bool resourcesListChanged = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        ArgumentNullException.ThrowIfNull(resourceUris);

        return AddSubscription(workspaceKey, resourceUris, resourcesListChanged);
    }

    /// <summary>Receives each Task change in every workspace, including workspaces created later. For the web UI only.</summary>
    public ResourceChangeSubscription SubscribeToAllTasks() =>
        AddSubscription(workspaceKey: null, [TasksBoardUri], resourcesListChanged: false);

    private ResourceChangeSubscription AddSubscription(
        string? workspaceKey,
        IEnumerable<string> resourceUris,
        bool resourcesListChanged)
    {
        var watched = new HashSet<string>(
            resourceUris.Where(IsSupportedResourceUri),
            StringComparer.OrdinalIgnoreCase);

        var channel = Channel.CreateBounded<ResourceChange>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        var id = Guid.NewGuid();
        var entry = new SubscriptionEntry(workspaceKey, watched, resourcesListChanged, channel);
        _subscriptions[id] = entry;

        return new ResourceChangeSubscription(channel.Reader, () =>
        {
            if (_subscriptions.TryRemove(id, out var removed))
            {
                removed.Channel.Writer.TryComplete();
            }
        });
    }

    public void NotifyTaskChanged(string workspaceKey, string taskId, bool created = false)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        Publish(workspaceKey, [TaskUri(taskId), TasksBoardUri], listChanged: false, taskCreated: created);
    }

    /// <summary>
    /// Publishes a change to skill files: one update per changed <c>skill://</c> URI, and one list change,
    /// because <c>skills/list</c> carries each file's digest and so changes with every skill file.
    /// </summary>
    public void NotifySkillsChanged(string workspaceKey, IReadOnlyCollection<string> skillUris)
    {
        ArgumentNullException.ThrowIfNull(skillUris);
        if (skillUris.Count == 0)
        {
            return;
        }

        Publish(workspaceKey, skillUris, listChanged: true);
    }

    private void Publish(string workspaceKey, IEnumerable<string> uris, bool listChanged, bool taskCreated = false)
    {
        if (string.IsNullOrWhiteSpace(workspaceKey))
        {
            return;
        }

        var changedUris = uris.ToArray();
        foreach (var entry in _subscriptions.Values)
        {
            if (entry.WorkspaceKey is not null
                && !string.Equals(entry.WorkspaceKey, workspaceKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var uri in changedUris)
            {
                if (entry.WatchedUris.Contains(uri))
                {
                    entry.Channel.Writer.TryWrite(new ResourceChange(uri) { TaskCreated = taskCreated });
                }
            }

            if (listChanged && entry.ResourcesListChanged)
            {
                entry.Channel.Writer.TryWrite(ResourceChange.ListChanged);
            }
        }
    }

    private sealed record SubscriptionEntry(
        string? WorkspaceKey,
        HashSet<string> WatchedUris,
        bool ResourcesListChanged,
        Channel<ResourceChange> Channel);
}

/// <summary>One pushed change: a resource that changed, or, when <see cref="Uri"/> is null, the resource list.</summary>
public readonly record struct ResourceChange(string? Uri)
{
    public bool TaskCreated { get; init; }
    public static ResourceChange ListChanged => new(null);

    public bool IsListChanged => Uri is null;
}

public sealed class ResourceChangeSubscription(ChannelReader<ResourceChange> reader, Action dispose) : IDisposable
{
    private int _disposed;

    public ChannelReader<ResourceChange> Reader { get; } = reader;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            dispose();
        }
    }
}
