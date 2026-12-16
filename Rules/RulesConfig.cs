using System.Text.Json;
using Cyberdyne.Storage;
using RulesEngine.Models;

namespace Cyberdyne.Rules;

public sealed record LoadedRuleOrigin(
    string WorkflowName,
    string RuleName,
    string Source,
    bool DisabledByConfig);

public sealed record RulesConfigError(
    string FilePath,
    string Source,
    string Message);

public sealed record LoadedRuleset(
    string GlobalPath,
    bool GlobalExists,
    string WorkspacePath,
    bool WorkspaceExists,
    bool InheritGlobal,
    IReadOnlyList<Workflow> Workflows,
    IReadOnlyList<LoadedRuleOrigin> Origins,
    IReadOnlyList<string> DisabledRuleSelectors,
    IReadOnlyList<RulesConfigError> Errors)
{
    public bool HasErrors => Errors.Count > 0;
}

internal sealed class RulesConfigFile
{
    public int? Version { get; set; }
    public bool? InheritGlobal { get; set; }
    public List<string>? DisabledRules { get; set; }
    public List<Workflow>? Workflows { get; set; }
}

internal static class RulesConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string GetGlobalRulesPath(CyberdyneStorageOptions storageOptions) =>
        Path.Combine(storageOptions.DataRoot, "rules.json");

    public static string GetWorkspaceRulesPath(CyberdyneStorageOptions storageOptions, WorkspaceRecord workspace) =>
        !string.IsNullOrWhiteSpace(workspace.RootPath)
            ? Path.Combine(workspace.RootPath, ".cyberdyne", "rules.json")
            : Path.Combine(storageOptions.DataRoot, "workspaces", workspace.Key, "rules.json");

    public static LoadedRuleset Load(CyberdyneStorageOptions storageOptions, WorkspaceRecord workspace)
    {
        ArgumentNullException.ThrowIfNull(storageOptions);
        ArgumentNullException.ThrowIfNull(workspace);

        var globalPath = GetGlobalRulesPath(storageOptions);
        var workspacePath = GetWorkspaceRulesPath(storageOptions, workspace);
        var globalExists = File.Exists(globalPath);
        var workspaceExists = File.Exists(workspacePath);

        var errors = new List<RulesConfigError>();
        var workspaceParsed = workspaceExists
            ? ParseFile(workspacePath, "workspace", errors)
            : null;
        var inheritGlobal = workspaceParsed?.InheritGlobal ?? true;

        var globalParsed = globalExists && inheritGlobal
            ? ParseFile(globalPath, "global", errors)
            : null;

        var disabledSelectors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddDisabledSelectors(globalParsed?.DisabledRules, disabledSelectors);
        AddDisabledSelectors(workspaceParsed?.DisabledRules, disabledSelectors);

        var mergedWorkflows = new Dictionary<string, WorkflowBuilder>(StringComparer.OrdinalIgnoreCase);
        if (globalParsed is not null)
        {
            MergeWorkflows(mergedWorkflows, globalParsed.Workflows, "global", disabledSelectors);
        }

        if (workspaceParsed is not null)
        {
            MergeWorkflows(mergedWorkflows, workspaceParsed.Workflows, "workspace", disabledSelectors);
        }

        var workflows = new List<Workflow>(mergedWorkflows.Count);
        var origins = new List<LoadedRuleOrigin>();
        foreach (var builder in mergedWorkflows.Values)
        {
            workflows.Add(builder.BuildWorkflow());
            origins.AddRange(builder.Origins);
        }

        return new LoadedRuleset(
            globalPath,
            globalExists,
            workspacePath,
            workspaceExists,
            inheritGlobal,
            workflows,
            origins,
            disabledSelectors.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
            errors);
    }

    private static RulesConfigFile? ParseFile(string path, string source, List<RulesConfigError> errors)
    {
        try
        {
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var workflows = JsonSerializer.Deserialize<List<Workflow>>(json, JsonOptions) ?? [];
                return new RulesConfigFile { Workflows = workflows };
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return JsonSerializer.Deserialize<RulesConfigFile>(json, JsonOptions) ?? new RulesConfigFile();
            }

            errors.Add(new RulesConfigError(path, source, "Rules file root must be a JSON object or array of workflows."));
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            errors.Add(new RulesConfigError(path, source, ex.Message));
            return null;
        }
    }

    private static void AddDisabledSelectors(IEnumerable<string>? items, HashSet<string> target)
    {
        if (items is null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                target.Add(item.Trim());
            }
        }
    }

    private static void MergeWorkflows(
        Dictionary<string, WorkflowBuilder> target,
        IReadOnlyList<Workflow>? workflows,
        string source,
        HashSet<string> disabledSelectors)
    {
        if (workflows is null)
        {
            return;
        }

        foreach (var workflow in workflows)
        {
            if (string.IsNullOrWhiteSpace(workflow.WorkflowName))
            {
                continue;
            }

            var workflowName = workflow.WorkflowName.Trim();
            if (!target.TryGetValue(workflowName, out var builder))
            {
                builder = new WorkflowBuilder(workflowName);
                target[workflowName] = builder;
            }

            if (workflow.GlobalParams is not null)
            {
                foreach (var param in workflow.GlobalParams)
                {
                    if (!string.IsNullOrWhiteSpace(param.Name))
                    {
                        builder.GlobalParams[param.Name] = param;
                    }
                }
            }

            if (workflow.Rules is null)
            {
                continue;
            }

            foreach (var rule in workflow.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.RuleName))
                {
                    continue;
                }

                var ruleName = rule.RuleName.Trim();
                var disabled = disabledSelectors.Contains(ruleName)
                    || disabledSelectors.Contains($"{workflowName}/{ruleName}");
                var cloned = CloneRule(rule, disabled ? false : rule.Enabled);
                builder.SetRule(ruleName, cloned, source, disabled);
            }
        }
    }

    private static Rule CloneRule(Rule rule, bool enabled)
    {
        var json = JsonSerializer.Serialize(rule, JsonOptions);
        var cloned = JsonSerializer.Deserialize<Rule>(json, JsonOptions) ?? new Rule();
        cloned.Enabled = enabled;
        UnwrapActionContext(cloned.Actions?.OnSuccess);
        UnwrapActionContext(cloned.Actions?.OnFailure);
        return cloned;
    }

    private static void UnwrapActionContext(ActionInfo? action)
    {
        if (action?.Context is null)
        {
            return;
        }

        foreach (var key in action.Context.Keys.ToArray())
        {
            if (action.Context[key] is JsonElement element)
            {
                action.Context[key] = UnwrapJsonElement(element)!;
            }
        }
    }

    private static object? UnwrapJsonElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when element.TryGetInt64(out var l) => l,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText()
        };

    private sealed class WorkflowBuilder(string workflowName)
    {
        private readonly Dictionary<string, (Rule Rule, LoadedRuleOrigin Origin)> _rules = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, ScopedParam> GlobalParams { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<LoadedRuleOrigin> Origins => _rules.Values.Select(v => v.Origin);

        public void SetRule(string ruleName, Rule rule, string source, bool disabledByConfig) =>
            _rules[ruleName] = (rule, new LoadedRuleOrigin(workflowName, ruleName, source, disabledByConfig));

        public Workflow BuildWorkflow() =>
            new()
            {
                WorkflowName = workflowName,
                GlobalParams = GlobalParams.Values.ToList(),
                Rules = _rules.Values.Select(v => v.Rule).ToList()
            };
    }
}
