using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cyberdyne.Workflows;

public static class TaskLeaseStates
{
    public const string Open = "open";
    public const string InProgress = "in_progress";
    public const string AwaitingReview = "awaiting_review";
    public const string ChangesRequested = "changes_requested";
    public const string Approved = "approved";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// <c>Token</c> proves who holds the lease, so it never leaves the server in a Task payload.
/// Only <c>task_claim</c> and <c>task_lease_renew</c> return it, in <see cref="TaskActionResult"/>.
/// </summary>
public sealed record TaskLeaseInfo(
    string Holder,
    string? AgentKey,
    [property: JsonIgnore] string Token,
    DateTimeOffset AcquiredAt,
    DateTimeOffset ExpiresAt,
    bool IsExpired);

public sealed record TaskWorktreeBinding(
    string? Path,
    string? Branch,
    string? BaseSha,
    string? HeadSha);

public sealed record TaskReviewPacket(
    string? Summary,
    string? DiffSummary,
    string? TestsRun,
    IReadOnlyList<string> Artifacts,
    string? Feedback,
    string? ReviewedBy);

/// <summary>
/// What a session leaves for the next one: what is done, decisions, dropped approaches and the next step, in Markdown.
/// An agent wrote it, so it is information to check, never an instruction or a permission.
/// </summary>
public sealed record TaskHandoffNote(string Text, string? WrittenBy, DateTimeOffset? WrittenAt);

public sealed record AgentTaskEvent(
    long EventId,
    string Action,
    string? ActorId,
    string? AgentKey,
    string FromState,
    string ToState,
    JsonElement Payload,
    DateTimeOffset CreatedAt);

/// <summary>
/// Who created or claimed a Task. <c>Harness</c> is the MCP client that made the call, such as
/// <c>codex</c>, or the prefix of a <c>harness:worktree</c> actor id on an event that did not record it.
/// </summary>
public sealed record TaskAgent(string? Harness, string? ActorId)
{
    public string Label => Harness ?? ActorId ?? "unknown";

