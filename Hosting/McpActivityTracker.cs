namespace Cyberdyne.Hosting;

public sealed record McpActivitySnapshot(
    int InFlightCount,
    int CallsLastMinute,
    DateTimeOffset? LastActivityAt);

/// <summary>
/// Lightweight in-memory sliding-window tracker for MCP HTTP requests.
/// Does not persist state or track harness sessions.
/// </summary>
public sealed class McpActivityTracker(TimeProvider timeProvider)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _recentCalls = new();
    private int _inFlight;
    private DateTimeOffset? _lastActivityAt;

    public IDisposable TrackRequest()
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            _inFlight++;
            _lastActivityAt = now;
            _recentCalls.Enqueue(now);
            PruneLocked(now);
        }

        return new RequestScope(this);
    }

    public McpActivitySnapshot GetSnapshot()
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            PruneLocked(now);
            return new McpActivitySnapshot(_inFlight, _recentCalls.Count, _lastActivityAt);
        }
    }

    private void CompleteRequest()
    {
        lock (_gate)
        {
            if (_inFlight > 0)
            {
                _inFlight--;
            }
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        var cutoff = now - Window;
        while (_recentCalls.Count > 0 && _recentCalls.Peek() < cutoff)
        {
            _recentCalls.Dequeue();
        }
    }

    private sealed class RequestScope(McpActivityTracker tracker) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                tracker.CompleteRequest();
            }
        }
    }
}
