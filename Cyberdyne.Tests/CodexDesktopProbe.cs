using Cyberdyne.Hosting;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Cyberdyne.Tests;

public sealed class CodexDesktopProbe(ITestOutputHelper output)
{
    private sealed class DesktopFactAttribute : FactAttribute
    {
        public DesktopFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CYBERDYNE_PROBE_THREAD")))
                Skip = "Requires the UUID of a disposable Desktop conversation in CYBERDYNE_PROBE_THREAD.";
        }
    }

    [DesktopFact]
    public async Task WebHostDiscoversNewBindingAndQueuesOneRealMessage()
    {
        using var factory = new CyberdyneWebApplicationFactory();
        var queued = new TaskCompletionSource<AgentApiResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var web = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(provider => new CodexSidecar(
                provider.GetRequiredService<CyberdyneStorageOptions>(), provider.GetRequiredService<TaskLeaseStore>(),
                provider.GetRequiredService<ILogger<CodexSidecar>>())
            {
                Queue = async (args, ct) =>
                {
                    // Keep the real CLI and routing. Substitute a harmless prompt for the live continuation.
                    var command = args.ToArray();
                    command[^1] = command[^1].Split(". Call")[0] +
                        ". Scratch test only. Reply with this event ID and the marker from your first turn. No tools.";
                    if (Interlocked.Increment(ref calls) != 1) throw new InvalidOperationException("Duplicate queue.");
                    var result = await CodexSidecar.QueueAsync(command, ct);
                    queued.TrySetResult(result);
                    return result;
                }
            })));
        var tasks = web.Services.GetRequiredService<TaskLeaseStore>();
        var sidecar = web.Services.GetRequiredService<CodexSidecar>();
        const string workspace = "probe-ws";
        var task = await tasks.CreateTaskAsync(workspace, "Desktop queue probe", "Test");
        var claim = await tasks.ClaimTaskAsync(workspace, task.TaskId, "fixture");
        using var log = new StringWriter();
        var thread = Environment.GetEnvironmentVariable("CYBERDYNE_PROBE_THREAD")!;
        var code = await sidecar.RunAsync(["codex", "bind", task.TaskId, "--thread", thread,
            "--workspace", workspace], log, log, Environment.CurrentDirectory);
        Assert.True(code == 0, log.ToString());
        await tasks.SubmitForReviewAsync(workspace, task.TaskId, claim.LeaseToken!, "Review");
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(0, calls);
        await tasks.ReviewTaskAsync(workspace, task.TaskId, "fixture", true, "OK");
        var result = await queued.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, result.Stderr);
        output.WriteLine($"{task.TaskId}: {result.Stdout}");
        await Task.Delay(TimeSpan.FromSeconds(1));
        await sidecar.DeliverAsync(workspace, await tasks.ListEventsAfterAsync(workspace, 0), default);
        Assert.Equal(1, calls);
    }
}
