using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using RulesEngine.Models;

namespace Cyberdyne.Rules;

public sealed record RuleGateOutcome(
    string RuleName,
    string Effect,
    string Message,
    string? DocPath);

public sealed record RuleGateEvaluation(
    bool Allowed,
    IReadOnlyList<RuleGateOutcome> Denials,
    IReadOnlyList<RuleGateOutcome> Warnings)
{
    public static readonly RuleGateEvaluation Pass = new(true, [], []);
}

public sealed record KnowledgeIndexRuleResult(
    IReadOnlyList<KnowledgeDocument> Documents,
    IReadOnlyList<KnowledgeDiagnostic> Diagnostics);

/// <summary>
/// Evaluates human-owned <c>rules.json</c> workflows using Microsoft RulesEngine
/// for Task gates and Knowledge indexing enrichment.
/// </summary>
public sealed class CyberdyneRulesEngine(CyberdyneStorageOptions storageOptions)
{
    private static readonly ReSettings EngineSettings = new()
    {
        CustomTypes = [typeof(RuleHelpers), typeof(StringComparison)]
    };

    public LoadedRuleset LoadRuleset(WorkspaceRecord workspace) =>
        RulesConfigLoader.Load(storageOptions, workspace);

    public async Task<RuleGateEvaluation> EvaluateGateAsync(
        WorkspaceRecord workspace,
        string workflowName,
        RuleCallerContext caller,
        RuleTaskContext task,
        RuleDiffContext? diff = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        var ruleset = LoadRuleset(workspace);
        if (ruleset.HasErrors)
        {
            var failures = ruleset.Errors
                .Select(e => new RuleGateOutcome(
                    "RULES_CONFIG_INVALID",
                    "deny",
                    $"Invalid rules configuration at '{e.FilePath}': {e.Message}",
                    null))
                .ToArray();
            return new RuleGateEvaluation(false, failures, []);
        }

        var workflow = ruleset.Workflows.FirstOrDefault(w =>
            string.Equals(w.WorkflowName, workflowName, StringComparison.OrdinalIgnoreCase));
        if (workflow is null || workflow.Rules is null || workflow.Rules.All(r => !r.Enabled))
        {
            return RuleGateEvaluation.Pass;
        }

        var engine = new RulesEngine.RulesEngine([workflow], EngineSettings);
        var results = await engine.ExecuteAllRulesAsync(
            workflow.WorkflowName,
            new RuleParameter("caller", caller),
            new RuleParameter("task", task),
            new RuleParameter("diff", diff ?? RuleDiffContext.Empty));

        var denials = new List<RuleGateOutcome>();
        var warnings = new List<RuleGateOutcome>();

        foreach (var result in results)
        {
            if (result.IsSuccess)
            {
                continue;
            }

            var props = result.Rule.Properties;
            var effect = GetStringProperty(props, "effect") ?? "deny";
            var docPath = GetStringProperty(props, "doc");
            var baseMessage = !string.IsNullOrWhiteSpace(result.ExceptionMessage)
                ? result.ExceptionMessage.Trim()
                : !string.IsNullOrWhiteSpace(result.Rule.ErrorMessage)
                    ? result.Rule.ErrorMessage.Trim()
                    : $"Rule '{result.Rule.RuleName}' failed.";

            var message = !string.IsNullOrWhiteSpace(docPath) && !baseMessage.Contains(docPath, StringComparison.OrdinalIgnoreCase)
                ? $"{baseMessage} (see {docPath})"
                : baseMessage;

            var outcome = new RuleGateOutcome(result.Rule.RuleName, effect, message, docPath);
            if (string.Equals(effect, "warn", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(outcome);
            }
            else
            {
                denials.Add(outcome);
            }
        }

        return new RuleGateEvaluation(denials.Count == 0, denials, warnings);
    }

    public KnowledgeIndexRuleResult ApplyKnowledgeIndexRules(
        WorkspaceRecord workspace,
        IReadOnlyList<KnowledgeDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(documents);

        var ruleset = LoadRuleset(workspace);
        var diagnostics = new List<KnowledgeDiagnostic>();
        foreach (var error in ruleset.Errors)
        {
            diagnostics.Add(new KnowledgeDiagnostic(
                "RULES_CONFIG_INVALID",
                "warning",
                $"Invalid {error.Source} rules.json at '{error.FilePath}': {error.Message}",
                WorkspaceKnowledgeRoots.FallbackRootKey,
                null,
                null,
                null,
                null,
                "rules",
                null));
        }

        var workflow = ruleset.Workflows.FirstOrDefault(w =>
            string.Equals(w.WorkflowName, RulesWorkflows.KnowledgeIndex, StringComparison.OrdinalIgnoreCase));
        if (workflow is null || workflow.Rules is null || workflow.Rules.All(r => !r.Enabled) || documents.Count == 0)
        {
            return new KnowledgeIndexRuleResult(documents, diagnostics);
        }

        var engine = new RulesEngine.RulesEngine([workflow], EngineSettings);
        var enriched = new List<KnowledgeDocument>(documents.Count);

        foreach (var document in documents)
        {
            var docContext = RuleDocumentContext.FromDocument(document);
            var results = engine.ExecuteAllRulesAsync(
                    workflow.WorkflowName,
                    new RuleParameter("doc", docContext))
                .GetAwaiter()
                .GetResult();

            var tags = document.Tags.ToList();
            var tagSet = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
            var metadata = new Dictionary<string, string>(document.Metadata, StringComparer.OrdinalIgnoreCase);
            var changed = false;

            foreach (var result in results)
            {
                if (!result.IsSuccess)
                {
                    continue;
                }

                var props = result.Rule.Properties;
                var overwrite = GetBoolProperty(props, "overwrite");

                foreach (var tag in GetStringListProperty(props, "addTags"))
                {
                    if (tagSet.Add(tag))
                    {
                        tags.Add(tag);
                        changed = true;
                    }
                }

                var targetTag = GetStringProperty(props, "targetTag");
                var actionOutput = result.ActionResult?.Output?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(targetTag) && !string.IsNullOrWhiteSpace(actionOutput))
                {
                    var computedTag = actionOutput;
                    if (tagSet.Add(computedTag))
                    {
                        tags.Add(computedTag);
                        changed = true;
                    }
                }
                else if (GetBoolProperty(props, "outputAsTag") && !string.IsNullOrWhiteSpace(actionOutput))
                {
                    if (tagSet.Add(actionOutput))
                    {
                        tags.Add(actionOutput);
                        changed = true;
                    }
                }

                foreach (var pair in GetStringMapProperty(props, "setProperties"))
                {
                    if (overwrite || !metadata.ContainsKey(pair.Key))
                    {
                        metadata[pair.Key] = pair.Value;
                        changed = true;
                    }
                }

                var targetProperty = GetStringProperty(props, "targetProperty");
                if (!string.IsNullOrWhiteSpace(targetProperty) && !string.IsNullOrWhiteSpace(actionOutput))
                {
                    if (overwrite || !metadata.ContainsKey(targetProperty))
                    {
                        metadata[targetProperty] = actionOutput;
                        changed = true;
                    }
                }

                var diagnosticMessage = GetStringProperty(props, "diagnosticMessage")
                    ?? GetStringProperty(props, "diagnostic");
                if (!string.IsNullOrWhiteSpace(diagnosticMessage))
                {
                    var code = GetStringProperty(props, "diagnosticCode") ?? $"RULE_{SanitizeCode(result.Rule.RuleName)}";
                    var severity = NormalizeSeverity(GetStringProperty(props, "diagnosticSeverity"));
                    var help = GetStringProperty(props, "doc");
                    diagnostics.Add(new KnowledgeDiagnostic(
                        code,
                        severity,
                        diagnosticMessage,
                        document.RootKey,
                        document.RelativePath,
                        document.Id,
                        null,
                        null,
                        "rules",
                        help));
                }
            }

            if (!changed)
            {
                enriched.Add(document);
                continue;
            }

            var listMetadata = new Dictionary<string, IReadOnlyList<string>>(document.ListMetadata, StringComparer.OrdinalIgnoreCase);
            if (tags.Count > 0)
            {
                listMetadata["tags"] = tags.ToArray();
            }

            enriched.Add(document with
            {
                Tags = tags.ToArray(),
                Metadata = metadata,
                ListMetadata = listMetadata
            });
        }

        return new KnowledgeIndexRuleResult(enriched, diagnostics);
    }

