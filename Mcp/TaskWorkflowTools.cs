using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

[McpServerToolType]
public sealed class TaskWorkflowTools
{
    /// <summary>
    /// Passes a Task tool's refusal text to the client. The SDK hides the message of any exception
    /// that is not an <see cref="McpException"/>, so a refused call said only "An error occurred".
    /// The HTTP endpoints translate the same two exception types to a 400.
    /// </summary>
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> CreateRefusalFilter() =>
        next => async (request, cancellationToken) =>
        {
            try
            {
                return await next(request, cancellationToken);
            }
            catch (Exception exception) when (
                exception is ArgumentException or InvalidOperationException
                && (request.Params?.Name?.StartsWith("task_", StringComparison.Ordinal) == true
                    || request.Params?.Name?.StartsWith("project_", StringComparison.Ordinal) == true
                    || request.Params?.Name?.StartsWith("ui_task_", StringComparison.Ordinal) == true))
            {
                throw new McpException(exception.Message, exception);
            }
        };

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Creates a durable agent task in workflow.sqlite that can be claimed with a TTL lease and bound to a git worktree/branch.")]
    public static async Task<string> task_create(
        string title,
        string? description,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        int priority = 0,
        [Description("Optional. The role that builds the Task, which is the name of a skill, such as coder or reviewer-security. Defaults to the project's childRole.")] string? requiredAgentKey = null,
        string? taskId = null,
        [Description("Optional. Who creates the Task, as <harness>:<worktree folder>, such as claude-code:init-cleanup. The server already records the harness from the MCP call.")] string? actorId = null,
        [Description("Optional. The only harnesses that may claim the Task, by the name each one sends: claude-code, claude-ai (Claude Desktop chat), codex, antigravity. task_claim refuses any other. Leave it out for any harness.")] string[]? allowedHarnesses = null,
        [Description("Optional. The model that suits the Task. Advice for the session that claims it, not checked.")] string? suggestedModel = null,
        [Description("Optional. The project that the Task belongs to. A project is a Task that has child Tasks.")] string? parentTaskId = null,
        [Description("Optional. Existing Tasks that must be completed before this one can be claimed.")] string[]? dependsOn = null,
        [Description("Optional. Who reviews the Task: none, agent or human. The default is human, or agent inside a project: the orchestrator of the project then approves the work. With none, task_submit_review approves it. Designs always wait for the user. Pass human when the user wants to see the result. Only the user can relax the default, in the web UI.")] string? reviewSetting = null,
        [Description("Optional, for a project. The role of each child Task that names none.")] string? childRole = null,
        [Description("Who asked for the Task. Pass agent when you raise it yourself, such as work that you found outside your brief. It is a label for the user. The default, user, means that the user asked for it in this conversation or project.")] string origin = TaskOrigins.User,
        McpServer? server = null)
    {
        var task = await tasks.CreateTaskAsync(
            workspaceContext.GetWorkspaceKey(),
            title,
            description ?? "",
            priority,
            requiredAgentKey,
            taskId,
            actorId,
            workspaceContext.GetHarness(server),
            allowedHarnesses,
            suggestedModel,
            parentTaskId,
            dependsOn,
            reviewSetting,
            childRole,
            requestedByUser: false,
            string.IsNullOrWhiteSpace(origin) ? TaskOrigins.User : origin,
            cancellationToken);
        return JsonSerializer.Serialize(task, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = true)]
    [McpAppUi(ResourceUri = McpAppAssets.TaskAppUri)]
    [Description("Lists workspace tasks as short summaries: state, priority, live lease status, the agent that created and claimed each one, and bound worktree/branch. Filter by state, agentKey, or expiredLeasesOnly. Use task_get for the description, review packet, attachments, and event history.")]
    public static async Task<CallToolResult> task_list(
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? state = null,
        string? agentKey = null,
        bool expiredLeasesOnly = false,
        int take = 50)
    {
        var list = await tasks.ListTasksAsync(
            workspaceContext.GetWorkspaceKey(),
            state,
            agentKey,
            expiredLeasesOnly,
            take,
            cancellationToken: cancellationToken);
        var summaries = list.Select(AgentTaskSummary.Create).ToArray();
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(summaries, CyberdyneJson.Compact) }],
            StructuredContent = McpAppAssets.BuildTaskPayload("list", workspaceContext.GetWorkspaceKey(), null, summaries,
                webBaseUrl: workspaceContext.GetWebBaseUrl(), wakeTargets: workspaceContext.WakeTargets(list))
        };
    }

    [McpServerTool(ReadOnly = true)]
    [McpAppUi(ResourceUri = McpAppAssets.TaskAppUri)]
    [Description("Returns full details for a single task including lease status, bound worktree/branch, review packet, handoff note, and event audit history. Renders interactively in MCP App hosts.")]
    public static async Task<CallToolResult> task_get(
        string taskId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var task = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(task, CyberdyneJson.Indented) }],
            StructuredContent = McpAppAssets.BuildTaskPayload("task", workspaceKey, task, webBaseUrl: workspaceContext.GetWebBaseUrl(),
                wakeTargets: workspaceContext.WakeTargets([task]))
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Atomically claims an open, changes_requested, or lease-expired task with a TTL lease and binds it to an optional git worktree/branch. Enforces exclusive worktree/branch leases, required agent keys and the Task's allowedHarnesses. Keep the leaseToken it returns: task_get does not show it.")]
    public static async Task<string> task_claim(
        string taskId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        [Description("Optional. Who claims the Task. Defaults to <harness>:<worktree folder>, with the harness taken from the MCP call.")] string? actorId = null,
        int? ttlSeconds = null,
        string? worktreePath = null,
        string? branch = null,
        string? baseSha = null,
        [Description("The role that the Task requires, when it has a requiredAgentKey. Not your identity.")] string? agentKey = null,
        McpServer? server = null)
    {
        var harness = workspaceContext.GetHarness(server);
        var result = await tasks.ClaimTaskAsync(
            new ClaimTaskRequest(
                workspaceContext.GetWorkspaceKey(),
                taskId,
                string.IsNullOrWhiteSpace(actorId) ? HarnessIdentity.DefaultActorId(harness, worktreePath) ?? "" : actorId,
                agentKey,
                ttlSeconds,
                worktreePath,
                branch,
                baseSha,
                harness),
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Renews an active task lease and optionally updates its bound worktree path, branch, HEAD SHA, or handoff note.")]
    public static async Task<string> task_lease_renew(
        string taskId,
        string leaseToken,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        int? ttlSeconds = null,
        string? worktreePath = null,
        string? branch = null,
        string? headSha = null,
        [Description("Optional. A Markdown note for the next session: what is done, decisions, approaches you dropped and why, and the next step. It replaces the whole current note, so include what still holds. Leave it out to keep the current note. At most 8000 characters.")] string? handoffNote = null)
    {
        var result = await tasks.RenewLeaseAsync(
            workspaceContext.GetWorkspaceKey(),
            taskId,
            leaseToken,
            ttlSeconds,
            worktreePath,
            branch,
            headSha,
            handoffNote,
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Releases your active task lease, by its leaseToken, while preserving its bound worktree/branch so another session can resume it. Only a human can force-release another session's lease, from the workspace UI.")]
    public static async Task<string> task_lease_release(
        string taskId,
        string leaseToken,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? reason = null,
        string? actorId = null,
        [Description("Optional. A Markdown note for the next session: what is done, decisions, approaches you dropped and why, and the next step. It replaces the whole current note, so include what still holds. Leave it out to keep the current note. At most 8000 characters.")] string? handoffNote = null)
    {
        var result = await TaskActionDispatcher.ReleaseLeaseAsync(
            tasks,
            workspaceContext.GetWorkspaceKey(),
            taskId,
            leaseToken,
            reason,
            force: false,
            actorId,
            handoffNote,
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Submits an in-progress task for cross-session review with a summary, HEAD SHA, diff summary, test evidence, and artifact references; releases the active write lease while keeping the worktree bound. A Task whose reviewSetting is none is approved at once, unless it has Designs or a rule holds it for the user: read the state in the answer.")]
    public static async Task<string> task_submit_review(
        string taskId,
        string leaseToken,
        string summary,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? headSha = null,
        string? diffSummary = null,
        string? testsRun = null,
        string[]? artifacts = null,
        string? worktreePath = null,
        string? branch = null,
        [Description("Optional. A Markdown note for the next session: what is done, decisions, approaches you dropped and why, and the next step. It replaces the whole current note, so include what still holds. Leave it out to keep the current note. At most 8000 characters.")] string? handoffNote = null,
        McpServer? server = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var existingTask = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken);
        var holdForUser = false;
        if (existingTask is not null)
        {
            var baseCtx = RuleTaskContext.FromTask(existingTask);
            var overrideCtx = baseCtx with
            {
                WorktreePath = worktreePath ?? baseCtx.WorktreePath,
                Branch = branch ?? baseCtx.Branch,
                ReviewSummary = summary,
                DiffSummary = diffSummary ?? baseCtx.DiffSummary,
                TestsRun = testsRun ?? baseCtx.TestsRun,
                Artifacts = artifacts?.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!).ToArray() ?? baseCtx.Artifacts
            };
            await TaskGateEvaluator.EnforceAsync(
                workspaceContext.GetService<CyberdyneRulesEngine>(),
                workspaceContext.GetService<WorkspaceStore>(),
                workspaceContext.GetService<GitRepoInspector>(),
                workspaceContext.GetService<KnowledgePathRuleService>(),
                workspaceKey,
                RulesWorkflows.TaskSubmitReview,
                new RuleCallerContext("mcp", existingTask.Lease?.Holder, workspaceContext.GetHarness(server)),
                existingTask,
                overrideCtx,
                cancellationToken);

            if (existingTask.IsPreApproved)
            {
                // The approval rules still apply. A rule that refuses leaves the decision to the user.
                try
                {
                    await TaskGateEvaluator.EnforceAsync(
                        workspaceContext.GetService<CyberdyneRulesEngine>(),
                        workspaceContext.GetService<WorkspaceStore>(),
                        workspaceContext.GetService<GitRepoInspector>(),
                        workspaceContext.GetService<KnowledgePathRuleService>(),
                        workspaceKey,
                        RulesWorkflows.TaskReviewAccept,
                        new RuleCallerContext("mcp", existingTask.Lease?.Holder, workspaceContext.GetHarness(server)),
                        existingTask,
                        overrideCtx with { State = TaskLeaseStates.AwaitingReview },
                        cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    holdForUser = true;
                }
            }
        }

        var result = await tasks.SubmitForReviewAsync(
            workspaceKey,
            taskId,
            leaseToken,
            summary,
            headSha,
            diffSummary,
            testsRun,
            artifacts,
            worktreePath,
            branch,
            handoffNote,
            holdForUser,
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Reviewer action on a task awaiting review. 'reject' with a note asks for changes: the task moves to 'changes_requested' and keeps its bound worktree/branch. 'accept' is only for the orchestrator of the task's project, which proves itself with projectLeaseToken. The user approves all else: a task outside a project, the project itself, Designs, a task whose reviewSetting is human, and work that the orchestrator built itself. For those, tell the user that it is ready to approve.")]
    public static async Task<string> task_review(
        string taskId,
        string reviewerId,
        string decision,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? note = null,
        [Description("The leaseToken of your live lease on the project that the task belongs to. Needed for 'accept'.")] string? projectLeaseToken = null,
        McpServer? server = null)
    {
        var accept = (decision ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "reject" or "changes_requested" => false,
            "accept" or "approve" => true,
            _ => throw new ArgumentException("Review decision must be 'reject' or 'accept'.")
        };

        var workspaceKey = workspaceContext.GetWorkspaceKey();
        if (accept)
        {
            if (string.IsNullOrWhiteSpace(projectLeaseToken))
            {
                throw new InvalidOperationException(
                    $"Only the user can approve task '{taskId}', or the orchestrator of its project with projectLeaseToken. Tell the user it is ready to approve, or reject it with a note.");
            }

            await TaskGateEvaluator.EnforceAsync(
                workspaceContext.GetService<CyberdyneRulesEngine>(),
                workspaceContext.GetService<WorkspaceStore>(),
                workspaceContext.GetService<GitRepoInspector>(),
                workspaceContext.GetService<KnowledgePathRuleService>(),
                workspaceKey,
                RulesWorkflows.TaskReviewAccept,
                new RuleCallerContext("mcp", reviewerId, workspaceContext.GetHarness(server)),
                await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken),
                cancellationToken: cancellationToken);
        }

        var result = await TaskActionDispatcher.ReviewAsync(
            tasks,
            workspaceKey,
            taskId,
            reviewerId,
            accept,
            note,
            cancellationToken,
            accept ? projectLeaseToken!.Trim() : null);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Marks an approved task as completed (for example after merging its worktree branch).")]
    public static async Task<string> task_complete(
        string taskId,
        string actorId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? mergeCommit = null,
        string? note = null)
    {
        var result = await TaskActionDispatcher.CompleteAsync(
            tasks,
            workspaceContext.GetWorkspaceKey(),
            taskId,
            actorId,
            mergeCommit,
            note,
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Deletes a task for good: its events, attachments (with their files), and input requests go with it, so no audit trail remains. Works in any state. A task that holds a live lease is refused unless you pass its leaseToken; an expired lease does not block.")]
    public static async Task<string> task_delete(
        string taskId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? leaseToken = null)
    {
        var result = await tasks.DeleteTaskAsync(
            workspaceContext.GetWorkspaceKey(),
            taskId,
            leaseToken,
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Attaches a file (a screenshot, log, design, or other evidence) to a task. Give exactly one source: sourcePath (an absolute path inside the workspace or one of its linked git worktrees, preferred for screenshots on disk) or contentBase64. Max 20 MB. Works in any task state and needs no lease. role: evidence (default; what the task did), design (a mockup for the user to sign off before the UI is built), or asset (an output of the task). Put what to judge in description.")]
    public static Task<string> task_attachment_add(
        string taskId,
        TaskLeaseStore tasks,
        WorkspaceStore workspaces,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? sourcePath = null,
        string? contentBase64 = null,
        string? fileName = null,
        string? contentType = null,
        string? description = null,
        string? actorId = null,
        string? role = null) =>
        AddAttachmentCoreAsync(
            taskId,
            tasks,
            workspaces,
            workspaceContext,
            cancellationToken,
            sourcePath,
            contentBase64,
            fileName,
            contentType,
            description,
            actorId,
            role);

    internal static async Task<string> AddAttachmentCoreAsync(
        string taskId,
        TaskLeaseStore tasks,
        WorkspaceStore? workspaces,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? sourcePath = null,
        string? contentBase64 = null,
        string? fileName = null,
        string? contentType = null,
        string? description = null,
        string? actorId = null,
        string? role = null)
    {
        var hasPath = !string.IsNullOrWhiteSpace(sourcePath);
        var hasContent = !string.IsNullOrWhiteSpace(contentBase64);
        if (hasPath == hasContent)
        {
            throw new ArgumentException("Give exactly one of sourcePath or contentBase64.");
        }

        var workspaceKey = workspaceContext.GetWorkspaceKey();
        Stream content;
        if (hasPath)
        {
            var path = sourcePath!.Trim();
            if (!Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("sourcePath must be an absolute path.");
            }

            // Open the path that was checked, not the link that named it, so a swapped link cannot redirect the read.
            var readPath = workspaces is not null
                ? await ValidateAttachmentSourcePathAsync(workspaces, workspaceKey, path, cancellationToken)
                : path;

            if (!File.Exists(readPath))
            {
                throw new FileNotFoundException($"File '{path}' was not found.");
            }

            content = new FileStream(readPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
            fileName ??= Path.GetFileName(path);
        }
        else
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(StripDataUrlPrefix(contentBase64!));
            }
            catch (FormatException)
            {
                throw new ArgumentException("contentBase64 is not valid base64.");
            }

            content = new MemoryStream(bytes, writable: false);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentException("fileName is required with contentBase64.");
            }
        }

        await using (content)
        {
            var attachment = await tasks.AddAttachmentAsync(
                workspaceKey,
                taskId,
                fileName!,
                content,
                contentType,
                description,
                actorId,
                role,
                cancellationToken);
            return JsonSerializer.Serialize(attachment, CyberdyneJson.Indented);
        }
    }

    [McpServerTool(ReadOnly = true)]
    [McpAppUi(ResourceUri = McpAppAssets.AssetAppUri)]
    [Description("Returns a task attachment. Images (PNG, JPEG, GIF, WebP) come back as image content you can see; text files come back as text; other files return their metadata. Renders interactively in MCP App hosts. List a task's attachments with task_get.")]
    public static async Task<CallToolResult> task_attachment_get(
        string taskId,
        string attachmentId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var opened = await tasks.OpenAttachmentAsync(workspaceKey, taskId, attachmentId, cancellationToken)
            ?? throw new InvalidOperationException($"Attachment '{attachmentId}' was not found on task '{taskId}'.");
        var owningTask = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken);
        var (attachment, stream) = opened;
        await using (stream)
        {
            var metadata = new TextContentBlock { Text = JsonSerializer.Serialize(attachment, CyberdyneJson.Indented) };
            if ((!attachment.IsImage && !TaskAttachmentContentTypes.IsText(attachment.ContentType))
                || attachment.SizeBytes > McpAppAssets.InlinePreviewMaxBytes)
            {
                var detail = McpAppAssets.BuildAssetDetail(attachment, owningTask, bytes: null, McpAppAssets.InlinePreviewMaxBytes);
                return new CallToolResult
                {
                    Content = [metadata],
                    StructuredContent = McpAppAssets.BuildAssetPayload("asset", workspaceKey, detail)
                };
            }

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();
            ContentBlock body = attachment.IsImage
                ? ImageContentBlock.FromBytes(bytes, attachment.ContentType)
                : new TextContentBlock { Text = Encoding.UTF8.GetString(bytes) };
            var assetDetail = McpAppAssets.BuildAssetDetail(attachment, owningTask, bytes, McpAppAssets.InlinePreviewMaxBytes);
            return new CallToolResult
            {
                Content = [metadata, body],
                StructuredContent = McpAppAssets.BuildAssetPayload("asset", workspaceKey, assetDetail)
            };
        }
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Asks a structured Input Request on a leased Task without changing its state. Fields support kind: choice, bool, text, or comments. Surfaces a 'needs input' badge on the Task and appears in the Workspace Inbox. When the client supports MRTR form elicitation, the user answers in the harness during this call (delivery 'answered'); otherwise, or when the user declines, the request stays open in the Inbox (delivery 'inbox').")]
    public static async Task<string> task_ask(
        string taskId,
        string leaseToken,
        string prompt,
        TaskInputField[] fields,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string[]? attachmentIds = null,
        bool humanOnly = false,
        McpServer? server = null,
        RequestContext<CallToolRequestParams>? context = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();

        // Round 2 of MRTR: the client retries this call with the form answer and our requestState.
        if (TaskAskElicitation.TryDecodeState(context?.Params?.RequestState, out var stateTaskId, out var requestId))
        {
            if (!string.Equals(stateTaskId, taskId?.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"requestState names task '{stateTaskId}', but the call names task '{taskId}'.");
            }

            return await CompleteAskAsync(tasks, workspaceKey, stateTaskId, requestId, context!.Params!.InputResponses, cancellationToken);
        }

        // Round 1: store the request first, so the Inbox has it whatever the client does next.
        var created = await tasks.CreateInputRequestAsync(
            workspaceKey,
            taskId,
            leaseToken,
            prompt,
            fields,
            attachmentIds,
            humanOnly,
            cancellationToken);

        if (server is not null && TaskAskElicitation.CanAsk(server.IsMrtrSupported, server.ClientCapabilities))
        {
            throw TaskAskElicitation.Ask(created);
        }

        return SerializeAsk(created, "inbox", note: null);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Submits the final answer for an open Input Request on a Task. Refuses humanOnly requests from MCP so human decisions stay in the UI.")]
    public static async Task<string> task_answer(
        string taskId,
        string requestId,
        Dictionary<string, string> values,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? actorId = null)
    {
        var effectiveActor = string.IsNullOrWhiteSpace(actorId)
            ? "mcp"
            : actorId;
        var answered = await TaskActionDispatcher.AnswerInputRequestAsync(
            tasks,
            workspaceContext.GetWorkspaceKey(),
            taskId,
            requestId,
            values,
            effectiveActor,
            fromMcp: true,
            cancellationToken);
        return JsonSerializer.Serialize(answered, CyberdyneJson.Indented);
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Waits until no human gate holds a Task: its review is decided (approved or changes_requested, with the reviewer's note in feedback) and every open Input Request is answered (answers in answers). Returns at once when nothing waits. Call it after task_submit_review or an Inbox task_ask. A client with the MCP Tasks extension runs it in the background and waits up to 24 h. Other clients get a long poll: settled=false after timeoutSeconds (default 50), so call it again. The CLI equivalent is `cyberdyne task wait <taskId>`.")]
    public static async Task<string> task_wait(
        string taskId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        int? timeoutSeconds = null,
        McpServer? server = null)
    {
        var defaultSeconds = TaskWaitExecution.RunsAsTask(server?.ClientCapabilities)
            ? TaskLeaseStore.MaxWaitSeconds
            : TaskLeaseStore.DefaultWaitSeconds;
        var result = await tasks.WaitForHumanAsync(
            workspaceContext.GetWorkspaceKey(),
            taskId,
            TimeSpan.FromSeconds(timeoutSeconds ?? defaultSeconds),
            cancellationToken);
        return JsonSerializer.Serialize(result, CyberdyneJson.Indented);
    }

    /// <summary>Checks that <paramref name="path"/> really lies in the workspace or a registered worktree, and returns its resolved path.</summary>
    private static async Task<string> ValidateAttachmentSourcePathAsync(
        WorkspaceStore workspaces,
        string workspaceKey,
        string path,
        CancellationToken cancellationToken)
    {
        var workspace = await workspaces.GetWorkspaceAsync(workspaceKey, cancellationToken)
            ?? throw new InvalidOperationException($"Workspace '{workspaceKey}' was not found.");

        if (string.IsNullOrWhiteSpace(workspace.RootPath))
        {
            throw new ArgumentException("sourcePath cannot be used because the workspace has no configured root path.");
        }

        // Compare real paths: a symlink or junction inside the workspace must not reach a file outside it.
        var realPath = FinalPath.Resolve(path);
        var realRoot = FinalPath.Resolve(workspace.RootPath);
        if (WorkspaceKnowledgeRoots.IsWithinRoot(realRoot, realPath))
        {
            return realPath;
        }

        var worktree = GitWorktreeResolver.Resolve(realPath);
        if (worktree is not null)
        {
            var normalizedRoot = realRoot
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedMain = Path.GetFullPath(worktree.MainRepoRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // A `.git` file is only a claim: anyone can write one that points into this repo. Trust it
            // only when the main repo registered that worktree too (git's `worktrees/<name>/gitdir`).
            if (string.Equals(normalizedRoot, normalizedMain, StringComparison.OrdinalIgnoreCase)
                && GitWorktreeResolver.IsRegisteredWorktree(worktree.WorktreePath, normalizedMain)
                && WorkspaceKnowledgeRoots.IsWithinRoot(worktree.WorktreePath, realPath))
            {
                return realPath;
            }
        }

        throw new ArgumentException($"sourcePath '{path}' must be inside workspace '{workspaceKey}' or one of its linked git worktrees.");
    }

    private static async Task<string> CompleteAskAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string requestId,
        IDictionary<string, InputResponse>? inputResponses,
        CancellationToken cancellationToken)
    {
        var values = TaskAskElicitation.ReadAcceptedValues(inputResponses);
        string note;
        if (values is null)
        {
            note = "The form was declined or closed, or nobody was there to answer. The request stays open in the Inbox.";
        }
        else
        {
            try
            {
                var answered = await TaskActionDispatcher.AnswerInputRequestAsync(
                    tasks,
                    workspaceKey,
                    taskId,
                    requestId,
                    values,
                    TaskAskElicitation.AnsweredBy,
                    fromMcp: false,
                    cancellationToken);
                return SerializeAsk(answered, "answered", note: null);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                note = $"The form answer was not recorded: {ex.Message}";
            }
        }

        var task = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        var request = task.Requests.FirstOrDefault(r => string.Equals(r.RequestId, requestId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Input request '{requestId}' was not found on task '{taskId}'.");
        return SerializeAsk(request, request.IsOpen ? "inbox" : request.State, note);
    }

    private static string SerializeAsk(TaskInputRequest request, string delivery, string? note) =>
        JsonSerializer.Serialize(
            new { requestId = request.RequestId, delivery, note, request },
            CyberdyneJson.Indented);

    private static string StripDataUrlPrefix(string value)
    {
        var trimmed = value.Trim();
        var comma = trimmed.IndexOf(',');
        return trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0
            ? trimmed[(comma + 1)..]
            : trimmed;
    }
}
