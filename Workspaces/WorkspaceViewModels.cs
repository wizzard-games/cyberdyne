using Cyberdyne.Knowledge;
using Cyberdyne.Workflows;

namespace Cyberdyne.Workspaces;

public sealed record WorkspaceInboxItem(
    string ItemId,
    string Kind,
    string TypeLabel,
    string Headline,
    AgentTask Task,
    TaskInputRequest? Request,
    string? AgentKey,
    DateTimeOffset CreatedAt);

public static class WorkspaceInbox
{
    public static IReadOnlyList<WorkspaceInboxItem> BuildItems(IReadOnlyList<AgentTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        var items = new List<WorkspaceInboxItem>();
        var running = tasks.Where(t => t.HasActiveLease).Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            foreach (var req in task.Requests.Where(r => r.IsOpen))
            {
                items.Add(new WorkspaceInboxItem(
                    $"req:{req.RequestId}",
                    "question",
                    "Question",
                    req.Prompt,
                    task,
                    req,
                    req.AgentKey ?? task.Lease?.AgentKey ?? task.RequiredAgentKey,
                    req.CreatedAt));
            }

            if (task.HasExpiredLease)
            {
                items.Add(new WorkspaceInboxItem($"expired:{task.TaskId}", "expired", "Expired lease", task.Title,
                    task, null, task.Lease?.AgentKey, task.Lease?.ExpiresAt ?? task.UpdatedAt));
            }

            // The orchestrator reviews the work of its project. When no session runs the project, the review goes up to the user.
            if (task.State == TaskLeaseStates.AwaitingReview
                && !(task.OrchestratorMayApprove && running.Contains(task.ParentTaskId!)))
            {
                var isDesign = TaskSignOffRules.HasDesigns(task);
                items.Add(new WorkspaceInboxItem(
                    $"rev:{task.TaskId}",
                    isDesign ? "signoff" : "review",
                    isDesign ? "Sign-off" : "Review",
                    task.Review?.Summary is { Length: > 0 } summary ? summary : task.Title,
                    task,
                    null,
                    task.Lease?.AgentKey ?? task.RequiredAgentKey,
                    task.UpdatedAt));
            }
        }

        return items
            .OrderByDescending(i => i.CreatedAt)
            .ToArray();
    }

    public static IReadOnlyList<WorkspaceInboxItem> Filter(
        IReadOnlyList<WorkspaceInboxItem> items,
        string? filter)
    {
        ArgumentNullException.ThrowIfNull(items);

        return filter switch
        {
            "expired" => items.Where(i => i.Kind == "expired").ToArray(),
            "question" => items.Where(i => i.Kind == "question").ToArray(),
            "review" => items.Where(i => i.Kind is "signoff" or "review").ToArray(),
            _ => items
        };
    }
}

public static class TaskSignOffRules
{
    public static bool HasDesigns(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.HasDesigns;
    }

    public static bool IsSignOffMode(AgentTask? task) =>
        task is not null
        && task.State == TaskLeaseStates.AwaitingReview
        && HasDesigns(task);

    public static IReadOnlyList<TaskAttachment> AttachmentsInRole(AgentTask task, string role)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Attachments.Where(a => a.Role == role).ToList();
    }

    /// <summary>The images the viewer pages through: Designs first, then Evidence, then Assets.</summary>
    public static IReadOnlyList<TaskAttachment> ViewerImages(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return TaskAttachmentRoles.All
            .SelectMany(role => task.Attachments.Where(a => a.Role == role && a.IsImage))
            .ToList();
    }

    public static int ViewerIndex(AgentTask task, TaskAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(attachment);

        var images = ViewerImages(task);
        for (var i = 0; i < images.Count; i++)
        {
            if (images[i].AttachmentId == attachment.AttachmentId)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The latest accept or reject of a Task: who signed off (or asked for changes) and when.</summary>
    public static AgentTaskEvent? LastReviewEvent(AgentTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Events
            .Where(e => e.Action is "review_accept" or "review_reject")
            .MaxBy(e => e.EventId);
    }

    public static string FormatState(string state) =>
        string.IsNullOrEmpty(state) ? "" : state.Replace('_', ' ');
}

public static class AssetsGallery
{
    public const string SignOffFilter = "signoff";

    public static readonly IReadOnlyList<(string Filter, string Label)> Filters =
    [
        ("", "All"),
        (TaskAttachmentRoles.Design, "design"),
        (TaskAttachmentRoles.Evidence, "evidence"),
        (TaskAttachmentRoles.Asset, "asset"),
        (SignOffFilter, "waiting for sign-off")
    ];

    public static bool Matches(AgentTask task, TaskAttachment attachment, string? filter)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(attachment);

        return filter switch
        {
            null or "" => true,
            SignOffFilter => attachment.Role == TaskAttachmentRoles.Design && task.State == TaskLeaseStates.AwaitingReview,
            _ => attachment.Role == filter
        };
    }

    public static int Count(IReadOnlyList<AgentTask> tasks, string? filter)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return tasks.Sum(task => task.Attachments.Count(attachment => Matches(task, attachment, filter)));
    }

    /// <summary>Tasks with a matching attachment; designs that wait for sign-off come first.</summary>
    public static IReadOnlyList<AgentTask> BuildGroups(IReadOnlyList<AgentTask> tasks, string? filter)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return tasks
            .Where(task => task.Attachments.Any(attachment => Matches(task, attachment, filter)))
            .OrderBy(task => task.State == TaskLeaseStates.AwaitingReview && TaskSignOffRules.HasDesigns(task) ? 0 : 1)
            .ThenByDescending(task => task.UpdatedAt)
            .ToList();
    }
}

