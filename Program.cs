using Cyberdyne.Components;
using Cyberdyne.Hosting;
using Cyberdyne.Knowledge;
using Cyberdyne.Logging;
using Cyberdyne.Mcp;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Cyberdyne.Workspaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

if (InitOptions.IsInitCommand(args))
{
    Environment.ExitCode = await CliHost.RunInitAsync(args);
    return;
}

if (TaskWaitCommand.IsTaskWaitCommand(args))
{
    Environment.ExitCode = await TaskWaitCommand.RunAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory);
    return;
}

if (EventWaitCommand.IsWaitCommand(args))
{
    Environment.ExitCode = await EventWaitCommand.RunWaitAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory);
    return;
}

if (EventWaitCommand.IsWatchCommand(args))
{
    Environment.ExitCode = await EventWaitCommand.RunWatchAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory);
    return;
}

if (args.Length > 0 && args[0].Equals("codex", StringComparison.OrdinalIgnoreCase))
{
    var storage = CyberdyneStorageOptions.FromEnvironment();
    using var logs = LoggerFactory.Create(b => b.AddConsole());
    var sidecar = new CodexSidecar(storage, new TaskLeaseStore(storage, TimeProvider.System), logs.CreateLogger<CodexSidecar>());
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    Environment.ExitCode = await sidecar.RunAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory, stop.Token);
    return;
}

if (AntigravitySidecarCommand.IsAntigravityCommand(args))
{
    Environment.ExitCode = await AntigravitySidecarCommand.RunAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory);
    return;
}

if (TrayCommandOptions.IsTrayCommand(args))
{
    Environment.ExitCode = await CliHost.RunTrayAsync(args, RunWebAsync);
    return;
}

var disableTray = args.Contains("--no-tray", StringComparer.OrdinalIgnoreCase)
    || string.Equals(Environment.GetEnvironmentVariable("CYBERDYNE_NO_TRAY"), "1", StringComparison.OrdinalIgnoreCase);

var defaultEndpointOptions = CyberdyneEndpointOptions.FromEnvironment();

await RunWebAsync(
    WebArgsPlanner.PlanWebArgs(args, defaultEndpointOptions, Environment.GetEnvironmentVariable("ASPNETCORE_URLS")),
    enableTray: !disableTray && OperatingSystem.IsWindows(),
    storageOptions: CyberdyneStorageOptions.FromEnvironment(),
    endpointOptions: defaultEndpointOptions);

