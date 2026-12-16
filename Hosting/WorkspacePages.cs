using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace Cyberdyne.Hosting;

/// <summary>
/// Serves a workspace's own HTML pages, with their CSS and images, from <c>.cyberdyne/pages/</c>. Agents
/// write these files and they may run inline script, so each response is sandboxed into an opaque origin:
/// a page cannot read the Cyberdyne UI, post its forms or call MCP, and it loads only from its own folder.
/// </summary>
public static class WorkspacePages
{
    private static readonly string Folder = Path.Combine(".cyberdyne", "pages");
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static async Task<IResult> GetAsync(
        string workspaceKey,
        string? path,
        HttpContext context,
        WorkspaceStore store,
        CancellationToken cancellationToken)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey)
            || await store.GetWorkspaceAsync(workspaceKey, cancellationToken) is not { RootPath: { Length: > 0 } rootPath })
        {
            return TypedResults.NotFound();
        }

        var pagesRoot = Path.GetFullPath(Path.Combine(rootPath, Folder));
        if (!Directory.Exists(pagesRoot))
        {
            return TypedResults.NotFound();
        }

        // The provider refuses `..`, absolute paths, and files that are hidden or start with a dot.
        using var files = new PhysicalFileProvider(pagesRoot);
        var requestPath = context.Request.Path.Value ?? "";
        if (!requestPath.EndsWith('/') && files.GetDirectoryContents(path ?? "").Exists)
        {
            // Relative links in a folder's index.html resolve only below a trailing slash.
            return TypedResults.LocalRedirect(
                $"{context.Request.PathBase}{context.Request.Path}/{context.Request.QueryString}");
        }

        var filePath = requestPath.EndsWith('/') ? $"{path?.TrimEnd('/')}/index.html" : path!;
        if (files.GetFileInfo(filePath) is not { Exists: true, PhysicalPath: { } physicalPath } file
            || !ContentTypes.TryGetContentType(physicalPath, out var contentType)
            || !IsServed(contentType)
            || !WorkspaceKnowledgeRoots.IsWithinRoot(FinalPath.Resolve(pagesRoot), FinalPath.Resolve(physicalPath)))
        {
            return TypedResults.NotFound();
        }

        var folderUrl = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/workspaces/{workspaceKey}/pages/";
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy =
            $"sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; default-src {folderUrl} 'unsafe-inline' data: blob:; "
            + "base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-cache";
        return TypedResults.PhysicalFile(physicalPath, contentType, lastModified: file.LastModified);
    }

    // Any website can run a localhost .js file through a script tag and read the data in it, and a sandboxed
    // page sends no header that tells its own requests from that website's. A browser does not let another
    // site read HTML, CSS or images, so scripts and data go inline in the HTML.
    private static bool IsServed(string contentType) =>
        contentType is "text/html" or "text/css" || contentType.StartsWith("image/", StringComparison.Ordinal);
}
