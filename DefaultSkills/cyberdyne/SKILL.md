---
name: cyberdyne
description: Start here in a Cyberdyne workspace. Says how to find the work and how to write a Knowledge doc. Use at the start of work in a repo that has a cyberdyne MCP server, and before you write to the kb.
---
# Cyberdyne

Cyberdyne holds this workspace's Knowledge (Markdown docs) and its Tasks, over the `cyberdyne` MCP server.

## Start

1. Call `workspace_index`. It shows the workspace, its resources, and what waits on the user.
2. Read only the resources your task needs.
3. Load another skill from this server when its description fits your task.

## Write a doc

- Write with `knowledge_write` or `knowledge_patch`. Check a draft with `knowledge_validate`.
- Start with frontmatter: `type`, `title`, `description`.
- Link with a path from the kb root: `[Notes](/wiki/notes.md)`.
- Put one concept in one file.

This is the built-in default. A skill named `cyberdyne` in the workspace or Global kb replaces it.
