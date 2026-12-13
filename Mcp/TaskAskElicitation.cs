using System.Text.Json;
using Cyberdyne.Workflows;
using ModelContextProtocol.Protocol;

namespace Cyberdyne.Mcp;

/// <summary>
/// MRTR delivery for <c>task_ask</c> (SEP-2322; wiki/specs/orchestrated-task-workflow.md, "MRTR spike result").
/// Round 1 stores the Input Request first, so the Inbox always has it, then asks in the harness when the
/// client can show a form. Round 2 records an accepted answer. A decline or cancel with no content can mean
/// that nobody is at the session, so the request stays open in the Inbox.
/// </summary>
public static class TaskAskElicitation
{
    /// <summary>The key of the one input request in the <c>input_required</c> result.</summary>
    public const string InputKey = "answer";

    /// <summary>The <c>answeredBy</c> value of an answer that came back through a harness form.</summary>
    public const string AnsweredBy = "harness-form";

    private const string StatePrefix = "task_ask:v1:";

    /// <summary>
    /// True when the client speaks MRTR (spec 2026-07-28) and declares form elicitation. Throwing
    /// <see cref="InputRequiredException"/> to any other client is a JSON-RPC internal error.
    /// </summary>
    public static bool CanAsk(bool isMrtrSupported, ClientCapabilities? capabilities) =>
        isMrtrSupported && capabilities?.Elicitation?.Form is not null;

    public static string EncodeState(string taskId, string requestId) => $"{StatePrefix}{taskId}:{requestId}";

    public static bool TryDecodeState(string? state, out string taskId, out string requestId)
    {
        taskId = requestId = string.Empty;
        if (state is null || !state.StartsWith(StatePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var parts = state[StatePrefix.Length..].Split(':');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return false;
        }

        (taskId, requestId) = (parts[0], parts[1]);
        return true;
    }

    public static ElicitRequestParams BuildForm(TaskInputRequest request)
    {
        var properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>(StringComparer.Ordinal);
        foreach (var field in request.Fields)
        {
            properties[field.Key] = field.Kind switch
            {
                TaskInputFieldKinds.Choice => new ElicitRequestParams.UntitledSingleSelectEnumSchema
                {
                    Title = field.Label,
                    Enum = [.. field.Options],
                },
                TaskInputFieldKinds.Bool => new ElicitRequestParams.BooleanSchema { Title = field.Label },
                _ => new ElicitRequestParams.StringSchema { Title = field.Label },
            };
        }

        var message = request.AttachmentIds.Count == 0
            ? request.Prompt
            : $"{request.Prompt}\n\nAttachments to look at in the Cyberdyne Inbox: {string.Join(", ", request.AttachmentIds)}.";

        return new ElicitRequestParams
        {
            Message = message,
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = properties,
                Required = [.. request.Fields.Where(field => field.Required).Select(field => field.Key)],
            },
        };
    }

    public static InputRequiredException Ask(TaskInputRequest request) =>
        new(
            new Dictionary<string, InputRequest>(StringComparer.Ordinal)
            {
                [InputKey] = InputRequest.ForElicitation(BuildForm(request)),
            },
            EncodeState(request.TaskId, request.RequestId));

    /// <summary>
    /// The accepted form values as answer strings, or null when the client declined, cancelled or sent nothing.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ReadAcceptedValues(IDictionary<string, InputResponse>? responses)
    {
        if (responses is null || !responses.TryGetValue(InputKey, out var response))
        {
            return null;
        }

        var result = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
        if (result is not { IsAccepted: true, Content: { } content })
        {
            return null;
        }

        return content.ToDictionary(pair => pair.Key, pair => ToAnswerText(pair.Value), StringComparer.Ordinal);
    }

    private static string ToAnswerText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array => string.Join(", ", value.EnumerateArray().Select(ToAnswerText)),
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => value.GetRawText(),
    };
}