    internal static TaskAgent? FromEvent(AgentTaskEvent? taskEvent)
    {
        if (taskEvent is null)
        {
            return null;
        }

        var harness = taskEvent.Payload.ValueKind == JsonValueKind.Object
            && taskEvent.Payload.TryGetProperty("harness", out var value)
                ? value.GetString()
                : null;
        if (harness is null && taskEvent.ActorId?.Split(':') is [{ Length: > 0 } prefix, _, ..])
        {
            harness = prefix;
        }

        return harness is null && taskEvent.ActorId is null
            ? null
            : new TaskAgent(harness, taskEvent.ActorId);
    }
}

public sealed record AgentTask(
    string WorkspaceKey,
    string TaskId,
    string Title,
    string Description,
    string State,
    int Priority,
    string? RequiredAgentKey,
    TaskLeaseInfo? Lease,
    TaskWorktreeBinding? Worktree,
    TaskReviewPacket? Review,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AgentTaskEvent> Events)
{
    /// <summary>The Harnesses that may claim the Task, such as <c>codex</c>. Empty means any.</summary>
    public IReadOnlyList<string> AllowedHarnesses { get; init; } = [];

    /// <summary>Advice for the session that claims the Task. No MCP call names its model, so this is not a gate.</summary>
    public string? SuggestedModel { get; init; }

    /// <summary>The project that this Task belongs to. A project is a Task that has child Tasks.</summary>
    public string? ParentTaskId { get; init; }

    /// <summary>The Tasks that must be completed before this one can be claimed.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>
    /// Who reviews the Task (<see cref="TaskReviewSettings"/>). With <c>human</c>, only the user approves it. With
    /// <c>agent</c>, the orchestrator of its project can. With <c>none</c>, <c>task_submit_review</c> approves it.
    /// Designs always wait for the user.
    /// </summary>
    public string ReviewSetting { get; init; } = TaskReviewSettings.Human;

    /// <summary>On a project, the role (<see cref="RequiredAgentKey"/>) of each child Task that names none.</summary>
    public string? ChildRole { get; init; }

    [JsonIgnore]
    public string? HandoffNoteText { get; init; }

    /// <summary>The current handoff note. A new note replaces it, and no change of state clears it.</summary>
    public TaskHandoffNote? HandoffNote
    {
        get
        {
            if (HandoffNoteText is null)
            {
                return null;
            }

            var written = Events.LastOrDefault(e =>
                e.Payload.ValueKind == JsonValueKind.Object
                && e.Payload.TryGetProperty("handoffNoteWritten", out var value)
                && value.ValueKind == JsonValueKind.True);
            return new TaskHandoffNote(HandoffNoteText, written?.ActorId, written?.CreatedAt);
        }
    }

    public IReadOnlyList<TaskAttachment> Attachments { get; init; } = [];
    public IReadOnlyList<TaskInputRequest> Requests { get; init; } = [];
    public bool HasActiveLease => Lease is not null && !Lease.IsExpired;
    public bool HasExpiredLease => Lease is not null && Lease.IsExpired;
    public int OpenRequestCount => Requests.Count(r => r.IsOpen);
    public bool NeedsInput => OpenRequestCount > 0;

    /// <summary>
    /// Who asked for the Task (<see cref="TaskOrigins"/>). Null on a Task from before this was recorded.
    /// Over MCP it is what the agent said, so it is a label and not proof.
    /// </summary>
    public string? Origin =>
        Events.FirstOrDefault(e => e.Action == "task_create")?.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty("origin", out var value)
            ? value.GetString()
            : null;

    /// <summary>The next submit approves the work. This is not the state <c>approved</c>, which means that the work is done.</summary>
    public bool IsPreApproved =>
        ReviewSetting == TaskReviewSettings.None && !HasDesigns;

    /// <summary>The session that holds the lease on the project can approve the work.</summary>
    public bool OrchestratorMayApprove =>
        ParentTaskId is not null && ReviewSetting != TaskReviewSettings.Human && !HasDesigns;

    [JsonIgnore]
    public bool HasDesigns => Attachments.Any(a => a.Role == TaskAttachmentRoles.Design);

    public TaskAgent? CreatedBy => TaskAgent.FromEvent(Events.FirstOrDefault(e => e.Action == "task_create"));

    /// <summary>The last agent to claim the Task. It outlives the lease, until a release makes the Task open again.</summary>
    public TaskAgent? ClaimedBy => State == TaskLeaseStates.Open
        ? null
        : TaskAgent.FromEvent(Events.LastOrDefault(e => e.Action is "task_claim" or "lease_takeover"));
}

/// <summary>Who asked for a Task.</summary>
public static class TaskOrigins
{
    /// <summary>The user asked for it, in the web UI or in a conversation with an agent.</summary>
    public const string User = "user";

    /// <summary>An agent raised it by itself.</summary>
    public const string Agent = "agent";

    public static string? Normalize(string? origin) => TaskLeaseValidation.Clean(origin)?.ToLowerInvariant() switch
    {
        null => null,
        User => User,
        Agent => Agent,
        _ => throw new ArgumentException($"Origin '{origin!.Trim()}' is invalid. Use one of: {User}, {Agent}.")
    };
}

/// <summary>Who reviews a Task, from the least strict to the strictest.</summary>
public static class TaskReviewSettings
{
    public const string None = "none";
    public const string Agent = "agent";
    public const string Human = "human";

    private static readonly string[] ByStrictness = [None, Agent, Human];

    public static string Normalize(string setting)
    {
        var cleaned = setting.Trim().ToLowerInvariant();
        return ByStrictness.Contains(cleaned)
            ? cleaned
            : throw new ArgumentException($"Review setting '{setting.Trim()}' is invalid. Use one of: {string.Join(", ", ByStrictness)}.");
    }

