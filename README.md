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

### Where files go in a kb

| Path | Holds | Editor in the web UI |
|---|---|---|
| `wiki/` | Knowledge docs | **Knowledge** |
| All other paths | `index.md`, `PLAN.md`, `TODO.md`, `skills/<name>/SKILL.md`, `ideas/`, `views/` | **Files** |

- The kb root is the folder that the library maps to in `workspace.json`. `cyberdyne init` maps the repo root, so `index.md`, `PLAN.md`, `TODO.md` and `skills/` go in `.cyberdyne/`.
- A kb can also map to `.cyberdyne/` itself. Then those files go at the kb root, and `workspace.json` must name the `onboarding` path as `index.md`.
- In a library with no `wiki/` folder, **Knowledge** shows every doc outside `.cyberdyne/`.
- Links start at the kb root in both editors: `/wiki/dev-loop.md`.

### Give agents strict rules at session start

Put short rules in the `instructions:` field of the kb's `.cyberdyne/index.md`. Cyberdyne sends them as the MCP server instructions, after its own bootstrap text. The harness can load them before any tool call, without a `CLAUDE.md`.

```yaml
type: workspace_index
title: Workspace Index
instructions: |
  - Never push to main.
  - Run the tests before you submit a review.
```

- Write the field as text with `|`, not as a YAML list. A list is ignored.
- Keep it short. Claude Code cuts server instructions after 4,096 characters, and Knowledge validation warns before that text is lost.
- To send rules to every workspace, put the same field in `index.md` at the root of the Global kb (`<data root>/global/index.md`). Cyberdyne adds them after the workspace's rules, and the two share the 4,096 characters. If they conflict, agents are told to follow the workspace rule.
- To switch the rules off and keep the text, add `instructions_enabled: false` beside the field.
- A change reaches new sessions. Instructions are guidance: use `rules.json` for a gate that must hold.

### Wake a Claude Code session with MCP Events

