namespace Cyberdyne.Hosting;

/// <summary>
/// Computes the web host CLI arguments to forward to the web host,
/// without reading process-global environment variables.
/// </summary>
public static class WebArgsPlanner
{
    /// <summary>
    /// Adds <c>--urls</c> for the configured base URL when neither the arguments nor
    /// <c>ASPNETCORE_URLS</c> name one. Without it Kestrel listens on its own default, port 5000.
    /// </summary>
    public static string[] PlanWebArgs(
        IReadOnlyList<string> args,
        CyberdyneEndpointOptions endpointOptions,
        string? aspNetCoreUrls = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(endpointOptions);

        var webArgs = args.ToList();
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
