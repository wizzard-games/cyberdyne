using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Logging;
using Cyberdyne.Rules;
using Cyberdyne.Storage;
using Cyberdyne.Workflows;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Cyberdyne.Hosting;

/// <summary>
/// Maps Cyberdyne's HTTP form, attachment, and diagnostics endpoints.
/// </summary>
public static class WorkspaceHttpEndpoints
{
    private const string WorkspaceItemKey = "Cyberdyne.Workspace";

    public static WebApplication MapCyberdyneEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/workspaces/create", CreateWorkspaceAsync)
            .AddEndpointFilter(TranslateDomainExceptionsFilterAsync)
            .WithMetadata(RequireAntiforgeryMetadata.Instance);

        var workspacePostGroup = app.MapGroup("/workspaces/{workspaceKey}")
            .AddEndpointFilter(RequireWorkspaceFilterAsync)
            .AddEndpointFilter(TranslateDomainExceptionsFilterAsync)
            .WithMetadata(RequireAntiforgeryMetadata.Instance);

        workspacePostGroup.MapPost("/sidecars/codex/enabled", (string workspaceKey, bool enabled, CodexSidecar sidecar) =>
        {
            sidecar.SetEnabled(workspaceKey, enabled);
            return TypedResults.Redirect($"/workspaces/{workspaceKey}?tab=sidecars");
        });
        workspacePostGroup.MapPost("/sidecars/codex/{taskId}/{action}", async (string workspaceKey, string taskId,
            string action, Guid thread, long created, long? pending, CodexSidecar sidecar, CancellationToken ct) =>
        {
            await sidecar.ChangeAsync(workspaceKey, taskId, action, thread, created, pending, ct);
            return TypedResults.Redirect($"/workspaces/{workspaceKey}?tab=sidecars");
        });
        workspacePostGroup.MapPost("/tasks/create", CreateTaskAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/review", ReviewTaskAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/complete", CompleteTaskAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/release", ForceReleaseTaskLeaseAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/delete", DeleteTaskAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/attachments", UploadTaskAttachmentsAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/attachments/{attachmentId}/delete", DeleteTaskAttachmentAsync);
        workspacePostGroup.MapPost("/tasks/{taskId}/requests/{requestId}/answer", AnswerTaskInputRequestAsync);
        workspacePostGroup.MapPost("/knowledge/suggestions/{suggestionId}/accept", AcceptKnowledgeSuggestionAsync);
        workspacePostGroup.MapPost("/knowledge/suggestions/{suggestionId}/reject", RejectKnowledgeSuggestionAsync);
        workspacePostGroup.MapPost("/knowledge/strict", SetStrictValidationAsync);

        app.MapGet("/workspaces/{workspaceKey}/tasks/{taskId}/attachments/{attachmentId}", GetTaskAttachmentAsync);
        app.MapGet("/workspaces/{workspaceKey}/pages/{**path}", WorkspacePages.GetAsync);
        app.MapGet(TaskWaitPath, WaitForTaskAsync);
        app.MapGet(WorkspaceEventsWaitPath, WaitForWorkspaceEventsAsync);
        app.MapGet(WorkspaceEventsStreamPath, StreamWorkspaceEventsAsync);
        app.MapGet("/diagnostics/mcp", GetMcpDiagnostics);
        app.MapGet("/diagnostics/logs", GetDiagnosticsLogs);

