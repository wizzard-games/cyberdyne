using Cyberdyne.Knowledge;
using Cyberdyne.Storage;

namespace Cyberdyne.Workspaces;

/// <summary>An <c>.html</c> file under <c>.cyberdyne/pages/</c>. The path is relative and uses <c>/</c>.</summary>
public sealed record WorkspacePageFile(string Path, DateTimeOffset Modified);

/// <summary>Finds a workspace's custom pages and builds their URLs. <c>Hosting/WorkspacePages</c> serves them.</summary>
public static class WorkspacePageFiles
{
    // Skips links, so the walk cannot leave the folder or loop. ReparsePoint covers junctions too.
    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
    };

    public static string Folder(string rootPath) => Path.GetFullPath(Path.Combine(rootPath, ".cyberdyne", "pages"));

    /// <summary>The pages in path order. Leaves out dot files and dot folders, which the server refuses.</summary>
    public static IReadOnlyList<WorkspacePageFile> List(WorkspaceRecord workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace.RootPath) || Folder(workspace.RootPath) is var folder && !Directory.Exists(folder))
        {
            return [];
        }

        return new DirectoryInfo(folder).EnumerateFiles("*.html", Walk)
            .Select(file => new WorkspacePageFile(
                Path.GetRelativePath(folder, file.FullName).Replace('\\', '/'),
                file.LastWriteTimeUtc))
            .Where(page => !page.Path.Split('/').Any(segment => segment.StartsWith('.')))
            .OrderBy(page => page.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The page that a Knowledge doc links to by file path, or null when the link is not to a page.</summary>
    public static WorkspacePageFile? FindLinked(WorkspaceRecord workspace, KnowledgeDocumentDetail document, string target)
    {
        var path = Uri.UnescapeDataString(target.Split('?', '#')[0]);
        if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || path.Contains('\0')
            || string.IsNullOrWhiteSpace(workspace.RootPath)
            || WorkspaceKnowledgeRoots.Resolve(workspace).FirstOrDefault(root => root.Key == document.RootKey) is not { } root)
        {
            return null;
        }

        var documentPath = Path.GetFullPath(document.RelativePath, root.Path);
        var linked = Path.GetRelativePath(
            Folder(workspace.RootPath),
            Path.GetFullPath(path, Path.GetDirectoryName(documentPath)!)).Replace('\\', '/');
        return List(workspace).FirstOrDefault(page => string.Equals(page.Path, linked, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The URL that shows the page in the workspace UI.</summary>
    public static string TabUrl(string workspaceKey, string page) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=pages&page={Uri.EscapeDataString(page)}";

    /// <summary>The URL of the page itself.</summary>
    public static string FileUrl(string workspaceKey, string page) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/pages/{string.Join('/', page.Split('/').Select(Uri.EscapeDataString))}";
}
