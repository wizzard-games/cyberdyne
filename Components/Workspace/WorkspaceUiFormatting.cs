using Cyberdyne.Knowledge;
using Cyberdyne.Workflows;

namespace Cyberdyne.Components.Workspace;

internal static class WorkspaceUiFormatting
{
    public static readonly string[] TaskStatesOrder =
    [
        TaskLeaseStates.Open,
        TaskLeaseStates.InProgress,
        TaskLeaseStates.AwaitingReview,
        TaskLeaseStates.ChangesRequested,
        TaskLeaseStates.Approved,
        TaskLeaseStates.Completed
    ];

    public static string TabUrl(string workspaceKey, string tab) =>
        string.Equals(tab, "diff", StringComparison.OrdinalIgnoreCase)
            ? $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/diff"
            : $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab={Uri.EscapeDataString(tab)}";

    public static string DiffUrl(
        string workspaceKey,
        string? baseRef = null,
        string? headRef = null,
        string? commit = null,
        string? worktreePath = null,
        bool stagedOnly = false,
        bool mergeBase = false,
        string? pathFilter = null,
        string? taskId = null)
    {
        var url = $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/diff";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseRef)) parts.Add($"base={Uri.EscapeDataString(baseRef.Trim())}");
        if (!string.IsNullOrWhiteSpace(headRef)) parts.Add($"head={Uri.EscapeDataString(headRef.Trim())}");
        if (!string.IsNullOrWhiteSpace(commit)) parts.Add($"commit={Uri.EscapeDataString(commit.Trim())}");
        if (!string.IsNullOrWhiteSpace(worktreePath)) parts.Add($"worktree={Uri.EscapeDataString(worktreePath.Trim())}");
        if (stagedOnly) parts.Add("staged=1");
        if (mergeBase) parts.Add("mergeBase=1");
        if (!string.IsNullOrWhiteSpace(pathFilter)) parts.Add($"path={Uri.EscapeDataString(pathFilter.Trim())}");
        if (!string.IsNullOrWhiteSpace(taskId)) parts.Add($"taskId={Uri.EscapeDataString(taskId.Trim())}");
        return parts.Count == 0 ? url : $"{url}?{string.Join('&', parts)}";
    }

    public static string TaskFilterUrl(string workspaceKey, string state, string? selectedTaskId = null)
    {
        var url = TabUrl(workspaceKey, "tasks");
        if (!string.IsNullOrWhiteSpace(state)) url += $"&state={Uri.EscapeDataString(state)}";
        if (!string.IsNullOrWhiteSpace(selectedTaskId)) url += $"&taskId={Uri.EscapeDataString(selectedTaskId)}";
        return url;
    }

    public static string TaskDetailUrl(string workspaceKey, string taskId, string? selectedTaskState = null)
    {
        var url = $"{TabUrl(workspaceKey, "tasks")}&taskId={Uri.EscapeDataString(taskId)}";
        if (!string.IsNullOrWhiteSpace(selectedTaskState)) url += $"&state={Uri.EscapeDataString(selectedTaskState)}";
        return url;
    }

    public static string WorktreeFilterUrl(string workspaceKey, string filter)
    {
        var url = TabUrl(workspaceKey, "worktrees");
        if (!string.IsNullOrWhiteSpace(filter)) url += $"&wtState={Uri.EscapeDataString(filter)}";
        return url;
    }

    public static string WorktreeDetailUrl(string workspaceKey, string taskId, string? selectedWorktreeFilter = null)
    {
        var url = $"{TabUrl(workspaceKey, "worktrees")}&wt={Uri.EscapeDataString(taskId)}";
        if (!string.IsNullOrWhiteSpace(selectedWorktreeFilter)) url += $"&wtState={Uri.EscapeDataString(selectedWorktreeFilter)}";
        return url;
    }

    public static string InboxFilterUrl(string workspaceKey, string filter) =>
        string.IsNullOrEmpty(filter)
            ? TabUrl(workspaceKey, "inbox")
            : $"{TabUrl(workspaceKey, "inbox")}&inboxKind={Uri.EscapeDataString(filter)}";

    public static string InboxItemUrl(string workspaceKey, string itemId, string? selectedInboxFilter = null)
    {
        var url = $"{TabUrl(workspaceKey, "inbox")}&item={Uri.EscapeDataString(itemId)}";
        if (!string.IsNullOrWhiteSpace(selectedInboxFilter)) url += $"&inboxKind={Uri.EscapeDataString(selectedInboxFilter)}";
        return url;
    }

    public static string AssetFilterUrl(string workspaceKey, string filter) =>
        string.IsNullOrEmpty(filter)
            ? TabUrl(workspaceKey, "assets")
            : $"{TabUrl(workspaceKey, "assets")}&role={Uri.EscapeDataString(filter)}";

