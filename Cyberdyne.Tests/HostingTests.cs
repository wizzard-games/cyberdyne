using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Cyberdyne.Hosting;
using Cyberdyne.Logging;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class HostingTests
{
    [Fact]
    public void EndpointOptions_PreferConfiguredHttpsBaseUrl()
    {
        var options = new CyberdyneEndpointOptions("https://localhost:9003");
        var endpoint = options.GetWorkspaceMcpEndpoint("my-project", "http://localhost:9003/");

        Assert.Equal("https://localhost:9003/workspaces/my-project/mcp", endpoint);
    }

    [Fact]
    public void EndpointOptions_FallBackToNavigationBaseUri()
    {
        var options = new CyberdyneEndpointOptions(null);
        var endpoint = options.GetWorkspaceMcpEndpoint("my-project", "https://localhost:9003/");

        Assert.Equal("https://localhost:9003/workspaces/my-project/mcp", endpoint);
    }

    [Fact]
    public void EndpointOptions_RejectBaseUrlPaths()
    {
        Assert.Throws<ArgumentException>(() => new CyberdyneEndpointOptions("https://localhost:9003/base"));
        Assert.Throws<ArgumentException>(() => new CyberdyneEndpointOptions("file:///tmp/cyberdyne"));
    }

    [Fact]
    public void McpActivityTracker_CountsInFlightCallsAndExpiresSlidingWindow()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero));
        var tracker = new McpActivityTracker(clock);

        var idle = tracker.GetSnapshot();
        Assert.Equal(0, idle.InFlightCount);
        Assert.Equal(0, idle.CallsLastMinute);
        Assert.Null(idle.LastActivityAt);

        using (tracker.TrackRequest())
        {
            var active = tracker.GetSnapshot();
            Assert.Equal(1, active.InFlightCount);
            Assert.Equal(1, active.CallsLastMinute);
        }

        var afterComplete = tracker.GetSnapshot();
        Assert.Equal(0, afterComplete.InFlightCount);
        Assert.Equal(1, afterComplete.CallsLastMinute);

        clock.Advance(TimeSpan.FromSeconds(61));
        var expired = tracker.GetSnapshot();
        Assert.Equal(0, expired.CallsLastMinute);
    }

    [Fact]
    public void McpDiagnosticsStore_BuffersRecentCallsWritesJsonlAndTailsLogs()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 10, 21, 30, 0, TimeSpan.Zero));
        var logDir = Path.Combine(temp.Root, "logs");
        var store = new McpDiagnosticsStore(logDir, clock, capacity: 3);

        store.Record(new McpRequestLogEntry(clock.GetUtcNow(), "alpha", null, "POST", "/workspaces/alpha/mcp", null, "initialize", null, "1", 200, 4.2, null, null));
        clock.Advance(TimeSpan.FromSeconds(1));
        store.Record(new McpRequestLogEntry(clock.GetUtcNow(), "alpha", "reviewer", "POST", "/workspaces/alpha/a/reviewer/mcp", null, "tools/call", "task_get", "2", 500, 12.5, null, "Boom"));
        clock.Advance(TimeSpan.FromSeconds(1));
        store.Record(new McpRequestLogEntry(clock.GetUtcNow(), "beta", null, "POST", "/workspaces/beta/mcp", null, "tools/list", null, "3", 200, 2.1, null, null));
        clock.Advance(TimeSpan.FromSeconds(1));
        store.Record(new McpRequestLogEntry(clock.GetUtcNow(), "alpha", "reviewer", "POST", "/workspaces/alpha/a/reviewer/mcp", null, "resources/read", "cyberdyne://tasks", "4", 200, 3.0, null, null));

        var snapshot = store.GetSnapshot(limit: 10);
        Assert.Equal(4L, snapshot.TotalRequests);
        Assert.Equal(1L, snapshot.ErrorCount);
        Assert.Equal(3, snapshot.BufferedCount);
        Assert.Equal(3, snapshot.Entries.Count);
        Assert.Equal("4", snapshot.Entries[0].RpcId);
        Assert.Equal("2", snapshot.Entries[2].RpcId);

        var errorsOnly = store.GetSnapshot(errorsOnly: true);
        Assert.Equal("Boom", Assert.Single(errorsOnly.Entries).Error);

        var betaOnly = store.GetSnapshot(workspaceKey: "beta");
        Assert.Equal("tools/list", Assert.Single(betaOnly.Entries).RpcMethod);

        var agentOnly = store.GetSnapshot(agentKey: "reviewer");
        Assert.Equal(2, agentOnly.Entries.Count);

        var tail = store.ReadLogTail("mcp", lines: 2);
        Assert.True(tail.Exists);
        Assert.Equal(2, tail.Lines.Count);
        var allLines = File.ReadAllLines(tail.FilePath);
        Assert.Equal(4, allLines.Length);
        using var parsed = JsonDocument.Parse(allLines[^1]);
        Assert.Equal("cyberdyne://tasks", parsed.RootElement.GetProperty("target").GetString());
    }

    [Fact]
    public async Task McpDiagnosticsMiddleware_ExtractsJsonRpcFiltersHeadersAndRewindsBody()
    {
        using var temp = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 10, 21, 35, 0, TimeSpan.Zero));
        var store = new McpDiagnosticsStore(Path.Combine(temp.Root, "logs"), clock);

        const string payload = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"workspace_index"}}""";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/workspaces/cyberdyne/a/reviewer/mcp";
        context.Request.QueryString = new QueryString("?branch=main");
        context.Request.ContentType = "application/json";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        context.Request.Body = new MemoryStream(payloadBytes);
        context.Request.ContentLength = payloadBytes.Length;
        context.Request.Headers["User-Agent"] = "claude-code/2.0";
        context.Request.Headers["Mcp-Protocol-Version"] = "2026-07-28";
        context.Request.Headers["X-Cyberdyne-Cwd"] = @"C:\code\cyberdyne";
        context.Request.Headers["Authorization"] = "Bearer super-secret-token";
        context.Request.Headers["Cookie"] = "session=secret";

        string? downstreamBody = null;
        await McpDiagnosticsMiddleware.InvokeAsync(
            context,
            async ctx =>
            {
                using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                downstreamBody = await reader.ReadToEndAsync();
                ctx.Response.StatusCode = StatusCodes.Status200OK;
            },
            store,
            clock,
            NullLogger.Instance);

        Assert.Equal(payload, downstreamBody);

        var snapshot = store.GetSnapshot();
        var entry = Assert.Single(snapshot.Entries);
        Assert.Equal("cyberdyne", entry.WorkspaceKey);
        Assert.Equal("reviewer", entry.AgentKey);
        Assert.Equal("?branch=main", entry.QueryString);
        Assert.Equal("tools/call", entry.RpcMethod);
        Assert.Equal("workspace_index", entry.Target);
        Assert.Equal("7", entry.RpcId);
        Assert.Equal(200, entry.StatusCode);
        Assert.NotNull(entry.Headers);
        Assert.Equal("claude-code/2.0", entry.Headers!["User-Agent"]);
        Assert.Equal("2026-07-28", entry.Headers["Mcp-Protocol-Version"]);
        Assert.Equal(@"C:\code\cyberdyne", entry.Headers["X-Cyberdyne-Cwd"]);
        Assert.False(entry.Headers.ContainsKey("Authorization"));
        Assert.False(entry.Headers.ContainsKey("Cookie"));
    }

    [Fact]
    public async Task TrayStatusService_AggregatesLeasesReviewInboxAndFormatsTooltip()
    {
        using var data = TestDataRoot.Create();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero));
        var workspaces = data.CreateStore(clock);
        var tasks = data.CreateTaskLeaseStore(clock);
        var tracker = new McpActivityTracker(clock);
        var endpoints = new CyberdyneEndpointOptions("https://localhost:9003");

        var ws = await workspaces.CreateWorkspaceAsync("Demo Repo", "demo-repo", data.Root, cancellationToken: default);
        var t1 = await tasks.CreateTaskAsync(ws.Key, "Active work", "desc");
        await tasks.ClaimTaskAsync(ws.Key, t1.TaskId, actorId: "agent-1");

        var t2 = await tasks.CreateTaskAsync(ws.Key, "Review work", "desc");
        var claimed2 = await tasks.ClaimTaskAsync(ws.Key, t2.TaskId, actorId: "agent-2");
        await tasks.SubmitForReviewAsync(ws.Key, t2.TaskId, claimed2.LeaseToken!, "done", null, null, null);

        using var scope = tracker.TrackRequest();

        var service = new TrayStatusService(workspaces, tasks, tracker, endpoints);
        var snapshot = await service.CaptureAsync();

        Assert.Equal(1, snapshot.WorkspaceCount);
        Assert.Equal(1, snapshot.ActiveLeaseCount);
        Assert.Equal(1, snapshot.AwaitingReviewCount);
        Assert.Equal(1, snapshot.InFlightMcpCalls);

        var tooltip = TrayStatusFormatter.FormatTooltip(snapshot);
        Assert.Contains("1 active", tooltip, StringComparison.Ordinal);
        Assert.Contains("1 review", tooltip, StringComparison.Ordinal);
        Assert.Contains("1 live MCP", tooltip, StringComparison.Ordinal);
        Assert.True(tooltip.Length <= 127, "Tooltip must fit Win32 NOTIFYICONDATAW.szTip limit.");

        var idleTooltip = TrayStatusFormatter.FormatTooltip(new TrayStatusSnapshot(0, 0, 0, 0, 0, 0, []));
        Assert.Equal("Cyberdyne — Idle", idleTooltip);
    }

    [Fact]
    public void TrayCommandOptions_AndWindowsAutoStartCommandLineFormatCleanly()
    {
        Assert.True(TrayCommandOptions.IsTrayCommand(["tray", "--background"]));
        Assert.False(TrayCommandOptions.IsTrayCommand(["init"]));
        Assert.True(InitOptions.IsInitCommand(["init", "--name", "demo"]));
        Assert.False(InitOptions.IsInitCommand(["tray", "--data-root", "init"]));
        Assert.False(InitOptions.IsInitCommand([]));

        var parsed = TrayCommandOptions.Parse(["tray", "--background", "--data-root", @"C:\my data", "--base-url", "https://localhost:9003", "--autostart", "on", "--urls", "https://localhost:9003"]);
        Assert.True(parsed.Background);
        Assert.False(parsed.Foreground);
        Assert.Equal(@"C:\my data", parsed.DataRoot);
        Assert.Equal("https://localhost:9003", parsed.BaseUrl);
        Assert.True(parsed.AutoStartToggle);
        Assert.Equal<string>(["--urls", "https://localhost:9003"], parsed.ForwardedArgs);

        // The background tray must inherit no handles, or a caller that pipes `cyberdyne tray` waits as long as the tray runs.
        var spawn = TrayCommandOptions.CreateDetachedStartInfo(parsed, @"C:\tools\cyberdyne.exe");
        Assert.True(spawn.UseShellExecute);
        Assert.Equal(ProcessWindowStyle.Hidden, spawn.WindowStyle);
        Assert.Equal<string>(
            ["tray", "--background", "--data-root", @"C:\my data", "--base-url", "https://localhost:9003", "--urls", "https://localhost:9003"],
            spawn.ArgumentList);

        var cmd = WindowsAutoStart.BuildCommandLine(@"C:\Program Files\Cyberdyne\cyberdyne.exe", @"C:\my data", "https://localhost:9003");
        Assert.Equal("\"C:\\Program Files\\Cyberdyne\\cyberdyne.exe\" tray --background --data-root \"C:\\my data\" --base-url https://localhost:9003", cmd);
    }

    [Fact]
    public void EmbeddedFaviconIco_ResolvesValidPngFramesForTraySizes()
    {
        var assembly = typeof(CyberdyneEndpointOptions).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith("favicon.ico", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(resourceName);

        using var stream = assembly.GetManifestResourceStream(resourceName!)!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var icoBytes = ms.ToArray();
        Assert.True(icoBytes.Length > 100);

        if (OperatingSystem.IsWindows())
        {
            var frame16 = WindowsTrayIconHost.SelectBestIcoFrame(icoBytes, 16);
            var frame32 = WindowsTrayIconHost.SelectBestIcoFrame(icoBytes, 32);
            Assert.True(frame16.Length > 8 && frame16[0] == 0x89 && frame16[1] == (byte)'P' && frame16[2] == (byte)'N' && frame16[3] == (byte)'G');
            Assert.True(frame32.Length > 8 && frame32[0] == 0x89 && frame32[1] == (byte)'P' && frame32[2] == (byte)'N' && frame32[3] == (byte)'G');
        }
    }
}
