using System.Text.Json;
using Cyberdyne.Knowledge;
using Cyberdyne.Markdown;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class WorkspacesTests
{
    [Fact]
    public void WorkspaceKeys_ValidationIsStrict()
    {
        Assert.Equal("my-project", WorkspaceKeys.Slugify(" My Project!! "));
        Assert.True(WorkspaceKeys.IsValid("my-project"));
        Assert.False(WorkspaceKeys.IsValid("My-Project"));
        Assert.False(WorkspaceKeys.IsValid("ab"));
        Assert.False(WorkspaceKeys.IsValid("my-project-"));
        Assert.False(WorkspaceKeys.IsValid("../escape"));
    }

    [Fact]
    public async Task WorkspaceStore_PersistsUnderConfiguredRoot()
    {
        using var temp = TestDataRoot.Create();
        var store = temp.CreateStore();

        var workspace = await store.CreateWorkspaceAsync("Example Project", "", @"C:\example");
        var saved = await store.GetWorkspaceAsync(workspace.Key);
        var workspaces = await store.ListWorkspacesAsync();

        Assert.Equal("example-project", workspace.Key);
        Assert.Equal(workspace, saved);
        Assert.Single(workspaces);
        Assert.True(File.Exists(Path.Combine(temp.Root, "workspaces", workspace.Key, "workspace.json")));
    }

    [Fact]
    public async Task McpConfigInstaller_WritesStreamableHttpConfigsByDefault()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Cyberdyne", "cyberdyne", projectRoot);
        var installer = new McpConfigInstaller(store);

        var result = await installer.InstallAsync(
            "all",
            "cyberdyne",
            projectRoot,
            baseUrl: "https://localhost:9003");

        Assert.Equal("cyberdyne", result.WorkspaceKey);
        Assert.Equal("https://localhost:9003/workspaces/cyberdyne/mcp", result.EndpointUrl);
        Assert.False(File.Exists(Path.Combine(projectRoot, ".codex", "hooks.json")));
        Assert.False(File.Exists(Path.Combine(projectRoot, ".claude", "settings.local.json")));
        Assert.False(File.Exists(Path.Combine(projectRoot, ".agents", "hooks.json")));

        var profile = await File.ReadAllTextAsync(Path.Combine(projectRoot, ".cyberdyne", "index.md"));
        Assert.Contains("intro:", profile, StringComparison.Ordinal);

        var antigravityMcp = await File.ReadAllTextAsync(Path.Combine(projectRoot, ".agents", "mcp_config.json"));
        Assert.Contains("\"serverUrl\": \"https://localhost:9003/workspaces/cyberdyne/mcp\"", antigravityMcp, StringComparison.Ordinal);

        var claudeMcp = await File.ReadAllTextAsync(Path.Combine(projectRoot, ".mcp.json"));
        Assert.Contains("\"cyberdyne\"", claudeMcp, StringComparison.Ordinal);
        Assert.Contains("\"type\": \"http\"", claudeMcp, StringComparison.Ordinal);
        Assert.Contains("\"url\": \"https://localhost:9003/workspaces/cyberdyne/mcp\"", claudeMcp, StringComparison.Ordinal);

        var codexConfig = await File.ReadAllTextAsync(Path.Combine(projectRoot, ".codex", "config.toml"));
        Assert.Contains("[mcp_servers.cyberdyne]", codexConfig, StringComparison.Ordinal);
        Assert.Contains("url = 'https://localhost:9003/workspaces/cyberdyne/mcp'", codexConfig, StringComparison.Ordinal);

        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".cyberdyne", "index.md"), "custom");
        await installer.InstallAsync("codex", "cyberdyne", projectRoot, baseUrl: "https://localhost:9003");
        Assert.Equal("custom", await File.ReadAllTextAsync(Path.Combine(projectRoot, ".cyberdyne", "index.md")));

        var codexConfigAfter = await File.ReadAllTextAsync(Path.Combine(projectRoot, ".codex", "config.toml"));
        Assert.Equal(1, codexConfigAfter.Split("[mcp_servers.cyberdyne]").Length - 1);
    }

    [Fact]
    public void InitOptions_ParsesBaseUrlArgument()
    {
        var defaults = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo"], @"C:\repos\demo-repo");
        Assert.Null(defaults.BaseUrl);

        var customBase = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--base-url", "https://localhost:5001"], @"C:\repos\demo-repo");
        Assert.Equal("https://localhost:5001", customBase.BaseUrl);

        Assert.Throws<InvalidOperationException>(() =>
            InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--base-url", "https://localhost:5001/subpath"], @"C:\repos\demo-repo"));
    }

    [Fact]
    public async Task McpConfigInstaller_InfersWorkspaceFromCwd()
    {
        using var temp = TestDataRoot.Create();
        var projectRoot = temp.CreateKnowledgeRoot();
        var subdir = Path.Combine(projectRoot, "src");
        Directory.CreateDirectory(subdir);
        var store = temp.CreateStore();
        await store.CreateWorkspaceAsync("Cyberdyne", "cyberdyne", projectRoot);

        var result = await new McpConfigInstaller(store).InstallAsync("codex", null, subdir);
        Assert.Equal("cyberdyne", result.WorkspaceKey);
    }

    [Fact]
    public async Task InitCommand_CreatesWorkspaceWithLayeredLibraries()
    {
        using var temp = TestDataRoot.Create();
        var projectDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(projectDir);
        var sharedDir = Path.Combine(temp.Root, "wiki");
        Directory.CreateDirectory(sharedDir);

        var store = temp.CreateStore();
        var options = InitOptions.FromArguments(
            ["init", "--workspace-key", "demo-repo", "--shared-lib", $"work={sharedDir}", "--skills-lib", "none"],
            projectDir);

        var result = await InitCommand.RunAsync(projectDir, options, store);

        Assert.Equal("demo-repo", result.WorkspaceKey);
        Assert.True(result.CreatedWorkspace);

        var workspaceFile = Path.Combine(temp.Root, "workspaces", "demo-repo", "workspace.json");
        Assert.True(File.Exists(workspaceFile));

        var workspace = await store.GetWorkspaceAsync("demo-repo");
        Assert.NotNull(workspace);
        Assert.Equal(Path.GetFullPath(projectDir), Path.GetFullPath(workspace!.RootPath!));

        var libraries = workspace.Knowledge!.Libraries;
        Assert.Equal(2, libraries.Count);
        Assert.Equal("project", libraries[0].Key);
        Assert.Equal("/", libraries[0].Mount);
        Assert.Equal(Path.GetFullPath(projectDir), Path.GetFullPath(libraries[0].Path));
        Assert.Equal("work", libraries[1].Key);
        Assert.Equal("/work", libraries[1].Mount);
        Assert.Equal("shared", libraries[1].Visibility);
        Assert.Equal("readonly", libraries[1].Access);
        Assert.Equal(Path.GetFullPath(sharedDir), Path.GetFullPath(libraries[1].Path));
    }

    [Fact]
    public async Task InitCommand_ScaffoldsCyberdyneAndIsIdempotent()
    {
        using var temp = TestDataRoot.Create();
        var projectDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(projectDir);

        var store = temp.CreateStore();
        var options = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--skills-lib", "none"], projectDir);

        var first = await InitCommand.RunAsync(projectDir, options, store);
        Assert.True(first.CreatedWorkspace);

        var indexPath = Path.Combine(projectDir, ".cyberdyne", "index.md");
        var agentsDir = Path.Combine(projectDir, ".cyberdyne", "agents");
        var gitignorePath = Path.Combine(projectDir, ".gitignore");

        Assert.True(File.Exists(indexPath));
        Assert.True(Directory.Exists(agentsDir));
        Assert.True(File.Exists(gitignorePath));

        var dataLineCount = File.ReadAllLines(gitignorePath)
            .Count(line => line.Trim() == ".cyberdyne/data/");
        Assert.Equal(1, dataLineCount);

        var gitignore = await File.ReadAllTextAsync(gitignorePath);
        Assert.False(
            gitignore.Contains(".cyberdyne/\n") || gitignore.TrimEnd().EndsWith(".cyberdyne/", StringComparison.Ordinal),
            "init should not gitignore all of .cyberdyne/");

        // Idempotent: a second run must not throw, must reuse the workspace, and must not duplicate the gitignore line.
        var second = await InitCommand.RunAsync(projectDir, options, store);
        Assert.False(second.CreatedWorkspace);

        var dataLineCountAfter = File.ReadAllLines(gitignorePath)
            .Count(line => line.Trim() == ".cyberdyne/data/");
        Assert.Equal(1, dataLineCountAfter);

        var workspaces = await store.ListWorkspacesAsync();
        Assert.Single(workspaces);
    }

    [Fact]
    public async Task InitCommand_WritesBootstrapPointers()
    {
        using var temp = TestDataRoot.Create();
        var projectDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(projectDir);
        var store = temp.CreateStore();
        var options = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--skills-lib", "none"], projectDir);

        await InitCommand.RunAsync(projectDir, options, store);

        var agentsPath = Path.Combine(projectDir, "AGENTS.md");
        var claudePath = Path.Combine(projectDir, "CLAUDE.md");
        Assert.True(File.Exists(agentsPath));
        Assert.True(File.Exists(claudePath));
        Assert.Contains("workspace_index", await File.ReadAllTextAsync(agentsPath), StringComparison.Ordinal);
        Assert.Contains("@AGENTS.md", await File.ReadAllTextAsync(claudePath), StringComparison.Ordinal);
        Assert.Contains("\"cyberdyne\"", await File.ReadAllTextAsync(Path.Combine(projectDir, ".mcp.json")), StringComparison.Ordinal);

        // Bootstrap docs are not OKF concepts: they must not raise frontmatter/type diagnostics.
        var result = new KnowledgeMarkdownParser().ParseRootsWithDiagnostics(
            [new ResolvedKnowledgeRoot("workspace", projectDir, "repo", "/")]);
        Assert.DoesNotContain(
            result.Diagnostics,
            diagnostic =>
                (diagnostic.Code == "OKF_FRONTMATTER_MISSING" || diagnostic.Code == "OKF_TYPE_MISSING")
                && (diagnostic.RelativePath == "AGENTS.md" || diagnostic.RelativePath == "CLAUDE.md"));

        // The entry skill is served over MCP from the kb, so init writes no skill file.
        Assert.False(Directory.Exists(Path.Combine(projectDir, ".claude", "skills")));

        // Idempotent: an existing bootstrap file is left untouched.
        await File.WriteAllTextAsync(agentsPath, "custom agents");
        await InitCommand.RunAsync(projectDir, options, store);
        Assert.Equal("custom agents", await File.ReadAllTextAsync(agentsPath));
    }

    [Fact]
    public async Task InitCommand_MountsDefaultSkillsLibrary()
    {
        using var temp = TestDataRoot.Create();
        var projectDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(projectDir);
        var skillsDir = Path.Combine(temp.Root, "skills-home");
        var store = temp.CreateStore();
        var options = InitOptions.FromArguments(
            ["init", "--workspace-key", "demo-repo", "--skills-lib", skillsDir],
            projectDir);

        var result = await InitCommand.RunAsync(projectDir, options, store);

        var skills = result.Libraries.SingleOrDefault(library => library.Key == "skills");
        Assert.NotNull(skills);
        Assert.Equal("/skills", skills!.Mount);
        Assert.Equal("readonly", skills.Access);
        Assert.Equal(Path.GetFullPath(skillsDir), Path.GetFullPath(skills.Path));
        Assert.True(Directory.Exists(skillsDir));
    }

    [Fact]
    public void InitOptions_DefaultsDataRootToCentralAndSupportsLocalOverride()
    {
        var projectDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cyberdyne-init-test"));
        var centralDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cyberdyne-central-test"));

        var defaultOptions = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo"], projectDir);
        Assert.Equal(centralDir, defaultOptions.ResolveDataRoot(projectDir, () => centralDir));

        var localOptions = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--data-root", "local"], projectDir);
        Assert.Equal(Path.Combine(projectDir, ".cyberdyne", "data"), localOptions.ResolveDataRoot(projectDir, () => centralDir));

        var explicitOptions = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--data-root", centralDir], projectDir);
        Assert.Equal(centralDir, explicitOptions.ResolveDataRoot(projectDir, () => projectDir));
    }

    [Fact]
    public async Task InitCommand_DoesNotMountExternalSkillsByDefault()
    {
        using var temp = TestDataRoot.Create();
        var projectDir = Path.Combine(temp.Root, "repo");
        Directory.CreateDirectory(projectDir);
        var store = temp.CreateStore();
        var options = InitOptions.FromArguments(["init", "--workspace-key", "demo-repo"], projectDir);

        var result = await InitCommand.RunAsync(projectDir, options, store);

        Assert.DoesNotContain(result.Libraries, library => library.Key == "skills");
        Assert.Single(result.Libraries, library => library.Key == "project");
    }

    [Fact]
    public void WorkspaceOnboardingProfile_ParsesFrontMatter()
    {
        var profile = WorkspaceOnboardingProfile.Parse(
            """
            ---
            intro: Start with Cyberdyne.
            resources:
              - cyberdyne://workspace
              - cyberdyne://knowledge/todo
            ---
            Body guidance.
            """);

        Assert.Equal("Start with Cyberdyne.", profile.Intro);
        Assert.Equal(2, profile.Resources.Count);
        Assert.Contains("workspace_index", WorkspaceOnboardingProfile.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("Body guidance.", profile.ToAgentContext(), StringComparison.Ordinal);
    }

    [Fact]
    public void FrontMatter_ParsesScalarsListsAndBody()
    {
        var frontMatter = FrontMatter.Parse(
            """
            ---
            title: "Quoted Title"
            topics: [one, two]
            resources:
              - cyberdyne://workspace
              - 'cyberdyne://knowledge/todo'
            cyberdyne_query: |
              select *
              from documents
            ---
            Body line.
            """, out var body);

        Assert.Equal("Quoted Title", frontMatter.GetScalar("title"));
        Assert.Equal(2, frontMatter.GetList("topics").Count);
        Assert.Equal("two", frontMatter.GetList("topics")[1]);
        Assert.Equal("cyberdyne://knowledge/todo", frontMatter.GetList("resources")[1]);
        Assert.Equal("select *\nfrom documents", frontMatter.GetScalar("cyberdyne_query"));
        Assert.Equal("Body line.", body.Trim());
        Assert.True(frontMatter.Lines.Count >= 4);

        var none = FrontMatter.Parse("plain text", out var plainBody);
        Assert.Equal("plain text", plainBody);
        Assert.Null(none.GetScalar("title"));
    }

    [Fact]
    public void GitWorktreeResolver_FindsMainRepoRootAndBranch()
    {
        using var temp = TestDataRoot.Create();
        var mainRepo = Path.Combine(temp.Root, "main-repo");
        var mainGit = Path.Combine(mainRepo, ".git");
        var wtGitDir = Path.Combine(mainGit, "worktrees", "wt-auth");
        var wtPath = Path.Combine(temp.Root, "wt-auth");
        Directory.CreateDirectory(Path.Combine(mainGit, "refs", "heads"));
        Directory.CreateDirectory(wtGitDir);
        Directory.CreateDirectory(wtPath);

        File.WriteAllText(Path.Combine(mainGit, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(mainGit, "refs", "heads", "task-auth"), "abcdef1234567890\n");
        File.WriteAllText(Path.Combine(wtGitDir, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(wtGitDir, "HEAD"), "ref: refs/heads/task-auth\n");
        File.WriteAllText(Path.Combine(wtPath, ".git"), $"gitdir: {wtGitDir}\n");

        var resolved = GitWorktreeResolver.Resolve(wtPath);
        Assert.NotNull(resolved);
        Assert.True(resolved!.IsWorktree);
        Assert.Equal(Path.GetFullPath(mainRepo), resolved.MainRepoRoot);
        Assert.Equal("task-auth", resolved.Branch);
        Assert.Equal("abcdef1234567890", resolved.HeadSha);
    }

    [Fact]
    public async Task ClaudeDesktopConfig_AddsWorkspaceAndKeepsOtherSettings()
    {
        const string endpointUrl = "http://localhost:9003/workspaces/demo-repo/mcp";
        using var temp = TestDataRoot.Create();
        var path = Path.Combine(temp.Root, "claude_desktop_config.json");
        await File.WriteAllTextAsync(path, """{"mcpServers":{"other":{"command":"node"}},"preferences":{"theme":"dark"}}""");
        Assert.Null(await ClaudeDesktopConfig.FindServerAsync(path, endpointUrl));

        var name = await ClaudeDesktopConfig.AddServerAsync(path, "demo-repo", endpointUrl);

        Assert.Equal("cyberdyne-demo-repo", name);
        Assert.Equal(name, await ClaudeDesktopConfig.FindServerAsync(path, endpointUrl));
        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var servers = config.RootElement.GetProperty("mcpServers");
        Assert.Equal("node", servers.GetProperty("other").GetProperty("command").GetString());
        Assert.Equal("npx", servers.GetProperty(name).GetProperty("command").GetString());
        Assert.Equal("dark", config.RootElement.GetProperty("preferences").GetProperty("theme").GetString());
    }

    [Fact]
    public async Task ClaudeDesktopConfig_AddsServersToAConfigWithoutAny()
    {
        using var temp = TestDataRoot.Create();
        var path = Path.Combine(temp.Root, "claude_desktop_config.json");
        await File.WriteAllTextAsync(path, """{"preferences":{}}""");

        var name = await ClaudeDesktopConfig.AddServerAsync(path, "demo-repo", "http://localhost:9003/workspaces/demo-repo/mcp");

        Assert.Equal(name, await ClaudeDesktopConfig.FindServerAsync(path, "http://localhost:9003/workspaces/demo-repo/mcp"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"mcpServers\":[]}")]
    [InlineData("{ not json")]
    public async Task ClaudeDesktopConfig_LeavesAnUnexpectedFileAlone(string content)
    {
        using var temp = TestDataRoot.Create();
        var path = Path.Combine(temp.Root, "claude_desktop_config.json");
        await File.WriteAllTextAsync(path, content);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            ClaudeDesktopConfig.AddServerAsync(path, "demo-repo", "http://localhost:9003/workspaces/demo-repo/mcp"));

        Assert.Equal(content, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void ClaudeDesktopConfig_FindsTheNewestConfig()
    {
        using var temp = TestDataRoot.Create();
        var appData = Path.Combine(temp.Root, "roaming");
        var localAppData = Path.Combine(temp.Root, "local");
        Assert.Null(ClaudeDesktopConfig.Find(appData, localAppData));

        var classic = Path.Combine(appData, "Claude", "claude_desktop_config.json");
        var store = Path.Combine(localAppData, "Claude-Data", "claude_abc", "claude_desktop_config.json");
        foreach (var path in new[] { classic, store })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{}");
        }

        File.SetLastWriteTimeUtc(classic, DateTime.UtcNow.AddDays(-20));
        Assert.Equal(store, ClaudeDesktopConfig.Find(appData, localAppData));

        File.SetLastWriteTimeUtc(classic, DateTime.UtcNow.AddDays(1));
        Assert.Equal(classic, ClaudeDesktopConfig.Find(appData, localAppData));
    }

    [Fact]
    public void InitOptions_ClaudeDesktopIsOptIn()
    {
        Assert.False(InitOptions.FromArguments(["init", "--workspace-key", "demo-repo"], @"C:\repos\demo-repo").ClaudeDesktop);
        Assert.True(InitOptions.FromArguments(["init", "--workspace-key", "demo-repo", "--claude-desktop"], @"C:\repos\demo-repo").ClaudeDesktop);
    }
}
