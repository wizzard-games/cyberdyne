using System.Diagnostics;
using Cyberdyne.Workflows;

namespace Cyberdyne.Hosting;

/// <summary>Serial delivery from either the remote SSE feed or the local event log.</summary>
public sealed class SidecarWatcher : IDisposable
{
    private readonly FileStream? _owner;
    private readonly string _path;
    private readonly bool _preview;
    public long? Cursor { get; private set; }

    public SidecarWatcher(string directory, bool preview = false)
    {
        Directory.CreateDirectory(directory);
        _preview = preview;
        _path = Path.Combine(directory, "cursor.txt");
        if (!preview)
            _owner = new FileStream(Path.Combine(directory, "watch.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(_path))
                Cursor = long.TryParse(ReadText(_path), out var value) && value >= 0
                    ? value : throw new InvalidDataException($"Invalid sidecar cursor at {_path}.");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose() => _owner?.Dispose();

    public void Advance(long cursor)
    {
        if (cursor <= Cursor) return;
        if (!_preview) Save(_path, cursor.ToString());
        Cursor = cursor;
    }

    public async Task DeliverAsync(WorkspaceEvent ev, Func<WorkspaceEvent, CancellationToken, Task> dispatch,
        CancellationToken ct)
    {
        if (ev.Cursor <= Cursor) return;
        await dispatch(ev, ct);
        Advance(ev.Cursor);
    }

    public Task StreamAsync(TaskWaitTarget target, IEnumerable<string> patterns, string? excludeActor,
        Func<WorkspaceEvent, CancellationToken, Task> dispatch, TextWriter error,
        HttpMessageHandler? handler, CancellationToken ct)
    {
        var options = new EventWaitOptions(patterns.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), null, null, null, excludeActor,
            Cursor, target.WorkspaceKey, target.BaseUri.ToString(), null);
        return EventWaitCommand.StreamEventsAsync(target, options,
            (ev, token) => DeliverAsync(ev, dispatch, token), error, handler, ct);
    }

    /// <summary>Reads a file that another thread can replace with <see cref="Save"/> at the same time.</summary>
    public static string ReadText(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    public static void Save(string path, string value)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(System.Text.Encoding.UTF8.GetBytes(value));
                file.Flush(flushToDisk: true);
            }
            Replace(temp, path);
        }
        finally { File.Delete(temp); }
    }

    // Windows refuses to replace a file while a reader has it open, and status pages read these files at any time.
    // Reads are short, so wait for them: up to 10 retries, 275 ms in total.
    private static void Replace(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt <= 10 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(5 * attempt);
            }
        }
    }

    public static async Task<AgentApiResult> RunProcessAsync(string executable, IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start {executable}.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return new AgentApiResult(process.ExitCode, await stdout, await stderr);
    }
}

public sealed record AgentApiResult(int ExitCode, string Stdout, string Stderr);
