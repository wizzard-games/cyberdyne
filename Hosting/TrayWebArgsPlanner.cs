namespace Cyberdyne.Hosting;

/// <summary>
/// Computes the web host CLI arguments to forward when launching Cyberdyne in tray mode,
/// without reading process-global environment variables.
/// </summary>
public static class TrayWebArgsPlanner
{
    public static string[] PlanWebArgs(
        TrayCommandOptions options,
        CyberdyneEndpointOptions endpointOptions,
        string? aspNetCoreUrls = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(endpointOptions);

        var webArgs = options.ForwardedArgs.ToList();
        var hasExplicitUrlsArg = webArgs.Any(a =>
            a.Equals("--urls", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith("--urls=", StringComparison.OrdinalIgnoreCase));

        if (!hasExplicitUrlsArg && string.IsNullOrWhiteSpace(aspNetCoreUrls))
        {
            var baseUri = endpointOptions.GetBaseUri(CyberdyneEndpointOptions.DefaultBaseUrl);
            // Kestrel binds a *.localhost URL to loopback, which also serves plain localhost.
            // A second localhost URL on the same port would bind it twice and fail.
            webArgs.Add("--urls");
            webArgs.Add(baseUri.ToString().TrimEnd('/'));
        }

        return webArgs.ToArray();
    }
}