    internal static string? GetStringProperty(IDictionary<string, object>? properties, string key)
    {
        if (properties is null || !TryGetIgnoreCase(properties, key, out var raw) || raw is null)
        {
            return null;
        }

        if (raw is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString()?.Trim(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.ToString(),
                _ => null
            };
        }

        return raw.ToString()?.Trim();
    }

    internal static bool GetBoolProperty(IDictionary<string, object>? properties, string key)
    {
        if (properties is null || !TryGetIgnoreCase(properties, key, out var raw) || raw is null)
        {
            return false;
        }

        if (raw is bool b)
        {
            return b;
        }

        if (raw is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.True
                || (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out var parsed) && parsed);
        }

        return bool.TryParse(raw.ToString(), out var result) && result;
    }

    internal static IReadOnlyList<string> GetStringListProperty(IDictionary<string, object>? properties, string key)
    {
        if (properties is null || !TryGetIgnoreCase(properties, key, out var raw) || raw is null)
        {
            return [];
        }

        var values = new List<string>();
        if (raw is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var value = element.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    var text = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : item.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        values.Add(text);
                    }
                }
            }

            return values;
        }

        if (raw is string single)
        {
            if (!string.IsNullOrWhiteSpace(single))
            {
                values.Add(single.Trim());
            }

            return values;
        }

        if (raw is IEnumerable<object> enumerable)
        {
            foreach (var item in enumerable)
            {
                var text = item?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text);
                }
            }
        }

        return values;
    }

    internal static IReadOnlyDictionary<string, string> GetStringMapProperty(IDictionary<string, object>? properties, string key)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (properties is null || !TryGetIgnoreCase(properties, key, out var raw) || raw is null)
        {
            return map;
        }

        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                var value = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()
                    : prop.Value.ToString();
                if (!string.IsNullOrWhiteSpace(prop.Name) && value is not null)
                {
                    map[prop.Name.Trim()] = value;
                }
            }

            return map;
        }

        if (raw is IDictionary<string, object> dict)
        {
            foreach (var pair in dict)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                {
                    map[pair.Key.Trim()] = pair.Value.ToString() ?? "";
                }
            }
        }

        return map;
    }

    private static bool TryGetIgnoreCase(IDictionary<string, object> properties, string key, out object? value)
    {
        if (properties.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (var pair in properties)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string NormalizeSeverity(string? severity) =>
        severity?.ToLowerInvariant() switch
        {
            "error" or "warning" or "info" => severity.ToLowerInvariant(),
            _ => "info"
        };

    private static string SanitizeCode(string ruleName) =>
        new string(ruleName.Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').ToArray());
}