public sealed class DocumentTreeNode(string name, string path)
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    public SortedDictionary<string, DocumentTreeNode> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<KnowledgeDocumentSummary> Documents { get; } = [];
    public int DocumentCount => Documents.Count + Folders.Values.Sum(folder => folder.DocumentCount);
}

public sealed record DocumentTreeRow(
    int Depth,
    string Name,
    string Path,
    bool IsFolder,
    int DocumentCount,
    KnowledgeDocumentSummary? Document)
{
    public static DocumentTreeRow Folder(int depth, string name, string path, int documentCount) =>
        new(depth, name, path, true, documentCount, null);

    public static DocumentTreeRow File(int depth, KnowledgeDocumentSummary document) =>
        new(depth, DocumentExplorerTree.DocumentTitle(document), $"{document.RootKey}/{document.RelativePath}", false, 1, document);
}

/// <summary>
/// Splits the documents between the two editors. Knowledge shows the <c>wiki/</c> folder of each library, or
/// everything outside <c>.cyberdyne/</c> in a library that has no <c>wiki/</c>. Files shows all the rest, so every
/// document is in exactly one editor.
/// </summary>
public static class DocumentEditors
{
    public const string WikiFolder = "wiki/";
    public const string WorkspaceFolder = ".cyberdyne/";

    public static IReadOnlySet<string> WikiLibraries(IEnumerable<KnowledgeDocumentSummary> documents) =>
        documents
            .Where(document => document.RelativePath.StartsWith(WikiFolder, StringComparison.OrdinalIgnoreCase))
            .Select(document => document.RootKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsKnowledge(string rootKey, string relativePath, IReadOnlySet<string> wikiLibraries) =>
        wikiLibraries.Contains(rootKey)
            ? relativePath.StartsWith(WikiFolder, StringComparison.OrdinalIgnoreCase)
            : !relativePath.StartsWith(WorkspaceFolder, StringComparison.OrdinalIgnoreCase);
}

public static class DocumentExplorerTree
{
    public static IReadOnlyList<KnowledgeDocumentSummary> FilterDocuments(
        IReadOnlyList<KnowledgeDocumentSummary>? documents,
        string? kind,
        string? searchQuery)
    {
        if (documents is null || documents.Count == 0)
        {
            return [];
        }

        IEnumerable<KnowledgeDocumentSummary> filtered = documents;
        if (!string.IsNullOrWhiteSpace(kind))
        {
            filtered = filtered.Where(d => string.Equals(d.Kind, kind, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            filtered = filtered.Where(d =>
                (d.Id?.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Title?.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.RelativePath?.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return filtered.ToArray();
    }

    public static IReadOnlyList<DocumentTreeRow> BuildRows(IReadOnlyList<KnowledgeDocumentSummary> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var root = new DocumentTreeNode("", "");
        foreach (var document in documents.OrderBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var parts = PathParts($"{document.RootKey}/{document.RelativePath}");
            var current = root;
            for (var index = 0; index < Math.Max(0, parts.Length - 1); index++)
            {
                var part = parts[index];
                if (!current.Folders.TryGetValue(part, out var child))
                {
                    var path = string.IsNullOrWhiteSpace(current.Path) ? part : $"{current.Path}/{part}";
                    child = new DocumentTreeNode(part, path);
                    current.Folders[part] = child;
                }

                current = child;
            }

            current.Documents.Add(document);
        }

        var rows = new List<DocumentTreeRow>();
        AppendRows(root, depth: 0, rows);
        return rows;
    }

    public static string DocumentTitle(KnowledgeDocumentSummary doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return string.IsNullOrWhiteSpace(doc.Title) ? LastPathSegment(doc.RelativePath) ?? doc.Id : doc.Title;
    }

    private static void AppendRows(DocumentTreeNode node, int depth, List<DocumentTreeRow> rows)
    {
        foreach (var folder in node.Folders.Values)
        {
            rows.Add(DocumentTreeRow.Folder(depth, folder.Name, folder.Path, folder.DocumentCount));
            AppendRows(folder, depth + 1, rows);
        }

        foreach (var document in node.Documents.OrderBy(DocumentTitle, StringComparer.OrdinalIgnoreCase))
        {
            rows.Add(DocumentTreeRow.File(depth, document));
        }
    }

    private static string[] PathParts(string? path) =>
        string.IsNullOrWhiteSpace(path)
            ? []
            : path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? LastPathSegment(string? path)
    {
        var parts = PathParts(path);
        return parts.Length == 0 ? null : parts[^1];
    }
}
