namespace Cyberdyne.Hosting;

public sealed record CyberdyneEndpointOptions
{
    public const string DefaultBaseUrl = "http://localhost:9003";

    public CyberdyneEndpointOptions(string? baseUrl)
    {
        BaseUrl = NormalizeBaseUrl(baseUrl);
    }

    public Uri? BaseUrl { get; }

    public static CyberdyneEndpointOptions FromEnvironment()
    {
        return new CyberdyneEndpointOptions(Environment.GetEnvironmentVariable("CYBERDYNE_BASE_URL"));
    }

    public Uri GetBaseUri(string fallbackBaseUri)
    {
        if (BaseUrl is not null)
        {
            return BaseUrl;
        }

        if (!Uri.TryCreate(fallbackBaseUri, UriKind.Absolute, out var fallback)
            || (fallback.Scheme != Uri.UriSchemeHttp && fallback.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Fallback base URI must be an absolute HTTP or HTTPS URL.", nameof(fallbackBaseUri));
        }

        return EnsureTrailingSlash(fallback);
    }

    public string GetWorkspaceMcpEndpoint(string workspaceKey, string fallbackBaseUri = DefaultBaseUrl)
    {
        return new Uri(GetBaseUri(fallbackBaseUri), $"workspaces/{workspaceKey}/mcp").ToString();
    }

    public string GetWorkspaceUiUrl(string workspaceKey, string? tab = null, string fallbackBaseUri = DefaultBaseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);

        var relative = string.IsNullOrWhiteSpace(tab)
            ? $"workspaces/{Uri.EscapeDataString(workspaceKey)}"
            : $"workspaces/{Uri.EscapeDataString(workspaceKey)}?tab={Uri.EscapeDataString(tab.Trim())}";

        return new Uri(GetBaseUri(fallbackBaseUri), relative).ToString();
    }

    private static Uri? NormalizeBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("CYBERDYNE_BASE_URL must be an absolute HTTP or HTTPS URL.", nameof(baseUrl));
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("CYBERDYNE_BASE_URL must not include a query string or fragment.", nameof(baseUrl));
        }

        if (uri.AbsolutePath != "/")
        {
            throw new ArgumentException("CYBERDYNE_BASE_URL must not include a path.", nameof(baseUrl));
        }

        return EnsureTrailingSlash(uri);
    }

    private static Uri EnsureTrailingSlash(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            Path = "/",
            Query = "",
            Fragment = ""
        };

        return builder.Uri;
    }
}
