# Cyberdyne
Empowering the future. An unopinionated local .NET 10 substrate for building knowledge, agentic tools primarily targeting AI coding harnesses (**Claude**, **Antigravity**, and **Codex**).

Cyberdyne runs as a single local app combining a Streamable HTTP MCP server, a CLI, and a live Blazor web UI (`http://localhost:9003`).

## Quick Start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
# Install as a global .NET tool
dotnet pack Cyberdyne.csproj -c Release -o ./nupkg
dotnet tool install --global --add-source ./nupkg Cyberdyne.Tool

# Start the local web UI + MCP server (http://localhost:9003)
cyberdyne

# Onboard a repo (writes MCP configs for Claude Code, Codex, and Antigravity)
cyberdyne init --path C:\path\to\your-repo --shared-lib work=C:\work\wiki
```

Open the repo in Claude Code, Codex, or Antigravity — it connects to `http://localhost:9003/workspaces/<key>/mcp` and starts with `workspace_index`.

## Development

```powershell
dotnet build
dotnet test
dotnet watch run
```
