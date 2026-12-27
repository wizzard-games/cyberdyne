using Cyberdyne.Knowledge;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Cyberdyne.Tests;

/// <summary>Decision 0003: a workspace skill overrides a Global one with the same name.</summary>
public sealed class SkillOverrideTests
{
    [Theory]
    [InlineData("title: Reviewer", "title: Reviewer")]
    [InlineData("title: AAA first by title", "title: ZZZ last by title")]
    [InlineData("title: ZZZ last by title", "title: AAA first by title")]
    [InlineData("id: skills.reviewer", "id: skills.reviewer")]
    public async Task WorkspaceSkill_WinsOverAGlobalOneWithTheSameName(string globalField, string workspaceField)
    {
        using var temp = TestDataRoot.Create();
        var root = temp.CreateKnowledgeRoot();
        // The folder names differ too: the skill's name decides, not its path or title.
        WriteSkill(Path.Combine(temp.Root, "global"), "a-reviewer", "reviewer", "From global.", globalField);
        WriteSkill(root, "z-reviewer", "reviewer", "From the workspace.", workspaceField);
        var workspace = await temp.CreateStore().CreateWorkspaceAsync("Example Project", "example-project", root);
        var service = new WorkspaceSkillsService(temp.CreateKnowledgeIndex());

        var served = Assert.Single(await service.LoadPackagesAsync(workspace), p => p.Skill.ProtocolSkill?.Name == "reviewer");
        Assert.Equal("From the workspace.", served.Skill.ProtocolSkill?.Description);

        // The UI lists the one skill that is served, by the name and URI it is served under.
        var listed = Assert.Single(await service.ListSkillSummariesAsync(workspace));
        Assert.Equal("reviewer", listed.Name);
        Assert.Equal("From the workspace.", listed.Description);
        Assert.Equal(served.Skill.ProtocolSkill?.Uri, listed.SkillUri);
        Assert.NotEqual(WorkspaceKnowledgeRoots.GlobalRootKey, listed.LibraryKey);
    }

    [Fact]
    public async Task GlobalKbMountedFirstUnderItsOwnKey_StillLosesToTheWorkspace()
    {
        using var temp = TestDataRoot.Create();
        var root = temp.CreateKnowledgeRoot();
        var global = Path.Combine(temp.Root, "global");
        WriteSkill(global, "reviewer", "reviewer", "From global.");
        WriteSkill(root, "reviewer", "reviewer", "From the workspace.");
        var workspace = await temp.CreateStore().CreateWorkspaceAsync("Example Project", "example-project", root, new WorkspaceKnowledgeConfig {
            Libraries = [new WorkspaceKnowledgeLibrary("shared", global), new WorkspaceKnowledgeLibrary("kb", root)] });
        var service = new WorkspaceSkillsService(temp.CreateKnowledgeIndex());

        var served = Assert.Single(await service.LoadPackagesAsync(workspace), p => p.Skill.ProtocolSkill?.Name == "reviewer");
        Assert.Equal("From the workspace.", served.Skill.ProtocolSkill?.Description);
        Assert.Equal("kb", Assert.Single(await service.ListSkillSummariesAsync(workspace)).LibraryKey);
    }

    internal static void WriteSkill(string kbRoot, string folder, string name, string description, string? field = null)
    {
        var directory = Path.Combine(kbRoot, "skills", folder);
        Directory.CreateDirectory(directory);
        string[] lines = ["---", $"name: {name}", $"description: {description}", .. field is null ? Array.Empty<string>() : [field], "---", $"# {name}", "", description, ""];
        File.WriteAllText(Path.Combine(directory, "SKILL.md"), string.Join('\n', lines));
    }
}
