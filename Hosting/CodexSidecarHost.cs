namespace Cyberdyne.Hosting;

/// <summary>Runs with the tray or headless web host. Binding the first Task opts a workspace in.</summary>
public sealed class CodexSidecarHost(CodexSidecar sidecar, ILogger<CodexSidecarHost> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = new Dictionary<string, Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var key in workers.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray())
                    workers.Remove(key);
                try
                {
                    foreach (var key in sidecar.Workspaces())
                        if (!workers.ContainsKey(key)) workers[key] = RunWorkerAsync(key, stoppingToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(ex, "Cannot discover Codex sidecars");
                }
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(workers.Values); }
    }

    private async Task RunWorkerAsync(string key, CancellationToken ct)
    {
        try
        {
            await sidecar.WatchAsync(key, ct);
            sidecar.Workers.TryRemove(key, out _);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { sidecar.Workers.TryRemove(key, out _); }
        catch (Exception ex)
        {
            sidecar.Workers[key] = new("Error", ex.Message);
            logger.LogError(ex, "Codex watcher for {Workspace} stopped. Check codex status for pending deliveries. Restarting.", key);
        }
    }
}