static async Task RunWebAsync(
    string[] args,
    bool enableTray,
    CyberdyneStorageOptions storageOptions,
    CyberdyneEndpointOptions endpointOptions)
{
    var builder = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
        ? WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        })
        : WebApplication.CreateBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddConsole();
    builder.Logging.AddProvider(new CyberdyneFileLoggerProvider(Path.Combine(storageOptions.DataRoot, "logs")));
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents()
        // Markdown editing sends the textarea value with each input event.
        .AddHubOptions(options => options.MaximumReceiveMessageSize = 2 * 1024 * 1024);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(storageOptions.DataRoot, "keys")));
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton(endpointOptions);
    builder.Services.AddSingleton(storageOptions);
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<WorkspaceStore>();
    builder.Services.AddSingleton<WorkspaceRollupService>();
    builder.Services.AddSingleton<CyberdyneRulesEngine>();
    builder.Services.AddSingleton<RulesViewRenderer>();
    builder.Services.AddSingleton<KnowledgeIndexService>();
    builder.Services.AddSingleton<KnowledgePathRuleService>();
    builder.Services.AddSingleton<KnowledgeMutationService>();
    builder.Services.AddSingleton<IdeaService>();
    builder.Services.AddSingleton<KnowledgeSuggestionStore>();
    builder.Services.AddSingleton<KnowledgeQueryViewRenderer>();
    builder.Services.AddSingleton<KnowledgeTransclusionService>();
    builder.Services.AddSingleton<KnowledgeDocumentContentService>();
    builder.Services.AddSingleton<WorkspaceSkillsService>();
    builder.Services.AddSingleton<ResourceChangeNotifier>();
    builder.Services.AddSingleton<TaskLeaseStore>();
    builder.Services.AddSingleton<CodexSidecar>();
    builder.Services.AddHostedService<CodexSidecarHost>();
    builder.Services.AddSingleton<GitRepoInspector>();
    builder.Services.AddSingleton<GitHubWorktreeReader>();
    builder.Services.AddSingleton<WorktreeRemoteCache>();
    builder.Services.AddSingleton<GitLocalMerger>();
    builder.Services.AddSingleton<McpActivityTracker>();
    builder.Services.AddSingleton<McpDiagnosticsStore>();
    builder.Services.AddSingleton<TrayStatusService>();
    if (enableTray && OperatingSystem.IsWindows())
    {
        builder.Services.AddHostedService<WindowsTrayIconHost>();
    }
    builder.Services.AddScoped<McpWorkspaceContext>();
    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "cyberdyne",
                Title = "Cyberdyne",
                Version = "0.1.0"
            };
            options.Capabilities = new ServerCapabilities
            {
                Resources = new ResourcesCapability { Subscribe = true }
            };
            options.Filters.Request.ReadResourceFilters.Add(WorkspaceSkillsService.CreateSkillResourceReadFilter());
            options.Filters.Request.CallToolFilters.Add(TaskWorkflowTools.CreateRefusalFilter());
        })
        .WithHttpTransport(options =>
        {
            options.Stateless = true;
            // Stateless mode builds fresh server options for each request, so each workspace gets its own instructions.
            options.ConfigureSessionOptions = async (context, serverOptions, cancellationToken) =>
            {
                var workspace = await context.RequestServices.GetRequiredService<WorkspaceStore>()
                    .GetWorkspaceAsync(context.Request.RouteValues["workspaceKey"]?.ToString() ?? "", cancellationToken);
                var profile = await WorkspaceOnboardingProfile.ReadAsync(workspace, cancellationToken);
                var globalInstructions = WorkspaceOnboardingProfile.ReadGlobalInstructions(
                    context.RequestServices.GetRequiredService<CyberdyneStorageOptions>().GlobalKbRoot, workspace);
                serverOptions.ServerInstructions =
                    WorkspaceOnboardingProfile.ComposeServerInstructions(profile.Instructions, globalInstructions);
            };
        })
        .WithMcpApps()
        .WithSkills(WorkspaceSkillsService.ConfigureSkills)
        .WithSubscriptionsListenHandler(ResourceSubscriptionHandler.HandleListenAsync)
        .WithTaskWait()
        .WithTaskEvents()
        .AddCyberdyneMcpTools()
        .WithResources<WorkspaceResources>();

    var app = builder.Build();

    app.Lifetime.ApplicationStarted.Register(() => WarnIfExposed(app));

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
    }
    app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
    app.Use(async (context, next) =>
    {
        if (McpDiagnosticsMiddleware.IsMcpPath(context.Request.Path))
        {
            var tracker = context.RequestServices.GetRequiredService<McpActivityTracker>();
            var diagnostics = context.RequestServices.GetRequiredService<McpDiagnosticsStore>();
            var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Cyberdyne.Mcp.Requests");
            using var _ = tracker.TrackRequest();
            await McpDiagnosticsMiddleware.InvokeAsync(
                context,
                async ctx =>
                {
                    if (!McpOriginPolicy.IsAllowed(ctx.Request.Headers.Origin, endpointOptions))
                    {
                        // Without this, status code pages re-execute the POST against /not-found, where
                        // antiforgery turns the 403 into a 400.
                        if (ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } statusPages)
                        {
                            statusPages.Enabled = false;
                        }

                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }

                    await next();
                },
                diagnostics,
                timeProvider,
                logger);
            return;
        }

        await next();
    });
    app.Use(LogRequestFailuresAsync);
    app.UseAntiforgery();

    app.MapStaticAssets();
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();
    app.MapCyberdyneEndpoints();
    app.MapMcp("/workspaces/{workspaceKey}/mcp");

    await app.RunAsync();
}

static void WarnIfExposed(WebApplication app)
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
    if (addresses is null)
    {
        return;
    }

    foreach (var exposed in LoopbackAddresses.FindExposed(addresses))
    {
        app.Logger.LogWarning(
            "Cyberdyne listens on {Address}, which other machines can reach. Cyberdyne has no authentication: bind it to localhost only.",
            exposed);
    }
}

static async Task LogRequestFailuresAsync(HttpContext context, RequestDelegate next)
{
    var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Cyberdyne.Requests");

    try
    {
        await next(context);

        if (context.Response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            logger.LogError(
                "Request {Method} {Path} completed with status {StatusCode}.",
                context.Request.Method,
                context.Request.Path,
                context.Response.StatusCode);
        }
    }
    catch (Exception exception)
    {
        logger.LogError(
            exception,
            "Unhandled exception for request {Method} {Path}.",
            context.Request.Method,
            context.Request.Path);
        throw;
    }
}

public partial class Program;
