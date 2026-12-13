# Cyberdyne Bootstrap

This repository keeps Claude instructions in the Cyberdyne workspace, not in repo-local instruction files.

Use the MCP server named `cyberdyne` and call `workspace_index` first. Then read only the listed `cyberdyne://` resources that are relevant to the task.

If the MCP server is unavailable, ask the user to start the Cyberdyne web app or run `cyberdyne init` instead of loading broad repo context from this file.

In a fresh clone there is no workspace yet: `.cyberdyne/` is local and not in git. Read `README.md` for how to build, test and run Cyberdyne, and for its design rules.
