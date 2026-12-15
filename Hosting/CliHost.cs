using System.Diagnostics;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;

namespace Cyberdyne.Hosting;

/// <summary>
/// Handles CLI subcommands (<c>init</c> and <c>tray</c>) without mutating process-global
/// environment variables when handing off to the web host.
/// </summary>
public static class CliHost
{
    public static async Task<int> RunInitAsync(string[] args)
    {
        try
        {
            var projectDirectory = InitOptions.ResolveProjectDirectory(args) ?? Environment.CurrentDirectory;
            var options = InitOptions.FromArguments(args, projectDirectory);
            var storageOptions = new CyberdyneStorageOptions(options.ResolveDataRoot(projectDirectory));
            var store = new WorkspaceStore(storageOptions, TimeProvider.System);

            var result = await InitCommand.RunAsync(projectDirectory, options, store);

            Console.WriteLine(result.CreatedWorkspace
                ? $"Initialized Cyberdyne workspace '{result.WorkspaceKey}' ({result.WorkspaceName})."
                : $"Reusing Cyberdyne workspace '{result.WorkspaceKey}' ({result.WorkspaceName}).");
            Console.WriteLine($"Repo:      {projectDirectory}");
            Console.WriteLine($"Data root: {result.DataRoot}");
            Console.WriteLine($"MCP:       {result.EndpointUrl}");

            Console.WriteLine("Knowledge libraries:");
            foreach (var library in result.Libraries)
            {
                Console.WriteLine($"  {library.Key} -> {library.Path} @ {library.Mount} ({library.Visibility}/{library.Access})");
            }

            Console.WriteLine("Wrote:");
            foreach (var file in result.WrittenFiles)
            {
                Console.WriteLine($"  {file}");
            }

            foreach (var message in result.Messages)
            {
                Console.WriteLine(message);
            }

            await OfferClaudeDesktopAsync(options, result.EndpointUrl);

            Console.WriteLine();
            Console.WriteLine("Next steps:");
            Console.WriteLine("  - Start the Cyberdyne web app so harnesses can reach the Streamable HTTP MCP endpoint.");
            Console.WriteLine("  - Open this repo in your harness (Claude Code / Codex / Antigravity); it will call workspace_index.");

            return 0;
        }
        catch (Exception exception)
        {
            await Console.Error.WriteLineAsync($"Cyberdyne init failed: {exception.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Registers the Workspace with Claude Desktop, only on <c>--claude-desktop</c> or a yes at the prompt:
    /// the file belongs to the user's Claude app, not to the repo.
    /// </summary>
    private static async Task OfferClaudeDesktopAsync(InitOptions options, string endpointUrl)
    {
        if (!options.ClaudeDesktop && options.Type is not ("all" or "claude"))
        {
            return;
        }

        try
        {
            if (ClaudeDesktopConfig.Find() is not { } path)
            {
                if (options.ClaudeDesktop)
                {
                    throw new InvalidOperationException("The Claude Desktop config was not found. In Claude Desktop, open Settings > Developer > Edit Config once, then run init again.");
                }

                return;
            }

            if (await ClaudeDesktopConfig.FindServerAsync(path, endpointUrl) is { } existing)
            {
                Console.WriteLine($"Claude Desktop already has this Workspace as '{existing}'.");
                return;
            }

            if (!options.ClaudeDesktop && !ConfirmClaudeDesktop(path))
            {
                return;
            }

            var name = await ClaudeDesktopConfig.AddServerAsync(path, options.WorkspaceKey, endpointUrl);
            Console.WriteLine($"Added '{name}' to {path}. It needs Node.js. Restart Claude Desktop to load it.");
        }
        catch (Exception exception) when (!options.ClaudeDesktop)
        {
            await Console.Error.WriteLineAsync($"Claude Desktop was not set up: {exception.Message}");
        }
    }

    private static bool ConfirmClaudeDesktop(string path)
    {
        Console.WriteLine();
        if (Console.IsInputRedirected)
        {
            Console.WriteLine("The task widget's buttons work in Claude only through the Claude Desktop config. To add this Workspace to it, run init again with --claude-desktop.");
            return false;
        }

        Console.Write($"The task widget's buttons work in Claude only through the Claude Desktop config.{Environment.NewLine}Add this Workspace to {path}? [y/N] ");
        return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    public static async Task<int> RunTrayAsync(
        string[] args,
        Func<string[], bool, CyberdyneStorageOptions, CyberdyneEndpointOptions, Task> runWebAsync)
    {
        ArgumentNullException.ThrowIfNull(runWebAsync);

        if (!OperatingSystem.IsWindows())
        {
            await Console.Error.WriteLineAsync("Cyberdyne tray mode is currently supported on Windows only.");
            return 1;
        }

        var options = TrayCommandOptions.Parse(args);
        var storage = !string.IsNullOrWhiteSpace(options.DataRoot)
            ? new CyberdyneStorageOptions(options.DataRoot)
            : CyberdyneStorageOptions.FromEnvironment();
        var endpoint = !string.IsNullOrWhiteSpace(options.BaseUrl)
            ? new CyberdyneEndpointOptions(options.BaseUrl)
            : CyberdyneEndpointOptions.FromEnvironment();

        if (options.AutoStartToggle is bool autoStartEnabled)
        {
            WindowsAutoStart.SetEnabled(
                autoStartEnabled,
                dataRoot: storage.DataRoot,
                baseUrl: endpoint.BaseUrl?.ToString().TrimEnd('/'));
            Console.WriteLine(autoStartEnabled
                ? "Enabled Cyberdyne Windows logon auto-start."
                : "Disabled Cyberdyne Windows logon auto-start.");
            return 0;
        }

        if (!options.Background && !options.Foreground)
        {
            TrayCommandOptions.SpawnDetached(options);
            return 0;
        }

        using var singleInstance = new Mutex(true, TrayCommandOptions.SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            var url = endpoint.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl).ToString();
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return 0;
        }

        if (options.Background)
        {
            TrayCommandOptions.DetachConsoleIfWindows();
        }

        var webArgs = WebArgsPlanner.PlanWebArgs(
            options.ForwardedArgs,
            endpoint,
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));

        await runWebAsync(webArgs, true, storage, endpoint);
        return 0;
    }
}