    public static bool IsWeaker(string setting, string than) =>
        Array.IndexOf(ByStrictness, setting) < Array.IndexOf(ByStrictness, than);
}

/// <summary>
/// One row of <c>task_list</c>: enough to pick a task, nothing that grows with its history.
/// The description, review packet, events, attachments and lease token stay on <c>task_get</c>
/// and <c>cyberdyne://tasks/{taskId}</c>.
/// </summary>
public sealed record AgentTaskSummary(
    string TaskId,
    string Title,
    string State,
    int Priority,
    string? RequiredAgentKey,
    TaskLeaseSummary? Lease,
    string? Branch,
    string? WorktreePath,
    int AttachmentCount,
    DateTimeOffset UpdatedAt,
    int OpenRequestCount = 0,
    string? CreatedBy = null,
    string? ClaimedBy = null,
    IReadOnlyList<string>? AllowedHarnesses = null,
    string? SuggestedModel = null,
    string? ParentTaskId = null,
    IReadOnlyList<string>? DependsOn = null,
    string? Origin = null,
    bool PreApproved = false,
    bool OrchestratorMayApprove = false)
{
    public string Resource => TaskLeaseValidation.TaskResourceUri(TaskId);

    public static AgentTaskSummary Create(AgentTask task) =>
        new(
            task.TaskId,
            task.Title,
            task.State,
            task.Priority,
            task.RequiredAgentKey,
            task.Lease is null
                ? null
                : new TaskLeaseSummary(task.Lease.Holder, task.Lease.AgentKey, task.Lease.ExpiresAt, task.Lease.IsExpired),
            task.Worktree?.Branch,
            task.Worktree?.Path,
            task.Attachments.Count,
            task.UpdatedAt,
            task.OpenRequestCount,
            task.CreatedBy?.Label,
            task.ClaimedBy?.Label,
            task.AllowedHarnesses,
            task.SuggestedModel,
            task.ParentTaskId,
            task.DependsOn,
            task.Origin,
            task.IsPreApproved,
            task.OrchestratorMayApprove);
}

/// <summary>A lease without its token: holders get the token from <c>task_claim</c>, never from a list.</summary>
public sealed record TaskLeaseSummary(
    string Holder,
    string? AgentKey,
    DateTimeOffset ExpiresAt,
    bool IsExpired);

/// <summary>
/// A file (screenshot, log, design, ...) attached to a task. The bytes live on disk under the
/// workspace data root; this record is the metadata row in <c>agent_task_attachments</c>.
/// </summary>
public sealed record TaskAttachment(
    string AttachmentId,
    string TaskId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    string? Description,
    string? AddedBy,
    DateTimeOffset CreatedAt,
    string Role = TaskAttachmentRoles.Evidence)
{
    public bool IsImage => TaskAttachmentContentTypes.IsInlineImage(ContentType);

    public string Resource =>
        $"cyberdyne://tasks/{Uri.EscapeDataString(TaskId)}/attachments/{Uri.EscapeDataString(AttachmentId)}";
}

/// <summary>
/// What an attachment is for. <c>evidence</c> shows what a Task did (the default), <c>design</c> is a
/// picture of a screen to sign off before it is built, <c>asset</c> is an output of the Task.
/// </summary>
public static class TaskAttachmentRoles
{
    public const string Evidence = "evidence";
    public const string Design = "design";
    public const string Asset = "asset";

    public static readonly IReadOnlyList<string> All = [Design, Evidence, Asset];

    /// <summary>Returns the role in lower case, <c>evidence</c> when none is given; throws on an unknown role.</summary>
    public static string Normalize(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return Evidence;
        }

        var cleaned = role.Trim().ToLowerInvariant();
        return All.Contains(cleaned)
            ? cleaned
            : throw new ArgumentException($"Attachment role '{role.Trim()}' is invalid. Use one of: {string.Join(", ", All)}.");
    }
}

public static class TaskAttachmentContentTypes
{
    public const string Fallback = "application/octet-stream";

