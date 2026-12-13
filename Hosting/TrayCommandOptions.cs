using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cyberdyne.Hosting;

public sealed record TrayCommandOptions(
    bool Background,
    bool Foreground,
    string? DataRoot,
    string? BaseUrl,
    bool? AutoStartToggle,
    string[] ForwardedArgs)
{
    public const string SingleInstanceMutexName = @"Local\Cyberdyne.Tray.SingleInstance";

    public static bool IsTrayCommand(string[] args)
    {
        return args.Length > 0 && string.Equals(args[0], "tray", StringComparison.OrdinalIgnoreCase);
    }

    public static TrayCommandOptions Parse(string[] args)
    {
        var background = false;
        var foreground = false;
        string? dataRoot = null;
        string? baseUrl = null;
        bool? autoStart = null;
        var forwarded = new List<string>();

        var start = IsTrayCommand(args) ? 1 : 0;
        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase))
            {
                background = true;
            }
            else if (string.Equals(arg, "--foreground", StringComparison.OrdinalIgnoreCase))
            {
                foreground = true;
            }
            else if (string.Equals(arg, "--data-root", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    throw new ArgumentException("Missing value for '--data-root'.", nameof(args));
                }

                dataRoot = args[++i];
            }
            else if (string.Equals(arg, "--base-url", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    throw new ArgumentException("Missing value for '--base-url'.", nameof(args));
                }

                baseUrl = args[++i];
            }
            else if (string.Equals(arg, "--autostart", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    throw new ArgumentException("Missing value for '--autostart'. Expected on, off, true, false, 1, or 0.", nameof(args));
                }

                autoStart = ParseAutoStartValue(args[++i]);
            }
            else
            {
                forwarded.Add(arg);
            }
        }

        return new TrayCommandOptions(background, foreground, dataRoot, baseUrl, autoStart, forwarded.ToArray());
    }

    public static IReadOnlyList<string> BuildTrayArguments(
        string? dataRoot = null,
        string? baseUrl = null,
        bool background = true,
        IEnumerable<string>? extraArgs = null)
    {
        var args = new List<string> { "tray" };
        if (background)
        {
            args.Add("--background");
        }

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            args.Add("--data-root");
            args.Add(dataRoot.Trim());
        }

        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            args.Add("--base-url");
            args.Add(baseUrl.Trim());
        }

        if (extraArgs is not null)
        {
            foreach (var extra in extraArgs)
            {
                args.Add(extra);
            }
        }

        return args;
    }

    public static void SpawnDetached(TrayCommandOptions options)
    {
        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine current executable path.");

        Process.Start(CreateDetachedStartInfo(options, exePath));
    }

    /// <summary>
    /// The start info for the background tray. It uses ShellExecute so the child inherits no handles:
    /// with <c>UseShellExecute = false</c>, .NET hands the caller's stdout/stderr to the child, and a
    /// caller that reads them through a pipe (a script, an agent's shell) waits as long as the tray runs.
    /// </summary>
    public static ProcessStartInfo CreateDetachedStartInfo(TrayCommandOptions options, string exePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (var arg in BuildTrayArguments(options.DataRoot, options.BaseUrl, background: true, options.ForwardedArgs))
        {
            psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    private static bool ParseAutoStartValue(string value)
    {
        if (value.Equals("on", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.Ordinal))
        {
            return true;
        }

        if (value.Equals("off", StringComparison.OrdinalIgnoreCase)
            || value.Equals("false", StringComparison.OrdinalIgnoreCase)
            || value.Equals("0", StringComparison.Ordinal))
        {
            return false;
        }

        throw new ArgumentException(
            $"Invalid value '{value}' for '--autostart'. Expected on, off, true, false, 1, or 0.",
            nameof(value));
    }

    public static void DetachConsoleIfWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            FreeConsole();
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();
}