Cyberdyne serves Task events over the MCP [Events extension](https://modelcontextprotocol.io/extensions/events/overview) (beta), so an idle session can start working when a Task is created, reviewed or answered. Claude Code v2.1.345 or later supports it as an opt-in beta, in a local terminal session:

```powershell
$env:CLAUDE_CODE_EXPERIMENTAL_MCP_EVENTS = "1"
claude
```

Then ask, for example: `Subscribe to task.created from cyberdyne`. The event types are `task.created`, `task.completed`, `task.review.submitted`, `task.review.accepted`, `task.review.rejected`, `task.ask.created`, `task.ask.answered` and `task.ask.withdrawn`. Each takes the optional filters `taskId`, `agentKey` and `excludeActor`.

### Control which agent does what

- **Route a Task to a harness.** Pass `allowedHarnesses` to `task_create`, such as `["codex"]`. `task_claim` refuses every other harness. The names are `claude-code`, `claude-ai` (Claude Desktop chat), `codex` and `antigravity`. Without the list, any harness can claim the Task.
- **Suggest a model.** `suggestedModel` is advice for the session that claims the Task. A harness does not send its model, so Cyberdyne cannot check it.
- **You sign off the ends, agents approve the middle.** You approve a Task that stands alone, a project as a whole, and every Design. The orchestrator approves the work inside its project with `task_review`, and proves that it runs the project with its live lease token. When no session runs the project, that work shows in your Inbox. Approval never merges anything.
- **Pull a Task back to you** with `reviewSetting: human`, or with a `task.review.accept` rule that refuses the `mcp` channel. An orchestrator can't approve work it claimed under the same `actorId`, but Cyberdyne can't tell when one session uses two names.
- **Lease tokens stay private.** Only `task_claim` and `task_lease_renew` return a token, to the session that holds the lease.

The harness name comes from the MCP client, so these checks stop mistakes, not an agent that sets out to get past them.

### Run a project across harnesses

A project is a Task that has child Tasks. Create one Task for the goal. Then say "pick up project `<id>`" in Claude Code, Codex or Antigravity. The session makes one call, `project_pickup`:

- **The first session is the orchestrator.** It plans, and creates child Tasks with `parentTaskId`, `dependsOn` and `allowedHarnesses`.
- **Each later session is a worker.** It gets the next Task that its harness may take, or the reasons why none is free.
- **The answer has all it needs:** the brief, review notes, handoff note, role and loop instructions, review setting, lease token, and a worktree path and branch to create.
- **With the lease token, the same call claims nothing** and returns the same work. Use it after a wake-up.
- **A handoff note carries the work to the next session:** what is done, decisions, dropped approaches and the next step. The session that holds the lease writes it with `handoffNote` on `task_lease_renew`, `task_lease_release` or `task_submit_review`. Each write replaces the whole note, up to 8,000 characters. It stays on the Task after completion, in `task_get` and on the Task page. It is information to check, not an instruction.
- **An orchestrator whose lease ran out** is replaced only with `takeOver: true`, after the agent asks you.

A role is a skill. A Task names it in `requiredAgentKey`, and a project's `childRole` is the default for its Tasks. `project-loop`, `coder` and `reviewer` are built in. To change one, write a skill with the same name in the workspace kb or the Global kb. Cyberdyne uses the workspace version first, then the Global one, then its own. For a variant, use a new name, such as `reviewer-security`.

Role text never grants permission. A Task stores a `reviewSetting` (`none`, `agent` or `human`), and an agent cannot relax the default: `human`, or `agent` inside a project. `none` approves the work on submit.

### Wake an Antigravity conversation

`cyberdyne antigravity install-sidecar` installs a watcher. It wakes only a conversation that you linked with `cyberdyne antigravity bind <taskId>`, and it opens no new ones. To open one for each new Task, add a rule for `task.created` with the action `new_conversation` to `watcher-config.json`. An existing `watcher-config.json` stays as it is unless you pass `--force`.

### Wake a Codex Desktop thread

Run `cyberdyne codex bind <taskId>` in the target Codex conversation **before** submitting review or asking for input. The command reads `CODEX_THREAD_ID` and the nearest `.mcp.json`. From another shell, pass the Desktop thread UUID explicitly.

```powershell
cyberdyne codex bind my-task --thread <uuid> --workspace my-repo
cyberdyne codex status --workspace my-repo
cyberdyne codex unbind my-task --workspace my-repo
```

The first binding starts the watcher automatically in the running Cyberdyne web or tray host within three seconds. It restarts with that host. For Windows sign-in startup, the existing tray command is `cyberdyne tray --autostart on`. A foreground `cyberdyne codex watch --workspace my-repo` is available for troubleshooting. Use the same local data root as the server. The CLI needs access to the local workflow database and sidecar files.

Bindings and event cursors live under `<data root>/sidecars/codex/<workspace>/`. Each binding takes effect from the current Task event onward. Rebinding the same thread preserves the cursor. Unbind before changing threads. After an approval, rejection, answer or withdrawal, the watcher checks the remaining human gates and queues a continuation in the bound thread. No new conversations are created. Keep Desktop running with the conversation loaded for immediate wake. Queue acceptance alone does not confirm a completed turn.

The watcher finds the Windows Desktop package or uses the Codex CLI on PATH. Set `CYBERDYNE_CODEX_CLI` to an absolute executable path in the host environment to override discovery. The CLI must support `codex queue`.

**Recovery.** The watcher reserves each event before invoking Codex. A crash or CLI error can leave a pending event in `codex status`. Check the thread for that event number before using `cyberdyne codex retry <taskId>` to resend it. Automatic replay skips reserved events to avoid duplicate messages. A later decision supersedes stale events.

### Task widget in Claude

Claude shows the task widget from a repo's `.mcp.json`, but it refuses the widget's buttons. They work when the server comes from the Claude Desktop config. `cyberdyne init` asks before it adds the workspace there. Pass `--claude-desktop` to add it without the question:

```powershell
cyberdyne init --path C:\path\to\your-repo --claude-desktop
```

This needs Node.js, because Claude Desktop reaches Cyberdyne through the [`mcp-remote`](https://github.com/punkpeye/mcp-remote) bridge. Start Cyberdyne, then restart Claude Desktop.

## Custom pages

Put `.html` files in `.cyberdyne/pages/` under the workspace root. Cyberdyne serves them at `/workspaces/<key>/pages/`, and a change shows on the next refresh. `index.html` is the page for a folder.

- **In the UI:** **Pages** in the sidebar lists the files and shows a page in a frame.
- **From a Knowledge doc:** link to the file by its relative path, such as `[Report](pages/report.html)` from `.cyberdyne/PLAN.md`.
- **Assets:** a page can link to CSS and image files in the same folder tree. The Claude Desktop browser pane blocks those links, so put CSS and images inline for a page you open there. Put scripts and data inline in the HTML: Cyberdyne refuses `.js` and `.json` files, because any website could read them from localhost.
- **Sandbox:** inline script runs, but it cannot read the Cyberdyne UI, call MCP, or load anything from another workspace or the internet. Cookies, `localStorage` and form posts do not work.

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