    public static string DocumentUrl(string workspaceKey, string searchQuery, string selectedKind, string documentId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=documents&search={Uri.EscapeDataString(searchQuery)}&kind={Uri.EscapeDataString(selectedKind)}&docId={Uri.EscapeDataString(documentId)}";

    /// <summary>A link to a document. The page moves to the other editor if <paramref name="tab"/> does not own it.</summary>
    public static string DocumentUrlFor(string workspaceKey, string documentId, string tab = "documents") =>
        $"{TabUrl(workspaceKey, tab)}&docId={Uri.EscapeDataString(documentId)}";

    public static string TagsUrl(string workspaceKey, KnowledgeTagSort sort) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=tags&tagSort={SortValue(sort)}";

    public static string SuggestionsFilterUrl(string workspaceKey, string status) =>
        string.IsNullOrEmpty(status)
            ? TabUrl(workspaceKey, "suggestions")
            : $"{TabUrl(workspaceKey, "suggestions")}&suggestionStatus={Uri.EscapeDataString(status)}";

    public static string SuggestionDetailUrl(string workspaceKey, string suggestionId, string? statusFilter = null)
    {
        var url = $"{TabUrl(workspaceKey, "suggestions")}&suggestionId={Uri.EscapeDataString(suggestionId)}";
        if (!string.IsNullOrWhiteSpace(statusFilter)) url += $"&suggestionStatus={Uri.EscapeDataString(statusFilter)}";
        return url;
    }

    public static string SuggestionAcceptAction(string workspaceKey, string suggestionId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/knowledge/suggestions/{Uri.EscapeDataString(suggestionId)}/accept";

    public static string SuggestionRejectAction(string workspaceKey, string suggestionId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/knowledge/suggestions/{Uri.EscapeDataString(suggestionId)}/reject";

    public static string TaskCreateAction(string workspaceKey) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/create";

    public static string TaskReviewAction(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/review";

    public static string TaskCompleteAction(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/complete";

    public static string TaskForceReleaseAction(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/release";

    public static string TaskDeleteAction(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/delete";

    public static string TaskRequestAnswerAction(string workspaceKey, string taskId, string requestId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/requests/{Uri.EscapeDataString(requestId)}/answer";

    public static string TaskAttachmentsAction(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}/tasks/{Uri.EscapeDataString(taskId)}/attachments";

    public static string TaskAttachmentUrl(string workspaceKey, TaskAttachment attachment) =>
        $"{TaskAttachmentsAction(workspaceKey, attachment.TaskId)}/{Uri.EscapeDataString(attachment.AttachmentId)}";

    public static string RoleTitle(string role) => role switch
    {
        TaskAttachmentRoles.Design => "Design",
        TaskAttachmentRoles.Asset => "Asset",
        _ => "Evidence"
    };

    public static string PriorityClass(int priority) => priority switch
    {
        >= 2 => "p-high",
        1 => "p-med",
        _ => ""
    };

    public static string ReviewBoxClass(string state) => state switch
    {
        TaskLeaseStates.AwaitingReview => "awaiting",
        TaskLeaseStates.Approved or TaskLeaseStates.Completed => "approved",
        TaskLeaseStates.ChangesRequested => "rejected",
        _ => ""
    };

    public static string ShortSha(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? "-" : sha.Length > 7 ? sha[..7] : sha;

    public static string ShortDate(DateTimeOffset? value) =>
        value?.ToString("yyyy-MM-dd HH:mm") ?? "-";

    public static string DateOrDash(DateTimeOffset? value) => value?.ToString("u") ?? "-";

    public static string TextOrDash(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : value;

    public static string Plural(int count) => count == 1 ? "" : "s";

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.##} MB"
    };

    /// <summary>Session ids are long GUIDs; the first block is enough to tell them apart on a card.</summary>
    public static string ShortActor(string actorId) =>
        actorId.Length > 12 && actorId[8] == '-' ? actorId[..8] : actorId;

    public static string SanitizeDomId(string value) =>
        new(value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());

    public static string AttachmentExtension(string fileName)
    {
        var extension = Path.GetExtension(fileName).TrimStart('.');
        return string.IsNullOrEmpty(extension) ? "FILE" : extension.ToUpperInvariant();
    }

    public static string BadgeClass(string? kind) => kind?.ToLowerInvariant() switch
    {
        "wiki" => "wiki",
        "view" => "view",
        "skill" => "skill",
        "agent" => "agent",
        "tag" => "tag",
        _ => "other"
    };

    public static string SortValue(KnowledgeTagSort sort) => sort switch
    {
        KnowledgeTagSort.Count => "count",
        KnowledgeTagSort.Order => "order",
        _ => "name"
    };

    public static string TreeIndent(int depth) => $"--tree-depth: {depth};";

    public static string StatusClass(string state) =>
        string.Equals(state, "indexed", StringComparison.OrdinalIgnoreCase) ? "status-pill ok" : "status-pill warn";

    public static string SeverityClass(string severity) =>
        severity.Equals("fatal", StringComparison.OrdinalIgnoreCase)
        || severity.Equals("error", StringComparison.OrdinalIgnoreCase)
        || severity.Equals("warning", StringComparison.OrdinalIgnoreCase)
            ? "status-pill warn"
            : "status-pill ok";

    public static string DiagnosticCountLabel(KnowledgeIndexSummary summary)
    {
        var count = summary.FatalCount + summary.ErrorCount + summary.WarningCount + summary.InfoCount;
        return count == 0
            ? "0"
            : $"{count} ({summary.FatalCount} fatal, {summary.ErrorCount} errors, {summary.WarningCount} warnings)";
    }
}
