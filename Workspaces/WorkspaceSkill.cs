namespace Cyberdyne.Workspaces;

/// <summary>
/// Generates the canonical Anthropic Agent Skill (<c>SKILL.md</c>) that teaches a Skills-aware harness
/// how to navigate this repository's Cyberdyne workspace.
/// </summary>
public static class WorkspaceSkill
{
    public const string SkillName = "cyberdyne-knowledge";

    public static readonly string RelativePath =
        Path.Combine(".claude", "skills", SkillName, "SKILL.md");

    public static string Markdown(string? workspaceName)
    {
        var name = (workspaceName ?? string.Empty).Replace(":", string.Empty).Trim();
        if (name.Length == 0)
        {
            name = "this project";
        }

        return string.Join("\n", new[]
        {
            "---",
            $"name: {SkillName}",
            $"description: Project knowledge, conventions, prior decisions, and architecture for {name}, served by the cyberdyne MCP server. Use when you need durable context about this repository before reading source files.",
            "---",
            $"# {name} knowledge",
            "",
            "This repository keeps its durable knowledge in a Cyberdyne workspace, served over the `cyberdyne` MCP server.",
            "",
            "## How to use",
            "",
            "1. Call `workspace_index` on the `cyberdyne` MCP server first. It returns a compact map: the active plan, the knowledge index, recent sessions, and the `cyberdyne://` resources available.",
            "2. Read only the `cyberdyne://` resources relevant to your task. Do not load broad repo context up front.",
            "3. File durable findings back as OKF concepts so the next session starts better-informed.",
            "",
            "If the `cyberdyne` MCP server is not connected, ask the user to start the Cyberdyne app or run `cyberdyne init`; do not fall back to reading the whole repository.",
            ""
        });
    }
}
