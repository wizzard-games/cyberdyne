using System.Text;
using System.Text.Json;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;

namespace Cyberdyne.Mcp;

/// <summary>
/// Constructs structured payloads for the Task and Asset MCP UI views and exposes
/// MCP App URI and preview size constants. HTML bundle loading lives in <see cref="McpAppAssetLoader"/>.
/// </summary>
public static class McpAppAssets
{
    public const string TaskAppUri = "ui://cyberdyne/task.html";
    public const string AssetAppUri = "ui://cyberdyne/asset.html";
    public const string MimeType = "text/html;profile=mcp-app";

    /// <summary>
    /// Keep inline <c>CallToolResult.StructuredContent</c> comfortably below Antigravity's 1 MiB
    /// trajectory step cap. Larger attachments set <c>needsFetch: true</c> and load via <c>ui_asset_get</c>.
    /// </summary>
    public const long InlinePreviewMaxBytes = 512 * 1024;
    public const long AppFetchPreviewMaxBytes = 8 * 1024 * 1024;
    public const int TextPreviewMaxChars = 200_000;

    public static string LoadTaskHtml() => McpAppAssetLoader.LoadTaskHtml();

    public static string LoadAssetHtml() => McpAppAssetLoader.LoadAssetHtml();

    public static JsonElement BuildTaskPayload(
        string mode,
        string workspaceKey,
        AgentTask? task,
        IReadOnlyList<AgentTaskSummary>? tasks = null,
        string? message = null,
        string? webBaseUrl = null,
        IEnumerable<object>? wakeTargets = null)
    {
        var payload = new
        {
            mode,
            workspaceKey,
            task,
            tasks,
            message,
            webBaseUrl,
            wakeTargets
        };
        return JsonSerializer.SerializeToElement(payload, CyberdyneJson.Compact);
    }

    public static JsonElement BuildAssetPayload(
        string mode,
        string workspaceKey,
        AssetDetailPayload? asset,
        IReadOnlyList<AssetGroupPayload>? groups = null,
        string? message = null)
    {
        var payload = new
        {
            mode,
            workspaceKey,
            asset,
            groups,
            message
        };
        return JsonSerializer.SerializeToElement(payload, CyberdyneJson.Compact);
    }

    public static AssetTaskContextPayload? ToTaskContext(AgentTask? task) =>
        task is null
            ? null
            : new AssetTaskContextPayload(
                task.TaskId,
                task.Title,
                task.State,
                task.Priority,
                task.Review?.Summary,
                task.Review?.Feedback,
                task.Review?.ReviewedBy);

    public static AssetDetailPayload BuildAssetDetail(
        TaskAttachment attachment,
        AgentTask? owningTask,
        byte[]? bytes,
        long inlineMaxBytes)
    {
        var taskContext = ToTaskContext(owningTask);
        if (bytes is null)
        {
            var canPreview = attachment.IsImage || TaskAttachmentContentTypes.IsText(attachment.ContentType);
            return new AssetDetailPayload(
                attachment,
                taskContext,
                PreviewText: null,
                PreviewDataUrl: null,
                ContentTruncated: false,
                NeedsFetch: canPreview && attachment.SizeBytes > inlineMaxBytes);
        }

        if (attachment.IsImage)
        {
            if (bytes.LongLength > inlineMaxBytes)
            {
                return new AssetDetailPayload(
                    attachment,
                    taskContext,
                    PreviewText: null,
                    PreviewDataUrl: null,
                    ContentTruncated: false,
                    NeedsFetch: true);
            }

            var dataUrl = $"data:{attachment.ContentType};base64,{Convert.ToBase64String(bytes)}";
            return new AssetDetailPayload(
                attachment,
                taskContext,
                PreviewText: null,
                PreviewDataUrl: dataUrl,
                ContentTruncated: false,
                NeedsFetch: false);
        }

        if (TaskAttachmentContentTypes.IsText(attachment.ContentType))
        {
            if (bytes.LongLength > inlineMaxBytes)
            {
                return new AssetDetailPayload(
                    attachment,
                    taskContext,
                    PreviewText: null,
                    PreviewDataUrl: null,
                    ContentTruncated: false,
                    NeedsFetch: true);
            }

            var text = Encoding.UTF8.GetString(bytes);
            var truncated = text.Length > TextPreviewMaxChars;
            if (truncated)
            {
                text = text[..TextPreviewMaxChars];
            }

            return new AssetDetailPayload(
                attachment,
                taskContext,
                PreviewText: text,
                PreviewDataUrl: null,
                ContentTruncated: truncated,
                NeedsFetch: false);
        }

        return new AssetDetailPayload(
            attachment,
            taskContext,
            PreviewText: null,
            PreviewDataUrl: null,
            ContentTruncated: false,
            NeedsFetch: false);
    }
}

public sealed record AssetTaskContextPayload(
    string TaskId,
    string Title,
    string State,
    int Priority,
    string? ReviewSummary,
    string? ReviewFeedback,
    string? ReviewedBy);

public sealed record AssetGroupPayload(
    AssetTaskContextPayload Task,
    IReadOnlyList<TaskAttachment> Attachments);

public sealed record AssetDetailPayload(
    TaskAttachment Attachment,
    AssetTaskContextPayload? Task,
    string? PreviewText,
    string? PreviewDataUrl,
    bool ContentTruncated,
    bool NeedsFetch);
