using System.ComponentModel;
using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

[McpServerToolType]
public sealed class McpAppUiTools
{
    [McpServerTool(ReadOnly = true, Title = "Cyberdyne Tasks")]
    [McpAppUi(ResourceUri = McpAppAssets.TaskAppUri)]
    [McpMeta("com.google.antigravity/ui", JsonValue = """{"entrypoints":[{"type":"aux_pane","title":"Cyberdyne Tasks"},{"type":"global","title":"Cyberdyne Tasks"}]}""")]
    [Description("Opens the interactive Cyberdyne Tasks UI in the side pane or sidebar, optionally focused on a specific taskId or filtered by state.")]
    public static async Task<CallToolResult> cyberdyne_tasks_ui(
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? taskId = null,
        string? state = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var list = await tasks.ListTasksAsync(workspaceKey, state: state, take: 100, cancellationToken: cancellationToken);
        var summaries = list.Select(AgentTaskSummary.Create).ToArray();
        var selectedId = !string.IsNullOrWhiteSpace(taskId)
            ? taskId.Trim()
            : list.FirstOrDefault()?.TaskId;
        var selectedTask = selectedId is null
            ? null
            : await tasks.GetTaskAsync(workspaceKey, selectedId, cancellationToken);

        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = selectedTask is null
                        ? $"Cyberdyne Tasks ({summaries.Length} tasks in workspace '{workspaceKey}')."
                        : $"Cyberdyne Tasks: showing '{selectedTask.TaskId}' ({selectedTask.Title}, {selectedTask.State}) out of {summaries.Length} tasks."
                }
            ],
            StructuredContent = McpAppAssets.BuildTaskPayload("board", workspaceKey, selectedTask, summaries, webBaseUrl: workspaceContext.GetWebBaseUrl())
        };
    }

    [McpServerTool(ReadOnly = true, Title = "Cyberdyne Assets")]
    [McpAppUi(ResourceUri = McpAppAssets.AssetAppUri)]
    [McpMeta("com.google.antigravity/ui", JsonValue = """{"entrypoints":[{"type":"aux_pane","title":"Cyberdyne Assets"},{"type":"global","title":"Cyberdyne Assets"}]}""")]
    [Description("Opens the interactive Cyberdyne Assets gallery UI in the side pane or sidebar, optionally focused on a specific taskId and attachmentId or filtered by role.")]
    public static async Task<CallToolResult> cyberdyne_assets_ui(
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? taskId = null,
        string? attachmentId = null,
        string? role = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? null : TaskAttachmentRoles.Normalize(role);
        var allTasks = await tasks.ListTasksAsync(workspaceKey, take: 100, cancellationToken: cancellationToken);
        var groups = new List<AssetGroupPayload>();
        foreach (var task in allTasks)
        {
            var filtered = normalizedRole is null
                ? task.Attachments
                : task.Attachments.Where(a => string.Equals(a.Role, normalizedRole, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (filtered.Count == 0)
            {
                continue;
            }

            groups.Add(new AssetGroupPayload(McpAppAssets.ToTaskContext(task)!, filtered));
        }

        TaskAttachment? selectedAttachment = null;
        AgentTask? selectedTask = null;
        if (!string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(attachmentId))
        {
            selectedTask = await tasks.GetTaskAsync(workspaceKey, taskId.Trim(), cancellationToken);
            selectedAttachment = selectedTask?.Attachments.FirstOrDefault(a =>
                string.Equals(a.AttachmentId, attachmentId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (groups.Count > 0)
        {
            var first = groups[0].Attachments[0];
            selectedTask = allTasks.FirstOrDefault(t => t.TaskId == first.TaskId);
            selectedAttachment = first;
        }

        AssetDetailPayload? selectedDetail = null;
        if (selectedAttachment is not null)
        {
            selectedDetail = await LoadAssetDetailAsync(
                tasks,
                workspaceKey,
                selectedAttachment.TaskId,
                selectedAttachment.AttachmentId,
                selectedTask,
                McpAppAssets.InlinePreviewMaxBytes,
                cancellationToken);
        }

        var totalAssets = groups.Sum(g => g.Attachments.Count);
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = selectedDetail is null
                        ? $"Cyberdyne Assets ({totalAssets} attachments across {groups.Count} tasks)."
                        : $"Cyberdyne Assets: showing '{selectedDetail.Attachment.FileName}' ({selectedDetail.Attachment.Role}) from {totalAssets} attachments."
                }
            ],
            StructuredContent = McpAppAssets.BuildAssetPayload("gallery", workspaceKey, selectedDetail, groups)
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [McpAppUi(Visibility = [McpUiToolVisibility.App])]
    [Description("App-only tool invoked by the Cyberdyne Task/Asset MCP UI to approve, request changes, complete, release lease, or refresh a task. Each call is the user pressing a button: an agent must never call it.")]
    public static async Task<CallToolResult> ui_task_action(
        string taskId,
        string action,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? note = null,
        string? mergeCommit = null,
        string? actorId = null,
        McpServer? server = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var effectiveActor = string.IsNullOrWhiteSpace(actorId) ? "user" : actorId.Trim();
        if (string.Equals(action.Trim(), "approve", StringComparison.OrdinalIgnoreCase))
        {
            // The user pressed the button, so the rules see the same "ui" channel as an approval in the web UI.
            await TaskGateEvaluator.EnforceAsync(
                workspaceContext.GetService<CyberdyneRulesEngine>(),
                workspaceContext.GetService<WorkspaceStore>(),
                workspaceContext.GetService<GitRepoInspector>(),
                workspaceContext.GetService<KnowledgePathRuleService>(),
                workspaceKey,
                RulesWorkflows.TaskReviewAccept,
                new RuleCallerContext("ui", effectiveActor, workspaceContext.GetHarness(server)),
                await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken),
                cancellationToken: cancellationToken);
        }

        var message = await TaskActionDispatcher.DispatchUiActionAsync(
            tasks,
            workspaceKey,
            taskId,
            action,
            effectiveActor,
            note,
            mergeCommit,
            cancellationToken);

        var refreshed = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = string.IsNullOrEmpty(message) ? $"Refreshed task '{taskId}'." : message }],
            StructuredContent = McpAppAssets.BuildTaskPayload("task", workspaceKey, refreshed, message: string.IsNullOrEmpty(message) ? null : message,
                wakeTargets: workspaceContext.WakeTargets([refreshed]))
        };
    }

    [McpServerTool(ReadOnly = false, Destructive = false, OpenWorld = false)]
    [McpAppUi(Visibility = [McpUiToolVisibility.App])]
    [Description("App-only tool invoked by the human-driven Cyberdyne Task MCP UI to answer an open Input Request, including humanOnly requests.")]
    public static async Task<CallToolResult> ui_task_answer(
        string taskId,
        string requestId,
        Dictionary<string, string> values,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken,
        string? actorId = null)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var effectiveActor = string.IsNullOrWhiteSpace(actorId) ? "user" : actorId.Trim();
        await TaskActionDispatcher.AnswerInputRequestAsync(
            tasks,
            workspaceKey,
            taskId,
            requestId,
            values,
            effectiveActor,
            fromMcp: false,
            cancellationToken);

        var refreshed = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"Answered input request '{requestId}' on task '{taskId}'." }],
            StructuredContent = McpAppAssets.BuildTaskPayload("task", workspaceKey, refreshed, message: $"Answered input request '{requestId}'.",
                wakeTargets: workspaceContext.WakeTargets([refreshed]))
        };
    }

    [McpServerTool(ReadOnly = true)]
    [McpAppUi(Visibility = [McpUiToolVisibility.App])]
    [Description("App-only tool invoked by the Cyberdyne Asset MCP UI to load a single attachment's metadata, owning task context, and preview content.")]
    public static async Task<CallToolResult> ui_asset_get(
        string taskId,
        string attachmentId,
        TaskLeaseStore tasks,
        McpWorkspaceContext workspaceContext,
        CancellationToken cancellationToken)
    {
        var workspaceKey = workspaceContext.GetWorkspaceKey();
        var owningTask = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken);
        var detail = await LoadAssetDetailAsync(
            tasks,
            workspaceKey,
            taskId,
            attachmentId,
            owningTask,
            McpAppAssets.AppFetchPreviewMaxBytes,
            cancellationToken)
            ?? throw new InvalidOperationException($"Attachment '{attachmentId}' was not found on task '{taskId}'.");

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(detail.Attachment, CyberdyneJson.Indented) }],
            StructuredContent = McpAppAssets.BuildAssetPayload("asset", workspaceKey, detail)
        };
    }

    private static async Task<AssetDetailPayload?> LoadAssetDetailAsync(
        TaskLeaseStore tasks,
        string workspaceKey,
        string taskId,
        string attachmentId,
        AgentTask? owningTask,
        long previewMaxBytes,
        CancellationToken cancellationToken)
    {
        var opened = await tasks.OpenAttachmentAsync(workspaceKey, taskId, attachmentId, cancellationToken);
        if (opened is null)
        {
            return null;
        }

        var (attachment, stream) = opened.Value;
        await using (stream)
        {
            if ((!attachment.IsImage && !TaskAttachmentContentTypes.IsText(attachment.ContentType))
                || attachment.SizeBytes > previewMaxBytes)
            {
                return McpAppAssets.BuildAssetDetail(attachment, owningTask, bytes: null, previewMaxBytes);
            }

            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return McpAppAssets.BuildAssetDetail(attachment, owningTask, buffer.ToArray(), previewMaxBytes);
        }
    }
}
