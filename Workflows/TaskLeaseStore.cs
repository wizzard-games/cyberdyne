using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Microsoft.Data.Sqlite;

namespace Cyberdyne.Workflows;

/// <summary>
/// Durable SQLite store (in <c>workflow.sqlite</c>) for agent tasks, TTL leases, worktree/branch
/// bindings, and cross-session review packets. Every lease transition uses atomic SQLite
/// <c>BEGIN IMMEDIATE</c> transactions and compare-and-set checks so concurrent clients
/// (Claude Desktop, Antigravity, ChatGPT) cannot double-claim a task or collide on the same
/// active worktree/branch.
/// </summary>
public sealed partial class TaskLeaseStore(
    CyberdyneStorageOptions options,
    TimeProvider timeProvider,
    ResourceChangeNotifier? notifier = null)
{
    public const int DefaultLeaseTtlSeconds = 1800;
    public const int MinLeaseTtlSeconds = 60;
    public const int MaxLeaseTtlSeconds = 86400;

    /// <summary>Higher than the cap on a board list: a child Task left out would look like finished work.</summary>
    public const int MaxChildTasks = 1000;

    /// <summary>Each pickup returns the whole note, so it must stay short.</summary>
    public const int MaxHandoffNoteLength = 8000;

    private const string DbFileName = "workflow.sqlite";

    private readonly string _dataRoot = options.DataRoot;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ResourceChangeNotifier? _notifier = notifier;
    private readonly ConcurrentDictionary<string, byte> _initializedPaths =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public async Task<AgentTask> CreateTaskAsync(
        string workspaceKey,
        string title,
        string description,
        int priority = 0,
        string? requiredAgentKey = null,
        string? requestedTaskId = null,
        string? actorId = null,
        string? harness = null,
        IReadOnlyList<string>? allowedHarnesses = null,
        string? suggestedModel = null,
        string? parentTaskId = null,
        IReadOnlyList<string>? dependsOn = null,
        string? reviewSetting = null,
        string? childRole = null,
        bool requestedByUser = false,
        string? origin = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        origin = TaskOrigins.Normalize(origin);
        title = TaskLeaseValidation.RequireText(title, "Title is required.");
        actorId = TaskLeaseValidation.Clean(actorId);
        description = TaskLeaseValidation.Clean(description) ?? "";
        requiredAgentKey = TaskLeaseValidation.NormalizeOptionalAgentKey(requiredAgentKey);
        var harnesses = TaskLeaseValidation.NormalizeHarnesses(allowedHarnesses);
        suggestedModel = TaskLeaseValidation.Clean(suggestedModel);
        parentTaskId = TaskLeaseValidation.Clean(parentTaskId);
        childRole = TaskLeaseValidation.NormalizeOptionalAgentKey(childRole);
        var dependencies = (dependsOn ?? [])
            .Select(id => TaskLeaseValidation.RequireText(id, "A dependsOn Task id is empty."))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var taskId = string.IsNullOrWhiteSpace(requestedTaskId)
            ? $"task-{Guid.NewGuid():N}"[..17]
            : TaskLeaseValidation.NormalizeTaskId(requestedTaskId);
        var now = _timeProvider.GetUtcNow();

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        if (parentTaskId is not null && dependencies.Contains(parentTaskId, StringComparer.Ordinal))
        {
            throw new ArgumentException($"A Task cannot depend on its own project '{parentTaskId}', which ends after it.");
        }

        // A dependency must exist first, and nothing edits the list later, so Tasks cannot wait for each other in a circle.
        foreach (var dependency in dependencies)
        {
            _ = await ReadTaskRowAsync(connection, tx, workspaceKey, dependency, now, cancellationToken)
                ?? throw new InvalidOperationException($"dependsOn names Task '{dependency}', which was not found.");
        }

        var parent = parentTaskId is null
            ? null
            : await ReadTaskRowAsync(connection, tx, workspaceKey, parentTaskId, now, cancellationToken)
                ?? throw new InvalidOperationException($"Parent Task '{parentTaskId}' was not found.");
        if (parent?.ParentTaskId is { } project)
        {
            throw new InvalidOperationException($"Task '{parentTaskId}' belongs to project '{project}', so it cannot have child Tasks. Use '{project}' as the parent.");
        }

        requiredAgentKey ??= parent?.ChildRole;
        // The user signs off a Task that stands alone and the result of a project. The work inside a project is the orchestrator's to approve.
        var defaultReview = parent switch
        {
            null => TaskReviewSettings.Human,
            { ReviewSetting: TaskReviewSettings.None } => TaskReviewSettings.None,
            _ => TaskReviewSettings.Agent
        };
        reviewSetting = TaskLeaseValidation.Clean(reviewSetting) is { } requested
            ? TaskReviewSettings.Normalize(requested)
            : defaultReview;
        if (!requestedByUser && TaskReviewSettings.IsWeaker(reviewSetting, defaultReview))
        {
            throw new InvalidOperationException(
                $"Only the user can relax the review setting from '{defaultReview}' to '{reviewSetting}', in the web UI.");
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText =
            """
            insert into agent_tasks(
                workspace_key, task_id, title, description, state, priority, required_agent_key,
                allowed_harnesses, suggested_model, parent_task_id, depends_on, review_setting, child_role,
                created_at, updated_at)
            values (
                $workspace_key, $task_id, $title, $description, $state, $priority, $required_agent_key,
                $allowed_harnesses, $suggested_model, $parent_task_id, $depends_on, $review_setting, $child_role,
                $created_at, $updated_at);
            """;
        insert.Parameters.AddWithValue("$workspace_key", workspaceKey);
        insert.Parameters.AddWithValue("$task_id", taskId);
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$description", description);
        insert.Parameters.AddWithValue("$state", TaskLeaseStates.Open);
        insert.Parameters.AddWithValue("$priority", priority);
        insert.Parameters.AddWithValue("$required_agent_key", (object?)requiredAgentKey ?? DBNull.Value);
        insert.Parameters.AddWithValue("$allowed_harnesses", harnesses.Count == 0 ? DBNull.Value : string.Join(',', harnesses));
        insert.Parameters.AddWithValue("$suggested_model", (object?)suggestedModel ?? DBNull.Value);
        insert.Parameters.AddWithValue("$parent_task_id", (object?)parentTaskId ?? DBNull.Value);
        insert.Parameters.AddWithValue("$depends_on", dependencies.Length == 0 ? DBNull.Value : string.Join(',', dependencies));
        insert.Parameters.AddWithValue("$review_setting", reviewSetting);
        insert.Parameters.AddWithValue("$child_role", (object?)childRole ?? DBNull.Value);
        insert.Parameters.AddWithValue("$created_at", now.ToString("O"));
        insert.Parameters.AddWithValue("$updated_at", now.ToString("O"));
        try
        {
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException($"Task '{taskId}' already exists.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            "task_create",
            actorId,
            agentKey: requiredAgentKey,
            TaskLeaseStates.Open,
            TaskLeaseStates.Open,
            JsonSerializer.SerializeToElement(new
            {
                title,
                priority,
                requiredAgentKey,
                harness,
                allowedHarnesses = harnesses,
                suggestedModel,
                parentTaskId,
                dependsOn = dependencies,
                reviewSetting,
                childRole,
                origin
            }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId, created: true);
        return (await GetTaskAsync(workspaceKey, taskId, cancellationToken))!;
    }

    public Task<TaskActionResult> ClaimTaskAsync(
        string workspaceKey,
        string taskId,
        string actorId,
        string? agentKey = null,
        int? ttlSeconds = null,
        string? worktreePath = null,
        string? branch = null,
        string? baseSha = null,
        CancellationToken cancellationToken = default) =>
        ClaimTaskAsync(
            new ClaimTaskRequest(workspaceKey, taskId, actorId, agentKey, ttlSeconds, worktreePath, branch, baseSha),
            cancellationToken);

    public async Task<TaskActionResult> ClaimTaskAsync(
        ClaimTaskRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspaceKey = request.WorkspaceKey;
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        var taskId = TaskLeaseValidation.RequireText(request.TaskId, "Task id is required.");
        var actorId = TaskLeaseValidation.RequireText(request.ActorId, "Actor id is required.");
        var agentKey = TaskLeaseValidation.NormalizeOptionalAgentKey(request.AgentKey);
        var ttl = TaskLeaseValidation.ClampTtl(request.TtlSeconds);

        var normalizedWorktreePath = TaskLeaseValidation.NormalizeOptionalPath(request.WorktreePath);
        var normalizedBranch = TaskLeaseValidation.Clean(request.Branch);
        var normalizedBaseSha = TaskLeaseValidation.Clean(request.BaseSha);

        // Resolve git metadata BEFORE opening the SQLite write transaction.
        if (normalizedWorktreePath is not null)
        {
            var git = GitWorktreeResolver.Resolve(normalizedWorktreePath);
            if (git is not null)
            {
                normalizedBranch ??= git.Branch;
                normalizedBaseSha ??= git.HeadSha;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.AddSeconds(ttl);
        var leaseToken = $"lease-{Guid.NewGuid():N}";

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");

        if (!string.IsNullOrWhiteSpace(existing.RequiredAgentKey)
            && !string.Equals(existing.RequiredAgentKey, agentKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' requires agent '{existing.RequiredAgentKey}', but caller agent is '{agentKey ?? "(none)"}'.");
        }

        if (existing.AllowedHarnesses.Count > 0
            && (request.Harness is null || !existing.AllowedHarnesses.Contains(request.Harness)))
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' is only for {string.Join(" or ", existing.AllowedHarnesses)}, but this call came from {request.Harness ?? "an unknown harness"}. Pick another Task.");
        }

        if (await ReadUnfinishedAsync(connection, tx, workspaceKey, existing.DependsOn, cancellationToken) is { Count: > 0 } unfinished)
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' waits for {string.Join(" and ", unfinished.Select(id => $"'{id}'"))} to be completed.");
        }

        var isTakeover = false;
        if (existing.State == TaskLeaseStates.InProgress)
        {
            if (existing.Lease is not null && !existing.Lease.IsExpired)
            {
                throw new InvalidOperationException(
                    $"Task '{taskId}' is already leased by '{existing.Lease.Holder}' until {existing.Lease.ExpiresAt:O}.");
            }

            isTakeover = true;
        }
        else if (existing.State is not TaskLeaseStates.Open and not TaskLeaseStates.ChangesRequested)
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' cannot be claimed while in state '{existing.State}'.");
        }

        var effectiveWorktreePath = normalizedWorktreePath ?? existing.Worktree?.Path;
        var effectiveBranch = normalizedBranch ?? existing.Worktree?.Branch;
        var effectiveBaseSha = normalizedBaseSha ?? existing.Worktree?.BaseSha;

        await EnsureWorktreeNotLeasedByAnotherTaskAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            effectiveWorktreePath,
            effectiveBranch,
            now,
            cancellationToken);

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText =
            """
            update agent_tasks
            set state = $to_state,
                assigned_agent_key = $agent_key,
                lease_holder = $lease_holder,
                lease_token = $lease_token,
                lease_acquired_at = $now,
                lease_expires_at = $expires_at,
                worktree_path = $worktree_path,
                branch = $branch,
                base_sha = $base_sha,
                updated_at = $now
            where workspace_key = $workspace_key
              and task_id = $task_id
              and (
                    state in ('open', 'changes_requested')
                    or (state = 'in_progress' and (lease_expires_at is null or lease_expires_at <= $now))
                  );
            """;
        update.Parameters.AddWithValue("$to_state", TaskLeaseStates.InProgress);
        update.Parameters.AddWithValue("$agent_key", (object?)agentKey ?? DBNull.Value);
        update.Parameters.AddWithValue("$lease_holder", actorId);
        update.Parameters.AddWithValue("$lease_token", leaseToken);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$expires_at", expiresAt.ToString("O"));
        update.Parameters.AddWithValue("$worktree_path", (object?)effectiveWorktreePath ?? DBNull.Value);
        update.Parameters.AddWithValue("$branch", (object?)effectiveBranch ?? DBNull.Value);
        update.Parameters.AddWithValue("$base_sha", (object?)effectiveBaseSha ?? DBNull.Value);
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);

        var rows = await update.ExecuteNonQueryAsync(cancellationToken);
        if (rows != 1)
        {
            throw new InvalidOperationException($"Task '{taskId}' could not be claimed due to a concurrent update.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            isTakeover ? "lease_takeover" : "task_claim",
            actorId,
            agentKey,
            existing.State,
            TaskLeaseStates.InProgress,
            JsonSerializer.SerializeToElement(new
            {
                ttlSeconds = ttl,
                expiresAt = expiresAt.ToString("O"),
                worktreePath = effectiveWorktreePath,
                branch = effectiveBranch,
                baseSha = effectiveBaseSha,
                previousHolder = isTakeover ? existing.Lease?.Holder : null,
                harness = request.Harness
            }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            TaskLeaseStates.InProgress,
            (isTakeover
                ? $"Took over expired lease for task '{taskId}'."
                : $"Claimed task '{taskId}'.")
                + (existing.SuggestedModel is null ? "" : $" Suggested model: {existing.SuggestedModel}."),
            leaseToken,
            expiresAt,
            TaskLeaseValidation.TaskResourceUri(taskId));
    }

    public async Task<TaskActionResult> RenewLeaseAsync(
        string workspaceKey,
        string taskId,
        string leaseToken,
        int? ttlSeconds = null,
        string? worktreePath = null,
        string? branch = null,
        string? headSha = null,
        string? handoffNote = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        leaseToken = TaskLeaseValidation.RequireText(leaseToken, "Lease token is required.");
        handoffNote = TaskLeaseValidation.NormalizeHandoffNote(handoffNote);
        var ttl = TaskLeaseValidation.ClampTtl(ttlSeconds);
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.AddSeconds(ttl);

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        TaskLeaseValidation.RequireActiveLease(existing, leaseToken);

        var effectiveWorktreePath = TaskLeaseValidation.NormalizeOptionalPath(worktreePath) ?? existing.Worktree?.Path;
        var effectiveBranch = TaskLeaseValidation.Clean(branch) ?? existing.Worktree?.Branch;
        var effectiveHeadSha = TaskLeaseValidation.Clean(headSha) ?? existing.Worktree?.HeadSha;

        await EnsureWorktreeNotLeasedByAnotherTaskAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            effectiveWorktreePath,
            effectiveBranch,
            now,
            cancellationToken);

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText =
            """
            update agent_tasks
            set lease_expires_at = $expires_at,
                worktree_path = $worktree_path,
                branch = $branch,
                head_sha = $head_sha,
                handoff_note = coalesce($handoff_note, handoff_note),
                updated_at = $now
            where workspace_key = $workspace_key
              and task_id = $task_id
              and state = 'in_progress'
              and lease_token = $lease_token;
            """;
        update.Parameters.AddWithValue("$expires_at", expiresAt.ToString("O"));
        update.Parameters.AddWithValue("$worktree_path", (object?)effectiveWorktreePath ?? DBNull.Value);
        update.Parameters.AddWithValue("$branch", (object?)effectiveBranch ?? DBNull.Value);
        update.Parameters.AddWithValue("$head_sha", (object?)effectiveHeadSha ?? DBNull.Value);
        update.Parameters.AddWithValue("$handoff_note", (object?)handoffNote ?? DBNull.Value);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);
        update.Parameters.AddWithValue("$lease_token", leaseToken);

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Lease renewal failed for task '{taskId}'.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            "lease_renew",
            existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            existing.State,
            existing.State,
            JsonSerializer.SerializeToElement(new
            {
                ttlSeconds = ttl,
                expiresAt = expiresAt.ToString("O"),
                worktreePath = effectiveWorktreePath,
                branch = effectiveBranch,
                headSha = effectiveHeadSha,
                handoffNoteWritten = handoffNote is not null
            }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            TaskLeaseStates.InProgress,
            $"Renewed lease for task '{taskId}'.",
            leaseToken,
            expiresAt,
            TaskLeaseValidation.TaskResourceUri(taskId));
    }

    public async Task<TaskActionResult> ReleaseLeaseAsync(
        string workspaceKey,
        string taskId,
        string? leaseToken,
        string? reason = null,
        bool force = false,
        string? actorId = null,
        string? handoffNote = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        handoffNote = TaskLeaseValidation.NormalizeHandoffNote(handoffNote);
        var now = _timeProvider.GetUtcNow();

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        if (existing.State != TaskLeaseStates.InProgress)
        {
            throw new InvalidOperationException($"Task '{taskId}' does not have an active lease (state: '{existing.State}').");
        }

        if (!force)
        {
            leaseToken = TaskLeaseValidation.RequireText(leaseToken, "Lease token is required unless force is true.");
            if (existing.Lease is null || !string.Equals(existing.Lease.Token, leaseToken, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Lease token does not match the active lease for task '{taskId}'.");
            }
        }

        // An expired lease can still be released, but only a live one can write the note.
        if (handoffNote is not null)
        {
            TaskLeaseValidation.RequireActiveLease(existing, leaseToken ?? "");
        }

        var nextState = !string.IsNullOrWhiteSpace(existing.Review?.Feedback)
            ? TaskLeaseStates.ChangesRequested
            : TaskLeaseStates.Open;

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText = force
            ? """
              update agent_tasks
              set state = $to_state,
                  lease_holder = null,
                  lease_token = null,
                  lease_acquired_at = null,
                  lease_expires_at = null,
                  handoff_note = coalesce($handoff_note, handoff_note),
                  updated_at = $now
              where workspace_key = $workspace_key
                and task_id = $task_id
                and state = 'in_progress';
              """
            : """
              update agent_tasks
              set state = $to_state,
                  lease_holder = null,
                  lease_token = null,
                  lease_acquired_at = null,
                  lease_expires_at = null,
                  handoff_note = coalesce($handoff_note, handoff_note),
                  updated_at = $now
              where workspace_key = $workspace_key
                and task_id = $task_id
                and state = 'in_progress'
                and lease_token = $lease_token;
              """;
        update.Parameters.AddWithValue("$to_state", nextState);
        update.Parameters.AddWithValue("$handoff_note", (object?)handoffNote ?? DBNull.Value);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);
        if (!force)
        {
            update.Parameters.AddWithValue("$lease_token", leaseToken!);
        }

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Lease release failed for task '{taskId}' due to a concurrent update.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            force ? "lease_force_release" : "lease_release",
            TaskLeaseValidation.Clean(actorId) ?? existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            existing.State,
            nextState,
            JsonSerializer.SerializeToElement(
                new { reason = TaskLeaseValidation.Clean(reason), force, handoffNoteWritten = handoffNote is not null },
                CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            nextState,
            force ? $"Force-released lease for task '{taskId}'." : $"Released lease for task '{taskId}'.",
            Resource: TaskLeaseValidation.TaskResourceUri(taskId));
    }

    public Task<TaskActionResult> SubmitForReviewAsync(
        string workspaceKey,
        string taskId,
        string leaseToken,
        string summary,
        string? headSha = null,
        string? diffSummary = null,
        string? testsRun = null,
        IReadOnlyList<string>? artifacts = null,
        string? worktreePath = null,
        string? branch = null,
        string? handoffNote = null,
        bool holdForUser = false,
        CancellationToken cancellationToken = default) =>
        SubmitForReviewAsync(
            new SubmitReviewRequest(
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
                holdForUser),
            cancellationToken);

    public async Task<TaskActionResult> SubmitForReviewAsync(
        SubmitReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspaceKey = request.WorkspaceKey;
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        var taskId = TaskLeaseValidation.RequireText(request.TaskId, "Task id is required.");
        var leaseToken = TaskLeaseValidation.RequireText(request.LeaseToken, "Lease token is required.");
        var summary = TaskLeaseValidation.RequireText(request.Summary, "Review summary is required.");
        var normalizedWorktreePath = TaskLeaseValidation.NormalizeOptionalPath(request.WorktreePath);
        var normalizedBranch = TaskLeaseValidation.Clean(request.Branch);
        var normalizedHeadSha = TaskLeaseValidation.Clean(request.HeadSha);
        var handoffNote = TaskLeaseValidation.NormalizeHandoffNote(request.HandoffNote);

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);

        // Resolve git metadata BEFORE acquiring the SQLite write lock.
        string? resolvedWorktreeTarget = normalizedWorktreePath;
        GitWorktreeInfo? resolvedGit = null;
        if (normalizedHeadSha is null)
        {
            resolvedWorktreeTarget ??= await ReadStoredWorktreePathAsync(connection, workspaceKey, taskId, cancellationToken);
            if (resolvedWorktreeTarget is not null)
            {
                resolvedGit = GitWorktreeResolver.Resolve(resolvedWorktreeTarget);
            }
        }

        var now = _timeProvider.GetUtcNow();
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        TaskLeaseValidation.RequireActiveLease(existing, leaseToken);
        var approved = existing.IsPreApproved && !request.HoldForUser;
        var toState = approved ? TaskLeaseStates.Approved : TaskLeaseStates.AwaitingReview;

        var effectiveWorktreePath = normalizedWorktreePath ?? existing.Worktree?.Path;
        var effectiveBranch = normalizedBranch ?? existing.Worktree?.Branch;
        var effectiveHeadSha = normalizedHeadSha ?? existing.Worktree?.HeadSha;
        if (effectiveWorktreePath is not null
            && effectiveHeadSha is null
            && resolvedGit is not null
            && string.Equals(effectiveWorktreePath, resolvedWorktreeTarget, StringComparison.OrdinalIgnoreCase))
        {
            effectiveHeadSha ??= resolvedGit.HeadSha;
            effectiveBranch ??= resolvedGit.Branch;
        }

        var evidence = new ReviewEvidencePayload(
            TaskLeaseValidation.Clean(request.DiffSummary),
            TaskLeaseValidation.Clean(request.TestsRun),
            (request.Artifacts ?? [])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText =
            """
            update agent_tasks
            set state = $to_state,
                lease_holder = null,
                lease_token = null,
                lease_acquired_at = null,
                lease_expires_at = null,
                worktree_path = $worktree_path,
                branch = $branch,
                head_sha = $head_sha,
                review_summary = $review_summary,
                review_evidence_json = $review_evidence_json,
                review_feedback = null,
                reviewed_by = null,
                handoff_note = coalesce($handoff_note, handoff_note),
                updated_at = $now
            where workspace_key = $workspace_key
              and task_id = $task_id
              and state = 'in_progress'
              and lease_token = $lease_token;
            """;
        update.Parameters.AddWithValue("$to_state", toState);
        update.Parameters.AddWithValue("$worktree_path", (object?)effectiveWorktreePath ?? DBNull.Value);
        update.Parameters.AddWithValue("$branch", (object?)effectiveBranch ?? DBNull.Value);
        update.Parameters.AddWithValue("$head_sha", (object?)effectiveHeadSha ?? DBNull.Value);
        update.Parameters.AddWithValue("$handoff_note", (object?)handoffNote ?? DBNull.Value);
        update.Parameters.AddWithValue("$review_summary", summary);
        update.Parameters.AddWithValue("$review_evidence_json", JsonSerializer.Serialize(evidence, CyberdyneJson.Indented));
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);
        update.Parameters.AddWithValue("$lease_token", leaseToken);

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Task '{taskId}' could not be submitted for review.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            "review_submit",
            existing.Lease?.Holder,
            existing.Lease?.AgentKey,
            existing.State,
            toState,
            JsonSerializer.SerializeToElement(new
            {
                summary,
                worktreePath = effectiveWorktreePath,
                branch = effectiveBranch,
                headSha = effectiveHeadSha,
                evidence,
                preApproved = approved,
                handoffNoteWritten = handoffNote is not null
            }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            toState,
            approved
                ? $"Task '{taskId}' was approved in advance, so it is approved now and the write lease is released. Tell the user what you did. This does not allow a merge: follow the user's and the repo's rules for that, then call task_complete."
                : $"Submitted task '{taskId}' for cross-session review and released the write lease.",
            Resource: TaskLeaseValidation.TaskResourceUri(taskId));
    }

    public async Task<TaskActionResult> ReviewTaskAsync(
        string workspaceKey,
        string taskId,
        string reviewerId,
        bool accept,
        string? noteOrFeedback = null,
        string? projectLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        reviewerId = TaskLeaseValidation.RequireText(reviewerId, "Reviewer id is required.");
        if (!accept)
        {
            noteOrFeedback = TaskLeaseValidation.RequireText(noteOrFeedback, "Rejection feedback is required.");
        }

        var now = _timeProvider.GetUtcNow();
        var toState = accept ? TaskLeaseStates.Approved : TaskLeaseStates.ChangesRequested;

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        if (existing.State != TaskLeaseStates.AwaitingReview)
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' is in state '{existing.State}' and is not awaiting review.");
        }

        if (accept && projectLeaseToken is not null)
        {
            await RequireOrchestratorMayApproveAsync(connection, tx, existing, projectLeaseToken, now, cancellationToken);
        }

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText =
            """
            update agent_tasks
            set state = $to_state,
                review_feedback = $feedback,
                reviewed_by = $reviewed_by,
                updated_at = $now
            where workspace_key = $workspace_key
              and task_id = $task_id
              and state = 'awaiting_review';
            """;
        update.Parameters.AddWithValue("$to_state", toState);
        update.Parameters.AddWithValue("$feedback", (object?)TaskLeaseValidation.Clean(noteOrFeedback) ?? DBNull.Value);
        update.Parameters.AddWithValue("$reviewed_by", reviewerId);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Task '{taskId}' review transition failed due to a concurrent update.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            accept ? "review_accept" : "review_reject",
            reviewerId,
            agentKey: null,
            existing.State,
            toState,
            JsonSerializer.SerializeToElement(new { accept, note = TaskLeaseValidation.Clean(noteOrFeedback), byOrchestrator = accept && projectLeaseToken is not null }, CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            toState,
            accept
                ? $"Approved task '{taskId}'."
                : $"Requested changes on task '{taskId}'. The bound worktree/branch is preserved for re-claim.",
            Resource: TaskLeaseValidation.TaskResourceUri(taskId));
    }

    /// <summary>
    /// The live lease on the project is the proof that the caller runs it. A role name is only what a session says about itself.
    /// The check for own work compares actor ids, so it stops a mistake, not a session that uses two names.
    /// </summary>
    private static async Task RequireOrchestratorMayApproveAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        AgentTask task,
        string projectLeaseToken,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!task.OrchestratorMayApprove)
        {
            throw new InvalidOperationException(
                $"Only the user can approve task '{task.TaskId}': {(task.ParentTaskId is null ? "it is not part of a project" : task.HasDesigns ? "it has Designs to sign off" : "its review setting is human")}. Tell the user it is ready to approve, or reject it with a note.");
        }

        var project = await ReadTaskRowAsync(connection, transaction, task.WorkspaceKey, task.ParentTaskId!, now, cancellationToken)
            ?? throw new InvalidOperationException($"Project '{task.ParentTaskId}' was not found.");
        TaskLeaseValidation.RequireActiveLease(project, projectLeaseToken);
        if (string.Equals(task.ClaimedBy?.ActorId, project.Lease!.Holder, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'{project.Lease.Holder}' built task '{task.TaskId}', so it cannot approve it. Ask the user to review it.");
        }
    }

    public async Task<TaskActionResult> CompleteTaskAsync(
        string workspaceKey,
        string taskId,
        string actorId,
        string? mergeCommit = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        actorId = TaskLeaseValidation.RequireText(actorId, "Actor id is required.");
        var now = _timeProvider.GetUtcNow();

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        if (existing.State != TaskLeaseStates.Approved)
        {
            throw new InvalidOperationException(
                $"Task '{taskId}' must be in state 'approved' before completion (current state: '{existing.State}').");
        }

        await using var update = connection.CreateCommand();
        update.Transaction = tx;
        update.CommandText =
            """
            update agent_tasks
            set state = $to_state,
                head_sha = coalesce($merge_commit, head_sha),
                updated_at = $now
            where workspace_key = $workspace_key
              and task_id = $task_id
              and state = 'approved';
            """;
        update.Parameters.AddWithValue("$to_state", TaskLeaseStates.Completed);
        update.Parameters.AddWithValue("$merge_commit", (object?)TaskLeaseValidation.Clean(mergeCommit) ?? DBNull.Value);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$workspace_key", workspaceKey);
        update.Parameters.AddWithValue("$task_id", taskId);

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Task '{taskId}' could not be completed.");
        }

        await AppendEventAsync(
            connection,
            tx,
            workspaceKey,
            taskId,
            "task_complete",
            actorId,
            existing.Lease?.AgentKey,
            existing.State,
            TaskLeaseStates.Completed,
            JsonSerializer.SerializeToElement(
                new { mergeCommit = TaskLeaseValidation.Clean(mergeCommit), note = TaskLeaseValidation.Clean(note) },
                CyberdyneJson.Indented),
            now,
            cancellationToken);

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            TaskLeaseStates.Completed,
            $"Completed task '{taskId}'.",
            Resource: TaskLeaseValidation.TaskResourceUri(taskId));
    }

    /// <summary>
    /// Deletes a task with its events, attachments, and input requests, then its attachment files.
    /// A task that holds a live lease is refused unless <paramref name="leaseToken"/> matches it.
    /// The audit trail goes with the task.
    /// </summary>
    public async Task<TaskActionResult> DeleteTaskAsync(
        string workspaceKey,
        string taskId,
        string? leaseToken = null,
        CancellationToken cancellationToken = default)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        taskId = TaskLeaseValidation.RequireText(taskId, "Task id is required.");
        leaseToken = TaskLeaseValidation.Clean(leaseToken);
        var now = _timeProvider.GetUtcNow();

        await using var connection = await OpenForWriteAsync(workspaceKey, cancellationToken);
        await using var tx = await WorkspaceSqlite.BeginImmediateTransactionAsync(connection, cancellationToken);

        var existing = await ReadTaskRowAsync(connection, tx, workspaceKey, taskId, now, cancellationToken)
            ?? throw new InvalidOperationException($"Task '{taskId}' was not found.");
        if (existing.HasActiveLease)
        {
            if (leaseToken is null)
            {
                throw new InvalidOperationException(
                    $"Task '{taskId}' is leased by '{existing.Lease!.Holder}' until {existing.Lease.ExpiresAt:O}. Pass its leaseToken, or release the lease first.");
            }

            TaskLeaseValidation.RequireActiveLease(existing, leaseToken);
        }

        foreach (var table in (string[])["agent_task_events", "agent_task_attachments", "agent_task_requests", "agent_tasks"])
        {
            await using var delete = connection.CreateCommand();
            delete.Transaction = tx;
            delete.CommandText = $"delete from {table} where workspace_key = $workspace_key and task_id = $task_id;";
            delete.Parameters.AddWithValue("$workspace_key", workspaceKey);
            delete.Parameters.AddWithValue("$task_id", taskId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        _notifier?.NotifyTaskChanged(workspaceKey, taskId);
        TryDeleteAttachmentDirectory(workspaceKey, taskId);
        return new TaskActionResult(
            taskId,
            "deleted",
            $"Deleted task '{taskId}' ({existing.Events.Count} events, {existing.Attachments.Count} attachments, {existing.Requests.Count} input requests).");
    }

    public async Task<AgentTask?> GetTaskAsync(
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey) || string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        await using var connection = await TryOpenForReadAsync(workspaceKey, cancellationToken);
        if (connection is null)
        {
            return null;
        }

        return await ReadTaskRowAsync(connection, transaction: null, workspaceKey, taskId.Trim(), now, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentTask>> ListTasksAsync(
        string workspaceKey,
        string? state = null,
        string? agentKey = null,
        bool expiredLeasesOnly = false,
        int take = 50,
        string? parentTaskId = null,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            return [];
        }

        var now = _timeProvider.GetUtcNow();
        await using var connection = await TryOpenForReadAsync(workspaceKey, cancellationToken);
        if (connection is null)
        {
            return [];
        }

        // Query 1: load matching task rows directly.
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select task_id, title, description, state, priority, required_agent_key, assigned_agent_key,
                   lease_holder, lease_token, lease_acquired_at, lease_expires_at,
                   worktree_path, branch, base_sha, head_sha,
                   review_summary, review_evidence_json, review_feedback, reviewed_by,
                   created_at, updated_at, allowed_harnesses, suggested_model,
                   parent_task_id, depends_on, review_setting, child_role, handoff_note
            from agent_tasks
            where workspace_key = $workspace_key
              and ($state is null or state = $state)
              and ($agent_key is null or assigned_agent_key = $agent_key or required_agent_key = $agent_key)
              and ($parent_task_id is null or parent_task_id = $parent_task_id)
            order by priority desc, updated_at desc
            limit $take;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$state", (object?)TaskLeaseValidation.Clean(state)?.ToLowerInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("$agent_key", (object?)TaskLeaseValidation.Clean(agentKey)?.ToLowerInvariant() ?? DBNull.Value);
        command.Parameters.AddWithValue("$parent_task_id", (object?)TaskLeaseValidation.Clean(parentTaskId) ?? DBNull.Value);
        command.Parameters.AddWithValue("$take", Math.Clamp(take, 1, parentTaskId is null ? 200 : MaxChildTasks));

        var baseTasks = new List<AgentTask>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var task = ReadTaskFromReader(reader, workspaceKey, now);
                if (!expiredLeasesOnly || task.HasExpiredLease)
                {
                    baseTasks.Add(task);
                }
            }
        }

        if (baseTasks.Count == 0)
        {
            return [];
        }

        var taskIds = baseTasks.Select(t => t.TaskId).ToArray();

        // Queries 2, 3, 4: batch-load events, attachments, and requests for all matched tasks.
        var eventsByTask = await ReadEventsBatchAsync(connection, workspaceKey, taskIds, cancellationToken);
        var attachmentsByTask = await ReadAttachmentsBatchAsync(connection, workspaceKey, taskIds, cancellationToken);
        var requestsByTask = await ReadRequestsBatchAsync(connection, workspaceKey, taskIds, cancellationToken);

        var result = new List<AgentTask>(baseTasks.Count);
        foreach (var task in baseTasks)
        {
            eventsByTask.TryGetValue(task.TaskId, out var events);
            attachmentsByTask.TryGetValue(task.TaskId, out var attachments);
            requestsByTask.TryGetValue(task.TaskId, out var requests);

            result.Add(task with
            {
                Events = events is not null ? events : [],
                Attachments = attachments is not null ? attachments : [],
                Requests = requests is not null ? requests : []
            });
        }

        return result;
    }

    public async Task<IReadOnlyList<WorktreeTaskSummary>> ListWorktreesAsync(
        string workspaceKey,
        CancellationToken cancellationToken = default)
    {
        var tasks = await ListTasksAsync(workspaceKey, take: 200, cancellationToken: cancellationToken);

        // A completed or cancelled task keeps its binding as history, but its worktree is usually gone.
        return tasks
            .Where(task => task.State is not (TaskLeaseStates.Completed or TaskLeaseStates.Cancelled))
            .Where(task => task.Worktree is not null
                && (!string.IsNullOrWhiteSpace(task.Worktree.Path) || !string.IsNullOrWhiteSpace(task.Worktree.Branch)))
            .Select(task => new WorktreeTaskSummary(
                task.TaskId,
                task.Title,
                task.State,
                task.Lease?.AgentKey ?? task.RequiredAgentKey,
                task.Lease?.Holder,
                task.Lease?.ExpiresAt,
                task.HasExpiredLease,
                task.Worktree!.Path,
                task.Worktree.Branch,
                task.Worktree.BaseSha,
                task.Worktree.HeadSha,
                task.UpdatedAt))
            .ToArray();
    }

    private static async Task<string?> ReadStoredWorktreePathAsync(
        SqliteConnection connection,
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            select worktree_path
            from agent_tasks
            where workspace_key = $workspace_key and task_id = $task_id
            limit 1;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);

        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string s && !string.IsNullOrWhiteSpace(s) ? s : null;
    }

    /// <summary>Returns the listed Tasks that are not completed. A deleted Task holds nothing up.</summary>
    private static async Task<IReadOnlyList<string>> ReadUnfinishedAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string workspaceKey,
        IReadOnlyList<string> taskIds,
        CancellationToken cancellationToken)
    {
        if (taskIds.Count == 0)
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            $"""
            select task_id
            from agent_tasks
            where workspace_key = $workspace_key and state <> $completed and task_id in {AddTaskIdInClause(command, taskIds)}
            order by task_id;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$completed", TaskLeaseStates.Completed);

        var unfinished = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            unfinished.Add(reader.GetString(0));
        }

        return unfinished;
    }

    private static async Task EnsureWorktreeNotLeasedByAnotherTaskAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string workspaceKey,
        string currentTaskId,
        string? worktreePath,
        string? branch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) && string.IsNullOrWhiteSpace(branch))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            """
            select task_id, lease_holder, worktree_path, branch
            from agent_tasks
            where workspace_key = $workspace_key
              and task_id <> $task_id
              and state = 'in_progress'
              and lease_expires_at is not null
              and lease_expires_at > $now
              and (
                    ($worktree_path is not null and lower(worktree_path) = lower($worktree_path))
                    or ($branch is not null and lower(branch) = lower($branch))
                  )
            limit 1;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", currentTaskId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$worktree_path", (object?)worktreePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$branch", (object?)branch ?? DBNull.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var conflictTask = reader.GetString(0);
            var conflictHolder = reader.IsDBNull(1) ? "unknown" : reader.GetString(1);
            var conflictTarget = !reader.IsDBNull(3) ? $"branch '{reader.GetString(3)}'" : $"worktree '{reader.GetString(2)}'";
            throw new InvalidOperationException(
                $"Cannot bind {conflictTarget}: already actively leased by task '{conflictTask}' (holder '{conflictHolder}').");
        }
    }

    private static async Task<AgentTask?> ReadTaskRowAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string workspaceKey,
        string taskId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            select task_id, title, description, state, priority, required_agent_key, assigned_agent_key,
                   lease_holder, lease_token, lease_acquired_at, lease_expires_at,
                   worktree_path, branch, base_sha, head_sha,
                   review_summary, review_evidence_json, review_feedback, reviewed_by,
                   created_at, updated_at, allowed_harnesses, suggested_model,
                   parent_task_id, depends_on, review_setting, child_role, handoff_note
            from agent_tasks
            where workspace_key = $workspace_key and task_id = $task_id
            limit 1;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);

        AgentTask? task = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            task = ReadTaskFromReader(reader, workspaceKey, now);
        }

        var events = await ReadEventsAsync(connection, transaction, workspaceKey, taskId, cancellationToken);
        var attachments = await ReadAttachmentsAsync(connection, transaction, workspaceKey, taskId, cancellationToken);
        var requests = await ReadRequestsAsync(connection, transaction, workspaceKey, taskId, cancellationToken);
        return task with { Events = events, Attachments = attachments, Requests = requests };
    }

    private static AgentTask ReadTaskFromReader(SqliteDataReader reader, string workspaceKey, DateTimeOffset now)
    {
        var leaseHolder = reader.IsDBNull(7) ? null : reader.GetString(7);
        var leaseToken = reader.IsDBNull(8) ? null : reader.GetString(8);
        var leaseAcquiredAt = reader.IsDBNull(9) ? (DateTimeOffset?)null : TaskLeaseValidation.ParseTimestamp(reader.GetString(9));
        var leaseExpiresAt = reader.IsDBNull(10) ? (DateTimeOffset?)null : TaskLeaseValidation.ParseTimestamp(reader.GetString(10));
        var assignedAgent = reader.IsDBNull(6) ? null : reader.GetString(6);

        TaskLeaseInfo? lease = leaseHolder is not null && leaseToken is not null && leaseAcquiredAt is not null && leaseExpiresAt is not null
            ? new TaskLeaseInfo(leaseHolder, assignedAgent, leaseToken, leaseAcquiredAt.Value, leaseExpiresAt.Value, leaseExpiresAt.Value <= now)
            : null;

        var worktreePath = reader.IsDBNull(11) ? null : reader.GetString(11);
        var branch = reader.IsDBNull(12) ? null : reader.GetString(12);
        var baseSha = reader.IsDBNull(13) ? null : reader.GetString(13);
        var headSha = reader.IsDBNull(14) ? null : reader.GetString(14);
        TaskWorktreeBinding? worktree = worktreePath is not null || branch is not null || baseSha is not null || headSha is not null
            ? new TaskWorktreeBinding(worktreePath, branch, baseSha, headSha)
            : null;

        var reviewSummary = reader.IsDBNull(15) ? null : reader.GetString(15);
        var reviewEvidenceJson = reader.IsDBNull(16) ? null : reader.GetString(16);
        var reviewFeedback = reader.IsDBNull(17) ? null : reader.GetString(17);
        var reviewedBy = reader.IsDBNull(18) ? null : reader.GetString(18);
        ReviewEvidencePayload? evidence = null;
        if (!string.IsNullOrWhiteSpace(reviewEvidenceJson))
        {
            try
            {
                evidence = JsonSerializer.Deserialize<ReviewEvidencePayload>(reviewEvidenceJson, CyberdyneJson.Indented);
            }
            catch (JsonException)
            {
            }
        }

        TaskReviewPacket? review = reviewSummary is not null || reviewFeedback is not null || reviewedBy is not null || evidence is not null
            ? new TaskReviewPacket(
                reviewSummary,
                evidence?.DiffSummary,
                evidence?.TestsRun,
                evidence?.Artifacts ?? [],
                reviewFeedback,
                reviewedBy)
            : null;

        return new AgentTask(
            workspaceKey,
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            lease,
            worktree,
            review,
            TaskLeaseValidation.ParseTimestamp(reader.GetString(19)),
            TaskLeaseValidation.ParseTimestamp(reader.GetString(20)),
            [])
        {
            AllowedHarnesses = reader.IsDBNull(21) ? [] : reader.GetString(21).Split(','),
            SuggestedModel = reader.IsDBNull(22) ? null : reader.GetString(22),
            ParentTaskId = reader.IsDBNull(23) ? null : reader.GetString(23),
            DependsOn = reader.IsDBNull(24) ? [] : reader.GetString(24).Split(','),
            ReviewSetting = reader.GetString(25),
            ChildRole = reader.IsDBNull(26) ? null : reader.GetString(26),
            HandoffNoteText = reader.IsDBNull(27) ? null : reader.GetString(27)
        };
    }

    private static async Task<IReadOnlyList<AgentTaskEvent>> ReadEventsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string workspaceKey,
        string taskId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            select event_id, action, actor_id, agent_key, from_state, to_state, payload_json, created_at
            from agent_task_events
            where workspace_key = $workspace_key and task_id = $task_id
            order by event_id;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);

        var events = new List<AgentTaskEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(ReadEventFromReader(reader, offset: 0));
        }

        return events;
    }

    private static async Task<Dictionary<string, List<AgentTaskEvent>>> ReadEventsBatchAsync(
        SqliteConnection connection,
        string workspaceKey,
        IReadOnlyList<string> taskIds,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        var inClause = AddTaskIdInClause(command, taskIds);
        command.CommandText =
            $"""
            select task_id, event_id, action, actor_id, agent_key, from_state, to_state, payload_json, created_at
            from agent_task_events
            where workspace_key = $workspace_key and task_id in {inClause}
            order by event_id;
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);

        var byTask = new Dictionary<string, List<AgentTaskEvent>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            if (!byTask.TryGetValue(id, out var list))
            {
                list = [];
                byTask[id] = list;
            }

            list.Add(ReadEventFromReader(reader, offset: 1));
        }

        return byTask;
    }

    private static AgentTaskEvent ReadEventFromReader(SqliteDataReader reader, int offset)
    {
        using var payload = JsonDocument.Parse(reader.GetString(offset + 6));
        return new AgentTaskEvent(
            reader.GetInt64(offset),
            reader.GetString(offset + 1),
            reader.IsDBNull(offset + 2) ? null : reader.GetString(offset + 2),
            reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3),
            reader.GetString(offset + 4),
            reader.GetString(offset + 5),
            payload.RootElement.Clone(),
            TaskLeaseValidation.ParseTimestamp(reader.GetString(offset + 7)));
    }

    private static string AddTaskIdInClause(SqliteCommand command, IReadOnlyList<string> taskIds)
    {
        var sb = new StringBuilder("(");
        for (var i = 0; i < taskIds.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var paramName = $"$id{i}";
            sb.Append(paramName);
            command.Parameters.AddWithValue(paramName, taskIds[i]);
        }

        sb.Append(')');
        return sb.ToString();
    }

    private static async Task AppendEventAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string workspaceKey,
        string taskId,
        string action,
        string? actorId,
        string? agentKey,
        string fromState,
        string toState,
        JsonElement payload,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            insert into agent_task_events(
                workspace_key, task_id, action, actor_id, agent_key, from_state, to_state, payload_json, created_at)
            values (
                $workspace_key, $task_id, $action, $actor_id, $agent_key, $from_state, $to_state, $payload_json, $created_at);
            """;
        command.Parameters.AddWithValue("$workspace_key", workspaceKey);
        command.Parameters.AddWithValue("$task_id", taskId);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$actor_id", (object?)actorId ?? DBNull.Value);
        command.Parameters.AddWithValue("$agent_key", (object?)agentKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$from_state", fromState);
        command.Parameters.AddWithValue("$to_state", toState);
        command.Parameters.AddWithValue("$payload_json", payload.GetRawText());
        command.Parameters.AddWithValue("$created_at", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenForWriteAsync(string workspaceKey, CancellationToken cancellationToken)
    {
        TaskLeaseValidation.RequireWorkspaceKey(workspaceKey);
        var path = WorkspaceSqlite.GetDatabasePath(_dataRoot, workspaceKey, DbFileName);
        var existed = File.Exists(path);
        var connection = await WorkspaceSqlite.OpenForWriteAsync(_dataRoot, workspaceKey, DbFileName, cancellationToken);
        if (!existed || !_initializedPaths.ContainsKey(path))
        {
            try
            {
                await EnsureSchemaAsync(connection, cancellationToken);
                _initializedPaths.TryAdd(path, 0);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        return connection;
    }

    private async Task<SqliteConnection?> TryOpenForReadAsync(string workspaceKey, CancellationToken cancellationToken)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            return null;
        }

        var path = WorkspaceSqlite.GetDatabasePath(_dataRoot, workspaceKey, DbFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        // Migrate existing legacy databases once per DB path without ever creating missing DB files.
        if (!_initializedPaths.ContainsKey(path))
        {
            await using var migrationConn = await OpenForWriteAsync(workspaceKey, cancellationToken);
        }

        return await WorkspaceSqlite.TryOpenForReadAsync(_dataRoot, workspaceKey, DbFileName, cancellationToken);
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            create table if not exists agent_tasks (
                workspace_key text not null,
                task_id text not null,
                title text not null,
                description text not null,
                state text not null,
                priority integer not null default 0,
                required_agent_key text null,
                assigned_agent_key text null,
                lease_holder text null,
                lease_token text null,
                lease_acquired_at text null,
                lease_expires_at text null,
                worktree_path text null,
                branch text null,
                base_sha text null,
                head_sha text null,
                review_summary text null,
                review_evidence_json text null,
                review_feedback text null,
                reviewed_by text null,
                created_at text not null,
                updated_at text not null,
                allowed_harnesses text null,
                suggested_model text null,
                parent_task_id text null,
                depends_on text null,
                review_setting text not null default 'human',
                child_role text null,
                handoff_note text null,
                primary key (workspace_key, task_id)
            );
            create table if not exists agent_task_events (
                event_id integer primary key autoincrement,
                workspace_key text not null,
                task_id text not null,
                action text not null,
                actor_id text null,
                agent_key text null,
                from_state text not null,
                to_state text not null,
                payload_json text not null,
                created_at text not null
            );
            create table if not exists agent_task_attachments (
                workspace_key text not null,
                task_id text not null,
                attachment_id text not null,
                file_name text not null,
                content_type text not null,
                size_bytes integer not null,
                sha256 text not null,
                description text null,
                added_by text null,
                created_at text not null,
                role text not null default 'evidence',
                primary key (workspace_key, attachment_id)
            );
            create table if not exists agent_task_requests (
                workspace_key text not null,
                task_id text not null,
                request_id text not null,
                prompt text not null,
                fields_json text not null,
                attachment_ids_json text not null,
                human_only integer not null default 0,
                state text not null,
                asked_by text null,
                agent_key text null,
                answer_values_json text null,
                answered_by text null,
                answered_at text null,
                created_at text not null,
                primary key (workspace_key, request_id)
            );
            create index if not exists idx_agent_tasks_state on agent_tasks(workspace_key, state);
            create index if not exists idx_agent_task_attachments_task on agent_task_attachments(workspace_key, task_id);
            create index if not exists idx_agent_task_requests_task on agent_task_requests(workspace_key, task_id);
            create index if not exists idx_agent_task_events_task on agent_task_events(workspace_key, task_id);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        // Databases made before these columns: add them. Existing attachments become evidence.
        await AddColumnIfMissingAsync(connection, "agent_task_attachments", "role", "text not null default 'evidence'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "allowed_harnesses", "text null", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "suggested_model", "text null", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "parent_task_id", "text null", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "depends_on", "text null", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "review_setting", "text not null default 'human'", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "child_role", "text null", cancellationToken);
        await AddColumnIfMissingAsync(connection, "agent_tasks", "handoff_note", "text null", cancellationToken);
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var columns = connection.CreateCommand();
        columns.CommandText = $"select count(*) from pragma_table_info('{table}') where name = '{column}';";
        if (Convert.ToInt64(await columns.ExecuteScalarAsync(cancellationToken)) != 0)
        {
            return;
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"alter table {table} add column {column} {definition};";
        try
        {
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // Another connection added the column between the check and the alter.
        }
    }

    private sealed record ReviewEvidencePayload(
        string? DiffSummary,
        string? TestsRun,
        IReadOnlyList<string> Artifacts);
}
