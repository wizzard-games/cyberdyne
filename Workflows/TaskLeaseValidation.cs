using System.Globalization;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;

namespace Cyberdyne.Workflows;

/// <summary>
/// Pure validation, normalization, and formatting helpers shared across <see cref="TaskLeaseStore"/>
/// and its attachment/request partials.
/// </summary>
internal static class TaskLeaseValidation
{
    public static string TaskResourceUri(string taskId) =>
        $"cyberdyne://tasks/{Uri.EscapeDataString(taskId)}";

    public static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static int ClampTtl(int? ttlSeconds) =>
        Math.Clamp(
            ttlSeconds ?? TaskLeaseStore.DefaultLeaseTtlSeconds,
            TaskLeaseStore.MinLeaseTtlSeconds,
            TaskLeaseStore.MaxLeaseTtlSeconds);

    public static void RequireWorkspaceKey(string workspaceKey)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            throw new ArgumentException("Workspace key is invalid.");
        }
    }

    public static string RequireText(string? value, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message);
        }

        return value.Trim();
    }

    public static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Returns null for a blank note, which keeps the one that the Task has.</summary>
    public static string? NormalizeHandoffNote(string? note)
    {
        var cleaned = Clean(note);
        return cleaned is null || cleaned.Length <= TaskLeaseStore.MaxHandoffNoteLength
            ? cleaned
            : throw new ArgumentException(
                $"The handoff note is {cleaned.Length} characters, over the limit of {TaskLeaseStore.MaxHandoffNoteLength}. Keep only what the next session needs.");
    }

    public static string? NormalizeOptionalAgentKey(string? agentKey)
    {
        var cleaned = Clean(agentKey);
        if (cleaned is null)
        {
            return null;
        }

        if (!WorkspaceKeys.IsValid(cleaned))
        {
            throw new ArgumentException($"Agent key '{cleaned}' is invalid.");
        }

        return cleaned;
    }

    public static IReadOnlyList<string> NormalizeHarnesses(IReadOnlyList<string>? harnesses) =>
        (harnesses ?? [])
            .Select(name => HarnessIdentity.NormalizeName(name)
                ?? throw new ArgumentException($"Harness name '{name}' is invalid."))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public static string NormalizeTaskId(string taskId)
    {
        var cleaned = RequireText(taskId, "Task id is required.");
        if (!WorkspaceKeys.IsValid(cleaned))
        {
            throw new ArgumentException("Task id must be 3-64 lowercase letters, numbers, or hyphens.");
        }

        return cleaned;
    }

    public static string? NormalizeOptionalPath(string? value)
    {
        var cleaned = Clean(value);
        if (cleaned is null)
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(cleaned);
        }
        catch
        {
            return cleaned;
        }
    }

    public static void RequireActiveLease(AgentTask task, string leaseToken)
    {
        if (task.State != TaskLeaseStates.InProgress || task.Lease is null)
        {
            throw new InvalidOperationException($"Task '{task.TaskId}' is not actively leased (state: '{task.State}').");
        }

        if (!string.Equals(task.Lease.Token, leaseToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Lease token does not match the active lease for task '{task.TaskId}'.");
        }

        if (task.Lease.IsExpired)
        {
            throw new InvalidOperationException(
                $"Lease for task '{task.TaskId}' expired at {task.Lease.ExpiresAt:O}. Re-claim the task first.");
        }
    }

    public static string NormalizeAttachmentFileName(string? fileName)
    {
        var name = Path.GetFileName(RequireText(fileName, "Attachment file name is required.").Replace('\\', '/'));
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        if (name.Length == 0 || name is "." or "..")
        {
            throw new ArgumentException("Attachment file name is invalid.");
        }

        if (name.Length > TaskLeaseStore.MaxAttachmentFileNameLength)
        {
            var extension = Path.GetExtension(name);
            var maxStemLength = TaskLeaseStore.MaxAttachmentFileNameLength - extension.Length;
            name = maxStemLength > 0
                ? name[..maxStemLength] + extension
                : name[..TaskLeaseStore.MaxAttachmentFileNameLength];
        }

        return name;
    }

    public static IReadOnlyList<TaskInputField> NormalizeFields(IReadOnlyList<TaskInputField> fields)
    {
        if (fields is null || fields.Count == 0)
        {
            throw new ArgumentException("At least one field is required.");
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<TaskInputField>(fields.Count);
        foreach (var field in fields)
        {
            var key = RequireText(field.Key, "Each field must have a key.");
            if (!seenKeys.Add(key))
            {
                throw new ArgumentException($"Duplicate field key '{key}'.");
            }

            var label = RequireText(field.Label, $"Field '{key}' must have a label.");
            var kind = TaskInputFieldKinds.Normalize(field.Kind);
            var options = (field.Options ?? [])
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Select(o => o.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (kind == TaskInputFieldKinds.Choice && options.Length == 0)
            {
                throw new ArgumentException($"Choice field '{key}' must define at least one option.");
            }

            result.Add(new TaskInputField(key, label, kind, options, field.Required));
        }

        return result;
    }

    public static Dictionary<string, string> ValidateAnswerValues(
        IReadOnlyList<TaskInputField> fields,
        IReadOnlyDictionary<string, string> values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            values.TryGetValue(field.Key, out var raw);
            var cleaned = Clean(raw);

            if (cleaned is null)
            {
                if (field.Required)
                {
                    throw new ArgumentException($"Required field '{field.Label}' ({field.Key}) must be answered.");
                }

                continue;
            }

            if (field.Kind == TaskInputFieldKinds.Choice
                && !field.Options.Contains(cleaned, StringComparer.Ordinal))
            {
                throw new ArgumentException($"Field '{field.Key}' value '{cleaned}' is not one of the allowed options.");
            }

            if (field.Kind == TaskInputFieldKinds.Bool)
            {
                cleaned = cleaned.ToLowerInvariant() switch
                {
                    "true" or "yes" or "1" => "true",
                    "false" or "no" or "0" => "false",
                    _ => throw new ArgumentException($"Boolean field '{field.Key}' must be 'true' or 'false'.")
                };
            }

            result[field.Key] = cleaned;
        }

        return result;
    }
}
