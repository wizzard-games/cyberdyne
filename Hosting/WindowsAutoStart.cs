using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cyberdyne.Hosting;

/// <summary>
/// Manages the per-user Windows logon auto-start entry under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> without external dependencies.
/// </summary>
public static class WindowsAutoStart
{
    public const string ValueName = "Cyberdyne";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static readonly nint HkeyCurrentUser = unchecked((nint)0x80000001);
    private const uint KeyQueryValue = 0x0001;
    private const uint KeySetValue = 0x0002;
    private const uint RegSz = 1;

    public static string BuildCommandLine(string executablePath, string? dataRoot = null, string? baseUrl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        var parts = new List<string> { QuoteArgument(executablePath.Trim()) };
        foreach (var arg in TrayCommandOptions.BuildTrayArguments(dataRoot, baseUrl, background: true))
        {
            parts.Add(QuoteArgument(arg));
        }

        return string.Join(' ', parts);
    }

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        return IsEnabledWindows();
    }

    public static void SetEnabled(bool enabled, string? executablePath = null, string? dataRoot = null, string? baseUrl = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows auto-start is only supported on Windows.");
        }

        SetEnabledWindows(enabled, executablePath, dataRoot, baseUrl);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsEnabledWindows()
    {
        if (RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeyQueryValue, out var hKey) != 0)
        {
            return false;
        }

        try
        {
            uint type = 0;
            uint size = 0;
            var result = RegQueryValueExW(hKey, ValueName, 0, ref type, 0, ref size);
            return result == 0 && size > 2;
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetEnabledWindows(bool enabled, string? executablePath, string? dataRoot, string? baseUrl)
    {
        var openStatus = RegOpenKeyExW(HkeyCurrentUser, RunSubKey, 0, KeySetValue, out var hKey);
        if (openStatus != 0)
        {
            throw new InvalidOperationException($"Failed to open Windows Run registry key (error {openStatus}).");
        }

        try
        {
            if (!enabled)
            {
                RegDeleteValueW(hKey, ValueName);
                return;
            }

            var exe = string.IsNullOrWhiteSpace(executablePath)
                ? Environment.ProcessPath ?? throw new InvalidOperationException("Unable to determine current executable path.")
                : executablePath;

            var command = BuildCommandLine(exe, dataRoot, baseUrl);
            var bytes = System.Text.Encoding.Unicode.GetBytes(command + '\0');
            var setStatus = RegSetValueExW(hKey, ValueName, 0, RegSz, bytes, (uint)bytes.Length);
            if (setStatus != 0)
            {
                throw new InvalidOperationException($"Failed to write Windows Run registry value (error {setStatus}).");
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static string QuoteArgument(string value)
    {
        return value.Contains(' ') || value.Contains('\t')
            ? $"\"{value.Replace("\"", "\\\"")}\""
            : value;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string lpSubKey, uint ulOptions, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(nint hKey, string lpValueName, nint lpReserved, ref uint lpType, nint lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(nint hKey, string lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(nint hKey, string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);
}