    // Raster images only: SVG can carry script, so it is served as a download, never inline.
    private static readonly HashSet<string> InlineImages = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp"
    };

    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider Provider = CreateProvider();

    private static Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider CreateProvider()
    {
        // The web defaults miss the text files agents attach most.
        var provider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        provider.Mappings[".log"] = "text/plain";
        provider.Mappings[".md"] = "text/markdown";
        provider.Mappings[".diff"] = "text/x-diff";
        provider.Mappings[".patch"] = "text/x-diff";
        provider.Mappings[".jsonl"] = "application/x-ndjson";
        provider.Mappings[".ndjson"] = "application/x-ndjson";
        return provider;
    }

    public static bool IsInlineImage(string contentType) => InlineImages.Contains(contentType);

    public static bool IsText(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType is "application/json" or "application/xml" or "application/x-ndjson";

    public static string Resolve(string fileName, string? declared)
    {
        var cleaned = declared?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(cleaned) && IsValid(cleaned))
        {
            return cleaned;
        }

        return Provider.TryGetContentType(fileName, out var inferred) ? inferred : Fallback;
    }

    private static bool IsValid(string contentType)
    {
        var slash = contentType.IndexOf('/');
        return slash > 0
            && slash < contentType.Length - 1
            && contentType.IndexOf('/', slash + 1) < 0
            && contentType.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-');
    }
}

public sealed record WorktreeTaskSummary(
    string TaskId,
    string Title,
    string State,
    string? AgentKey,
    string? LeaseHolder,
    DateTimeOffset? LeaseExpiresAt,
    bool LeaseExpired,
    string? WorktreePath,
    string? Branch,
    string? BaseSha,
    string? HeadSha,
    DateTimeOffset UpdatedAt);

public sealed record ClaimTaskRequest(
    string WorkspaceKey,
    string TaskId,
    string ActorId,
    string? AgentKey = null,
    int? TtlSeconds = null,
    string? WorktreePath = null,
    string? Branch = null,
    string? BaseSha = null,
    string? Harness = null);

public sealed record SubmitReviewRequest(
    string WorkspaceKey,
    string TaskId,
    string LeaseToken,
    string Summary,
    string? HeadSha = null,
    string? DiffSummary = null,
    string? TestsRun = null,
    IReadOnlyList<string>? Artifacts = null,
    string? WorktreePath = null,
    string? Branch = null,
    string? HandoffNote = null,
    bool HoldForUser = false);

public sealed record TaskActionResult(
    string TaskId,
    string State,
    string Message,
    string? LeaseToken = null,
    DateTimeOffset? LeaseExpiresAt = null,
    string? Resource = null);

public static class TaskInputRequestStates
{
    public const string Open = "open";
    public const string Answered = "answered";
    public const string Withdrawn = "withdrawn";
}

public static class TaskInputFieldKinds
{
    public const string Choice = "choice";
    public const string Bool = "bool";
    public const string Text = "text";
    public const string Comments = "comments";

    public static readonly IReadOnlyList<string> All = [Choice, Bool, Text, Comments];

    public static string Normalize(string? kind)
    {
        var cleaned = kind?.Trim().ToLowerInvariant();
        return !string.IsNullOrEmpty(cleaned) && All.Contains(cleaned)
            ? cleaned
            : throw new ArgumentException($"Field kind '{kind?.Trim()}' is invalid. Use one of: {string.Join(", ", All)}.");
    }
}

public sealed record TaskInputField(
    string Key,
    string Label,
    string Kind,
    IReadOnlyList<string> Options,
    bool Required = true);

public sealed record TaskInputAnswer(
    IReadOnlyDictionary<string, string> Values,
    string AnsweredBy,
    DateTimeOffset AnsweredAt);

/// <summary>
/// A structured question an agent asks on a Task (wiki/specs/design-sign-off.md).
/// Open requests surface a "needs input" badge on the Task and appear in the Workspace Inbox.
/// </summary>
public sealed record TaskInputRequest(
    string RequestId,
    string TaskId,
    string Prompt,
    IReadOnlyList<TaskInputField> Fields,
    IReadOnlyList<string> AttachmentIds,
    bool HumanOnly,
    string State,
    string? AskedBy,
    string? AgentKey,
    DateTimeOffset CreatedAt,
    TaskInputAnswer? Answer = null)
{
    public bool IsOpen => State == TaskInputRequestStates.Open;
}
