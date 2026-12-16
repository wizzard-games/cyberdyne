using System.Text;
using Cyberdyne.Storage;

namespace Cyberdyne.Rules;

/// <summary>
/// Renders the active Global + Workspace <c>rules.json</c> configuration as Markdown
/// for <c>cyberdyne://views/rules</c>.
/// </summary>
public sealed class RulesViewRenderer(CyberdyneRulesEngine rulesEngine)
{
    public string Render(WorkspaceRecord workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var ruleset = rulesEngine.LoadRuleset(workspace);
        var originLookup = ruleset.Origins.ToDictionary(
            o => $"{o.WorkflowName}\0{o.RuleName}",
            o => o,
            StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("# Workspace Rules");
        sb.AppendLine();
        sb.AppendLine($"- Global file: `{ruleset.GlobalPath}` ({(ruleset.GlobalExists ? (ruleset.InheritGlobal ? "loaded" : "ignored: inheritGlobal=false") : "not present")})");
        sb.AppendLine($"- Workspace file: `{ruleset.WorkspacePath}` ({(ruleset.WorkspaceExists ? "loaded" : "not present")})");

        if (ruleset.DisabledRuleSelectors.Count > 0)
        {
            sb.AppendLine($"- Disabled selectors: {string.Join(", ", ruleset.DisabledRuleSelectors.Select(s => $"`{s}`"))}");
        }

        if (ruleset.Errors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Configuration Errors");
            sb.AppendLine();
            foreach (var error in ruleset.Errors)
            {
                sb.AppendLine($"- **{error.Source}** (`{error.FilePath}`): {error.Message}");
            }
        }

        if (ruleset.Workflows.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("_No rules configured._");
            return sb.ToString().TrimEnd();
        }

        foreach (var workflow in ruleset.Workflows)
        {
            sb.AppendLine();
            sb.AppendLine($"## {workflow.WorkflowName}");
            sb.AppendLine();

            var rules = workflow.Rules?.ToArray() ?? [];
            if (rules.Length == 0)
            {
                sb.AppendLine("_No rules in this workflow._");
                continue;
            }

            foreach (var rule in rules)
            {
                originLookup.TryGetValue($"{workflow.WorkflowName}\0{rule.RuleName}", out var origin);
                var sourceTag = origin is null ? "" : $" [{origin.Source}]";
                var status = rule.Enabled ? "enabled" : "disabled";
                sb.AppendLine($"### {rule.RuleName}{sourceTag} ({status})");
                sb.AppendLine();

                if (!string.IsNullOrWhiteSpace(rule.Expression))
                {
                    sb.AppendLine($"- Expression: `{rule.Expression}`");
                }

                if (!string.IsNullOrWhiteSpace(rule.ErrorMessage))
                {
                    sb.AppendLine($"- Message: {rule.ErrorMessage}");
                }

                var effect = CyberdyneRulesEngine.GetStringProperty(rule.Properties, "effect");
                if (!string.IsNullOrWhiteSpace(effect))
                {
                    sb.AppendLine($"- Effect: `{effect}`");
                }

                var doc = CyberdyneRulesEngine.GetStringProperty(rule.Properties, "doc");
                if (!string.IsNullOrWhiteSpace(doc))
                {
                    sb.AppendLine($"- Doc: `{doc}`");
                }

                var addTags = CyberdyneRulesEngine.GetStringListProperty(rule.Properties, "addTags");
                if (addTags.Count > 0)
                {
                    sb.AppendLine($"- Add tags: {string.Join(", ", addTags.Select(t => $"`{t}`"))}");
                }

                var setProps = CyberdyneRulesEngine.GetStringMapProperty(rule.Properties, "setProperties");
                if (setProps.Count > 0)
                {
                    sb.AppendLine($"- Set properties: {string.Join(", ", setProps.Select(p => $"`{p.Key}={p.Value}`"))}");
                }

                var targetProp = CyberdyneRulesEngine.GetStringProperty(rule.Properties, "targetProperty");
                if (!string.IsNullOrWhiteSpace(targetProp))
                {
                    sb.AppendLine($"- Target property: `{targetProp}`");
                }

                var targetTag = CyberdyneRulesEngine.GetStringProperty(rule.Properties, "targetTag");
                if (!string.IsNullOrWhiteSpace(targetTag))
                {
                    sb.AppendLine($"- Target tag: `{targetTag}`");
                }

                var diagMsg = CyberdyneRulesEngine.GetStringProperty(rule.Properties, "diagnosticMessage")
                    ?? CyberdyneRulesEngine.GetStringProperty(rule.Properties, "diagnostic");
                if (!string.IsNullOrWhiteSpace(diagMsg))
                {
                    sb.AppendLine($"- Diagnostic: {diagMsg}");
                }

                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }
}
