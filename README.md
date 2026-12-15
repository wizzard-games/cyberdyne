# Cyberdyne
Empowering the future. An unopinionated local .NET 10 substrate for building knowledge, agentic tools primarily targeting AI coding harnesses (**Claude**, **Antigravity**, and **Codex**).

Cyberdyne runs as a single local app combining a Streamable HTTP MCP server, a CLI, and a live Blazor web UI (`http://localhost:9003`).

## Quick Start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
# Install as a global .NET tool from NuGet
dotnet tool install --global WizzardGames.Cyberdyne --prerelease

# Start the local web UI + MCP server (http://localhost:9003)
cyberdyne

# Onboard a repo (writes MCP configs for Claude Code, Codex, and Antigravity)
cyberdyne init --path C:\path\to\your-repo --shared-lib work=C:\work\wiki
```

Open the repo in Claude Code, Codex, or Antigravity — it connects to `http://localhost:9003/workspaces/<key>/mcp` and starts with `workspace_index`.

### Task widget in Claude

Claude shows the task widget from a repo's `.mcp.json`, but it refuses the widget's buttons. They work when the server comes from the Claude Desktop config. `cyberdyne init` asks before it adds the workspace there. Pass `--claude-desktop` to add it without the question:

```powershell
cyberdyne init --path C:\path\to\your-repo --claude-desktop
```

This needs Node.js, because Claude Desktop reaches Cyberdyne through the [`mcp-remote`](https://github.com/punkpeye/mcp-remote) bridge. Start Cyberdyne, then restart Claude Desktop.

## Git Diff, Worktrees & Agent CODEOWNERS

Cyberdyne exposes read-only git inspection over both MCP and the Blazor UI:

- **MCP tools:** `git_status` (live worktrees, dirty/ahead-behind state, bound tasks, drift/orphan flags, refs) and `git_diff` (diff any commits, branches, tags, linked worktrees, or Tasks with glob `pathFilter` and a shareable `uiUrl`).
- **Shareable Diff UI:** `/workspaces/<key>/diff` supports `?base=&head=&commit=&worktree=&staged=1&mergeBase=1&path=&taskId=`, plus inline line/file review comments (**Copy Review Prompt** or **Request Changes on Task**).
- **Agent CODEOWNERS:** Add `paths:` (and optional `agent_prompt:` / `review:`) to any Knowledge doc's YAML frontmatter to automatically match changed diff files and return tailored guidance over `git_diff` and in the diff UI.
- **Guarded Local Merge (UI-only):** On an `approved` Task with a bound branch, click **Merge & Complete** in the UI to merge cleanly into the main checkout (optionally removing the clean linked worktree). Refuses dirty trees or conflicts without modifying files, returning a copyable prompt for your Harness.

## Development

```powershell
dotnet build
dotnet test
dotnet watch run
```