        return app;
    }

    /// <summary>The long poll behind <c>cyberdyne task wait</c>; the same wait as the <c>task_wait</c> MCP tool.</summary>
    public const string TaskWaitPath = "/workspaces/{workspaceKey}/tasks/{taskId}/wait";

    /// <summary>The long poll behind <c>cyberdyne wait</c> for extensible workspace events.</summary>
    public const string WorkspaceEventsWaitPath = "/workspaces/{workspaceKey}/events/wait";

    /// <summary>The Server-Sent Events stream behind <c>cyberdyne watch</c> and Antigravity sidecars.</summary>
    public const string WorkspaceEventsStreamPath = "/workspaces/{workspaceKey}/events";

    public static string TasksTabUrl(string workspaceKey, string taskId) =>
        $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=tasks&taskId={Uri.EscapeDataString(taskId)}";

    private static async ValueTask<object?> RequireWorkspaceFilterAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var workspaceKey = context.HttpContext.Request.RouteValues["workspaceKey"]?.ToString();
        if (string.IsNullOrWhiteSpace(workspaceKey))
        {
            return TypedResults.NotFound();
        }

        var store = context.HttpContext.RequestServices.GetRequiredService<WorkspaceStore>();
        var workspace = await store.GetWorkspaceAsync(workspaceKey, context.HttpContext.RequestAborted);
        if (workspace is null)
        {
            return TypedResults.NotFound();
        }

        context.HttpContext.Items[WorkspaceItemKey] = workspace;
        return await next(context);
    }

    private static async ValueTask<object?> TranslateDomainExceptionsFilterAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return TypedResults.BadRequest(exception.Message);
        }
    }

    private static async Task<RedirectHttpResult> CreateWorkspaceAsync(
        HttpRequest request,
        WorkspaceStore store,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var name = form["name"].ToString();
        var key = form["key"].ToString();
        var rootPath = form["rootPath"].ToString();

        var workspace = await store.CreateWorkspaceAsync(name, key, rootPath, cancellationToken);
        return TypedResults.Redirect($"/workspaces/{workspace.Key}");
    }

    private static async Task<RedirectHttpResult> SetStrictValidationAsync(
        string workspaceKey,
        HttpRequest request,
        WorkspaceStore store,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var raw = form["strict"].ToString().Trim();
        var strict = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "1", StringComparison.Ordinal)
            || string.Equals(raw, "on", StringComparison.OrdinalIgnoreCase);

        await store.SetStrictValidationAsync(workspaceKey, strict, cancellationToken);
        return TypedResults.Redirect($"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=overview&refresh=1");
    }

    private static async Task<RedirectHttpResult> CreateTaskAsync(
        string workspaceKey,
        HttpRequest request,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var title = form["title"].ToString();
        var description = form["description"].ToString();
        var requiredAgentKey = form["requiredAgentKey"].ToString();
        var requestedTaskId = form["taskId"].ToString();
        var priority = int.TryParse(form["priority"].ToString(), out var parsedPriority) ? parsedPriority : 0;

        var created = await tasks.CreateTaskAsync(
            workspaceKey,
            title,
            description,
            priority,
            string.IsNullOrWhiteSpace(requiredAgentKey) ? null : requiredAgentKey,
            string.IsNullOrWhiteSpace(requestedTaskId) ? null : requestedTaskId,
            actorId: "ui",
            reviewSetting: form["reviewSetting"].ToString(),
            requestedByUser: true,
            origin: TaskOrigins.User,
            cancellationToken: cancellationToken);
        return TypedResults.Redirect(TasksTabUrl(workspaceKey, created.TaskId));
    }

    private static async Task<Results<RedirectHttpResult, BadRequest<string>>> ReviewTaskAsync(
        string workspaceKey,
        string taskId,
        HttpRequest request,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var decision = form["decision"].ToString().Trim();
        var accept = string.Equals(decision, "accept", StringComparison.OrdinalIgnoreCase);
        if (!accept && !string.Equals(decision, "reject", StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.BadRequest("Review decision must be 'accept' or 'reject'.");
        }

        var feedback = form["feedback"].ToString();
        var reviewerId = form["reviewerId"].ToString();
        if (string.IsNullOrWhiteSpace(reviewerId))
        {
            reviewerId = "ui-reviewer";
        }

        if (accept)
        {
            var services = request.HttpContext.RequestServices;
            var existingTask = await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken);
            try
            {
                await TaskGateEvaluator.EnforceAsync(
                    services.GetService<CyberdyneRulesEngine>(),
                    services.GetService<WorkspaceStore>(),
                    services.GetService<GitRepoInspector>(),
                    services.GetService<KnowledgePathRuleService>(),
                    workspaceKey,
                    RulesWorkflows.TaskReviewAccept,
                    new RuleCallerContext("ui", reviewerId, null),
                    existingTask,
                    cancellationToken: cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                return TypedResults.BadRequest(ex.Message);
            }
        }

        await tasks.ReviewTaskAsync(
            workspaceKey,
            taskId,
            reviewerId,
            accept,
            string.IsNullOrWhiteSpace(feedback) ? null : feedback,
            cancellationToken: cancellationToken);

        var returnTab = form["returnTab"].ToString();
        var redirectUrl = returnTab == "global-inbox" ? "/" : string.Equals(returnTab, "inbox", StringComparison.OrdinalIgnoreCase)
            ? $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=inbox"
            : TasksTabUrl(workspaceKey, taskId);
        return TypedResults.Redirect(redirectUrl);
    }

    private static async Task<RedirectHttpResult> CompleteTaskAsync(
        string workspaceKey,
        string taskId,
        HttpRequest request,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var mergeCommit = form["mergeCommit"].ToString();
        var note = form["note"].ToString();
        var actorId = form["actorId"].ToString();
        if (string.IsNullOrWhiteSpace(actorId))
        {
            actorId = "ui";
        }

        await tasks.CompleteTaskAsync(
            workspaceKey,
            taskId,
            actorId,
            string.IsNullOrWhiteSpace(mergeCommit) ? null : mergeCommit,
            string.IsNullOrWhiteSpace(note) ? null : note,
            cancellationToken: cancellationToken);
        return TypedResults.Redirect(TasksTabUrl(workspaceKey, taskId));
    }

    private static async Task<RedirectHttpResult> ForceReleaseTaskLeaseAsync(
        string workspaceKey,
        string taskId,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        await tasks.ReleaseLeaseAsync(
            workspaceKey,
            taskId,
            leaseToken: null,
            reason: "Force-released from workspace UI.",
            force: true,
            actorId: "ui",
            cancellationToken: cancellationToken);
        return TypedResults.Redirect(TasksTabUrl(workspaceKey, taskId));
    }

    private static async Task<RedirectHttpResult> DeleteTaskAsync(
        string workspaceKey,
        string taskId,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        // No lease token from the UI: a task with a live lease is refused (400) until its lease is released.
        await tasks.DeleteTaskAsync(workspaceKey, taskId, leaseToken: null, cancellationToken);
        return TypedResults.Redirect($"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=tasks");
    }

    private static async Task<IResult> GetTaskAttachmentAsync(
        string workspaceKey,
        string taskId,
        string attachmentId,
        HttpResponse response,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            return TypedResults.NotFound();
        }

        var opened = await tasks.OpenAttachmentAsync(workspaceKey, taskId, attachmentId, cancellationToken);
        if (opened is null)
        {
            return TypedResults.NotFound();
        }

        var (attachment, stream) = opened.Value;
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";

        // Raster images render inline (thumbnails, previews); every other type downloads so a
        // stored HTML or SVG file can never run script in the app's origin.
        return attachment.IsImage
            ? TypedResults.Stream(stream, attachment.ContentType)
            : TypedResults.Stream(stream, attachment.ContentType, attachment.FileName);
    }

    private static async Task<Results<JsonHttpResult<TaskWaitResult>, NotFound>> WaitForTaskAsync(
        string workspaceKey,
        string taskId,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken,
        int? timeoutSeconds = null)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey)
            || await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        var result = await tasks.WaitForHumanAsync(
            workspaceKey,
            taskId,
            TimeSpan.FromSeconds(timeoutSeconds ?? TaskLeaseStore.DefaultWaitSeconds),
            cancellationToken);
        return TypedResults.Json(result, CyberdyneJson.Indented);
    }

    private static async Task<Results<JsonHttpResult<WorkspaceEventBatch>, NotFound>> WaitForWorkspaceEventsAsync(
        string workspaceKey,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken,
        long? after = null,
        string? events = null,
        string? taskId = null,
        string? state = null,
        string? agentKey = null,
        string? excludeActor = null,
        int? timeoutSeconds = null,
        int? limit = null)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            return TypedResults.NotFound();
        }

        var filter = new WorkspaceEventFilter(
            WorkspaceEventFilter.ParsePatterns(events),
            taskId,
            state,
            agentKey,
            excludeActor);

        var batch = await tasks.WaitForEventsAsync(
            workspaceKey,
            filter,
            after,
            TimeSpan.FromSeconds(timeoutSeconds ?? TaskLeaseStore.DefaultWaitSeconds),
            limit ?? TaskLeaseStore.DefaultEventBatchSize,
            cancellationToken);
        return TypedResults.Json(batch, CyberdyneJson.Indented);
    }

    private static async Task StreamWorkspaceEventsAsync(
        string workspaceKey,
        HttpContext httpContext,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken,
        long? after = null,
        string? events = null,
        string? taskId = null,
        string? state = null,
        string? agentKey = null,
        string? excludeActor = null)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        long? startingCursor = after;
        if (startingCursor is null
            && httpContext.Request.Headers.TryGetValue("Last-Event-ID", out var lastIdHeader)
            && long.TryParse(lastIdHeader.ToString().Trim(), out var parsedLastId)
            && parsedLastId >= 0)
        {
            startingCursor = parsedLastId;
        }

        var filter = new WorkspaceEventFilter(
            WorkspaceEventFilter.ParsePatterns(events),
            taskId,
            state,
            agentKey,
            excludeActor);

        httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        httpContext.Response.Headers.CacheControl = "no-cache";
        httpContext.Response.Headers.Connection = "keep-alive";
        httpContext.Response.ContentType = "text/event-stream; charset=utf-8";

        var cursor = startingCursor ?? await tasks.GetLatestEventCursorAsync(workspaceKey, cancellationToken);
        try
        {
            await httpContext.Response.WriteAsync($": connected cursor={cursor}\n\n", cancellationToken);
            await httpContext.Response.Body.FlushAsync(cancellationToken);

            var keepaliveInterval = TimeSpan.FromSeconds(20);
            while (!cancellationToken.IsCancellationRequested)
            {
                var batch = await tasks.WaitForEventsAsync(
                    workspaceKey,
                    filter,
                    cursor,
                    keepaliveInterval,
                    TaskLeaseStore.DefaultEventBatchSize,
                    cancellationToken);

                cursor = batch.Cursor;
                if (batch.Matched)
                {
                    foreach (var ev in batch.Events)
                    {
                        var json = JsonSerializer.Serialize(ev, CyberdyneJson.Compact);
                        await httpContext.Response.WriteAsync(
                            $"id: {ev.Cursor}\nevent: {ev.Type}\ndata: {json}\n\n",
                            cancellationToken);
                    }
                }
                else
                {
                    await httpContext.Response.WriteAsync(": keepalive\n\n", cancellationToken);
                }

                await httpContext.Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal client disconnect.
        }
    }

    private static async Task<Results<RedirectHttpResult, NotFound, BadRequest<string>>> UploadTaskAttachmentsAsync(
        string workspaceKey,
        string taskId,
        HttpRequest request,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        if (await tasks.GetTaskAsync(workspaceKey, taskId, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        if (!request.HasFormContentType)
        {
            return TypedResults.BadRequest("Expected a multipart form upload.");
        }

        var form = await request.ReadFormAsync(cancellationToken);
        var files = form.Files.GetFiles("files").Where(file => file.Length > 0).ToArray();
        if (files.Length == 0)
        {
            return TypedResults.BadRequest("Choose or paste at least one file.");
        }

        var description = form["description"].ToString();
        var role = form["role"].ToString();
        foreach (var file in files)
        {
            await using var content = file.OpenReadStream();
            await tasks.AddAttachmentAsync(
                workspaceKey,
                taskId,
                file.FileName,
                content,
                file.ContentType,
                description,
                actorId: "ui",
                role: role,
                cancellationToken: cancellationToken);
        }

        return TypedResults.Redirect(TasksTabUrl(workspaceKey, taskId));
    }

    private static async Task<Results<RedirectHttpResult, NotFound>> DeleteTaskAttachmentAsync(
        string workspaceKey,
        string taskId,
        string attachmentId,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        if (!await tasks.RemoveAttachmentAsync(workspaceKey, taskId, attachmentId, actorId: "ui", cancellationToken))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Redirect(TasksTabUrl(workspaceKey, taskId));
    }

    private static async Task<RedirectHttpResult> AnswerTaskInputRequestAsync(
        string workspaceKey,
        string taskId,
        string requestId,
        HttpRequest request,
        TaskLeaseStore tasks,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        const string prefix = "field_";
        foreach (var kvp in form)
        {
            if (kvp.Key.StartsWith(prefix, StringComparison.Ordinal))
            {
                var fieldKey = kvp.Key[prefix.Length..];
                if (!string.IsNullOrWhiteSpace(fieldKey))
                {
                    values[fieldKey] = kvp.Value.ToString();
                }
            }
        }

        var actorId = form["actorId"].ToString();
        if (string.IsNullOrWhiteSpace(actorId))
        {
            actorId = "ui";
        }

        await tasks.AnswerInputRequestAsync(
            workspaceKey,
            taskId,
            requestId,
            values,
            actorId,
            fromMcp: false,
            cancellationToken);

        var returnTab = form["returnTab"].ToString();
        var redirectUrl = returnTab == "global-inbox" ? "/" : string.Equals(returnTab, "inbox", StringComparison.OrdinalIgnoreCase)
            ? $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=inbox"
            : TasksTabUrl(workspaceKey, taskId);
        return TypedResults.Redirect(redirectUrl);
    }

    private static async Task<RedirectHttpResult> AcceptKnowledgeSuggestionAsync(
        string workspaceKey,
        string suggestionId,
        HttpContext httpContext,
        HttpRequest request,
        KnowledgeSuggestionStore suggestions,
        CancellationToken cancellationToken)
    {
        var workspace = (WorkspaceRecord)httpContext.Items[WorkspaceItemKey]!;
        var form = await request.ReadFormAsync(cancellationToken);
        var note = form["note"].ToString();

        var result = await suggestions.AcceptAsync(
            workspace,
            suggestionId,
            string.IsNullOrWhiteSpace(note) ? null : note,
            cancellationToken);

        if (!result.Accepted)
        {
            var err = Uri.EscapeDataString(result.Error ?? "Failed to apply suggestion.");
            return TypedResults.Redirect(
                $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=suggestions&suggestionId={Uri.EscapeDataString(suggestionId)}&error={err}");
        }

        return TypedResults.Redirect(
            $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=suggestions&refresh=1&suggestionId={Uri.EscapeDataString(suggestionId)}");
    }

    private static async Task<RedirectHttpResult> RejectKnowledgeSuggestionAsync(
        string workspaceKey,
        string suggestionId,
        HttpRequest request,
        KnowledgeSuggestionStore suggestions,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var note = form["note"].ToString();

        await suggestions.RejectAsync(
            workspaceKey,
            suggestionId,
            string.IsNullOrWhiteSpace(note) ? null : note,
            cancellationToken);

        return TypedResults.Redirect(
            $"/workspaces/{Uri.EscapeDataString(workspaceKey)}?tab=suggestions&suggestionId={Uri.EscapeDataString(suggestionId)}");
    }

    private static IResult GetMcpDiagnostics(
        McpDiagnosticsStore diagnostics,
        int? limit = null,
        string? workspace = null,
        bool errorsOnly = false)
    {
        var snapshot = diagnostics.GetSnapshot(
            limit ?? 50,
            workspace,
            errorsOnly);
        return TypedResults.Json(snapshot, CyberdyneJson.Indented);
    }

    private static IResult GetDiagnosticsLogs(
        McpDiagnosticsStore diagnostics,
        string? kind = null,
        int? lines = null)
    {
        var snapshot = diagnostics.ReadLogTail(kind ?? "mcp", lines ?? 100);
        return TypedResults.Json(snapshot, CyberdyneJson.Indented);
    }

    private sealed class RequireAntiforgeryMetadata : IAntiforgeryMetadata
    {
        public static readonly RequireAntiforgeryMetadata Instance = new();

        public bool RequiresValidation => true;
    }
}
