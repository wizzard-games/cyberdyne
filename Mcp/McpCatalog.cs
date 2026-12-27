using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Extensions.Apps;
using ModelContextProtocol.Server;

namespace Cyberdyne.Mcp;

/// <summary>
/// Canonical catalog of Cyberdyne MCP tool names and <c>cyberdyne://</c> resource URIs.
/// Tool names are derived via reflection from the registered <see cref="McpServerToolAttribute"/>
/// methods so <c>workspace_index</c> cannot drift from the actual MCP tool surface.
/// </summary>
public static class McpCatalog
{
    public static readonly IReadOnlyList<Type> RegisteredToolTypes =
    [
        typeof(WorkspaceTools),
        typeof(TaskWorkflowTools),
        typeof(ProjectTools),
        typeof(GitTools),
        typeof(McpAppUiTools)
    ];

    /// <summary>
    /// Agent-visible MCP tool names derived from <see cref="RegisteredToolTypes"/>,
    /// excluding app-only tools (<c>McpUiToolVisibility.App</c>).
    /// </summary>
    public static readonly IReadOnlyList<string> AllToolNames = DiscoverAgentVisibleTools();

    public static class Resources
    {
        public const string Workspace = "cyberdyne://workspace";
        public const string WorkspacePlan = "cyberdyne://workspace/plan";
        public const string KnowledgeIndex = "cyberdyne://knowledge/index";
        public const string KnowledgeTodo = "cyberdyne://knowledge/todo";
        public const string KnowledgeConceptBase = "cyberdyne://knowledge/concepts";
        // {+conceptId} (RFC 6570 reserved expansion) also matches "/", so a doc reads by its plain kb path
        // (wiki/dev-loop), the form skills link it by. The escaped form (wiki%2Fdev-loop) still works.
        public const string KnowledgeConceptTemplate = "cyberdyne://knowledge/concepts/{libraryKey}/{+conceptId}";
        public const string KnowledgeDiagnostics = "cyberdyne://knowledge/diagnostics";
        public const string QueryViewTemplate = "cyberdyne://views/{viewName}";

        public static string KnowledgeConcept(string libraryKey, string conceptId) =>
            $"cyberdyne://knowledge/concepts/{libraryKey}/{conceptId}";

        public static string QueryView(string viewName) =>
            $"cyberdyne://views/{viewName}";

        public static readonly IReadOnlyList<string> DefaultIndexResources =
        [
            Workspace,
            WorkspacePlan,
            KnowledgeIndex,
            KnowledgeTodo,
            KnowledgeConceptTemplate,
            KnowledgeDiagnostics
        ];
    }

    private static IReadOnlyList<string> DiscoverAgentVisibleTools()
    {
        var names = new List<string>();
        foreach (var toolType in RegisteredToolTypes)
        {
            foreach (var method in toolType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (toolAttr is null || IsAppOnlyTool(method))
                {
                    continue;
                }

                var toolName = string.IsNullOrWhiteSpace(toolAttr.Name) ? method.Name : toolAttr.Name;
                names.Add(toolName);
            }
        }

        return names.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsAppOnlyTool(MethodInfo method)
    {
        var appUi = method.GetCustomAttribute<McpAppUiAttribute>();
        if (appUi?.Visibility is { Length: > 0 } vis
            && vis.All(v => string.Equals(v, McpUiToolVisibility.App, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var meta in method.GetCustomAttributes<McpMetaAttribute>())
        {
            if (!string.Equals(meta.Name, "ui", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(meta.JsonValue))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(meta.JsonValue);
                if (doc.RootElement.TryGetProperty("visibility", out var visibility)
                    && visibility.ValueKind == JsonValueKind.Array)
                {
                    var values = visibility.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString())
                        .ToArray();
                    if (values.Length > 0 && values.All(v => string.Equals(v, "app", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed metadata; treat as agent-visible.
            }
        }

        return false;
    }
}
