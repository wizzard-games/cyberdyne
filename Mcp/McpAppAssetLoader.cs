using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Cyberdyne.Mcp;

/// <summary>
/// Loads and caches self-contained MCP App HTML bundles (<c>ui://cyberdyne/*.html</c>)
/// from environment overrides, embedded resources, or the build output directory.
/// </summary>
public static class McpAppAssetLoader
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string LoadTaskHtml() => LoadHtml("task", "CYBERDYNE_TASK_APP_HTML");

    public static string LoadAssetHtml() => LoadHtml("asset", "CYBERDYNE_ASSET_APP_HTML");

    private static string LoadHtml(string appName, string envVar)
    {
        var overridePath = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return File.ReadAllText(overridePath, Encoding.UTF8);
        }

        return Cache.GetOrAdd(appName, static name => LoadBundledHtml(name));
    }

    private static string LoadBundledHtml(string appName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var suffix = $".McpApps.dist.{appName}.html";
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (resourceName is not null)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is not null)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
        }

        var fallbackPath = Path.Combine(AppContext.BaseDirectory, "McpApps", "dist", $"{appName}.html");
        if (File.Exists(fallbackPath))
        {
            return File.ReadAllText(fallbackPath, Encoding.UTF8);
        }

        throw new InvalidOperationException(
            $"MCP App HTML bundle '{appName}.html' was not found. Run 'npm --prefix McpApps run build' and rebuild.");
    }
}
