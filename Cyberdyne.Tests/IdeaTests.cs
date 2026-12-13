using Cyberdyne.Knowledge;
using Xunit;

namespace Cyberdyne.Tests;

public sealed class IdeaTests
{
    [Fact]
    public void SplitCapture_UsesFirstNonEmptyLineAsTitle()
    {
        var (title, body) = IdeaMarkdown.SplitCapture("\n# Show stale docs \r\nOn the overview.\nSoon.");

        Assert.Equal("Show stale docs", title);
        Assert.Equal("On the overview.\nSoon.", body);
        Assert.Equal(("", ""), IdeaMarkdown.SplitCapture("  \n "));
    }

    [Theory]
    [InlineData("Show stale Knowledge!", "show-stale-knowledge")]
    [InlineData("  ??? ", "idea")]
    [InlineData("Tray hotkey: capture / CLI", "tray-hotkey-capture-cli")]
    public void Slug_IsLowercaseKebab(string title, string expected) =>
        Assert.Equal(expected, IdeaMarkdown.Slug(title));

    [Fact]
    public void SetScalar_ReplacesOrAddsInsideFrontMatterAndKeepsCrlf()
    {
        var doc = "---\r\ntype: idea\r\nstage: raw\r\n---\r\n# T\r\nstage: in body\r\n";

        var replaced = IdeaMarkdown.SetScalar(doc, "stage", "parked");
        Assert.Equal("---\r\ntype: idea\r\nstage: parked\r\n---\r\n# T\r\nstage: in body\r\n", replaced);

        var added = IdeaMarkdown.SetScalar(doc, "status", "active");
        Assert.Equal("---\r\ntype: idea\r\nstage: raw\r\nstatus: active\r\n---\r\n# T\r\nstage: in body\r\n", added);

        Assert.Null(IdeaMarkdown.SetScalar("# No front matter\n", "stage", "raw"));
    }

    [Theory]
    [InlineData("ideas/a.md", "", "ideas/a.md")]
    [InlineData("global/ideas/a.md", "global", "ideas/a.md")]
    [InlineData("/global/ideas/a.md", "global", "ideas/a.md")]
    public void LibraryRelativePath_StripsTheMount(string virtualPath, string mount, string expected) =>
        Assert.Equal(expected, IdeaService.LibraryRelativePath(virtualPath, mount));

    [Fact]
    public async Task Capture_WritesRawIdeaAndListsIt_WithUniquePaths()
    {
        using var temp = TestDataRoot.Create();
        var workspace = await temp.CreateWorkspaceAsync("Example", "example", temp.CreateKnowledgeRoot());
        var index = temp.CreateKnowledgeIndex();
        var ideas = new IdeaService(index, temp.CreateKnowledgeMutations(index));

        var first = await ideas.CaptureAsync(workspace, "Quick capture: tray \"hotkey\"\nFrom the spec.", "gary");
        var second = await ideas.CaptureAsync(workspace, "Quick capture: tray \"hotkey\"", "gary");

        Assert.True(first.Applied, first.Error);
        Assert.Equal("ideas/quick-capture-tray-hotkey.md", first.RelativePath);
        Assert.Equal("ideas/quick-capture-tray-hotkey-2.md", second.RelativePath);

        var listed = await ideas.ListAsync(workspace);
        Assert.Equal(2, listed.Count);
        var idea = Assert.Single(listed, i => i.RelativePath == first.RelativePath);
        Assert.Equal("Quick capture: tray 'hotkey'", idea.Title);
        Assert.Equal(IdeaStages.Raw, idea.Stage);
        Assert.Equal("human", idea.Source);
        Assert.Equal("gary", idea.CapturedBy);
        Assert.False(idea.FromAgent);

        var empty = await ideas.CaptureAsync(workspace, "   ", "gary");
        Assert.False(empty.Applied);
    }

    [Fact]
    public async Task SetStage_MovesTheIdeaAndArchivesClosedStages()
    {
        using var temp = TestDataRoot.Create();
        var root = temp.CreateKnowledgeRoot();
        var workspace = await temp.CreateWorkspaceAsync("Example", "example", root);
        var index = temp.CreateKnowledgeIndex();
        var ideas = new IdeaService(index, temp.CreateKnowledgeMutations(index));
        var captured = await ideas.CaptureAsync(workspace, "Drop me", "gary");
        var idea = Assert.Single(await ideas.ListAsync(workspace));

        var parked = await ideas.SetStageAsync(workspace, idea, IdeaStages.Parked);
        Assert.True(parked.Applied, parked.Error);
        Assert.Equal(IdeaStages.Parked, Assert.Single(await ideas.ListAsync(workspace)).Stage);

        var dropped = await ideas.SetStageAsync(workspace, idea, IdeaStages.Dropped);
        Assert.True(dropped.Applied, dropped.Error);
        var text = await File.ReadAllTextAsync(Path.Combine(root, captured.RelativePath!));
        Assert.Contains("stage: dropped", text, StringComparison.Ordinal);
        Assert.Contains("status: archived", text, StringComparison.Ordinal);

        var unknown = await ideas.SetStageAsync(workspace, idea, "someday");
        Assert.False(unknown.Applied);
    }

    [Fact]
    public void Validate_RefusesAnUnknownIdeaStage()
    {
        using var temp = TestDataRoot.Create();
        var index = temp.CreateKnowledgeIndex();

        var bad = index.ValidateMarkdown("---\ntype: idea\ntitle: X\nstage: someday\n---\n# X\n", "ideas/x");
        var good = index.ValidateMarkdown("---\ntype: idea\ntitle: X\nstage: choosing\n---\n# X\n", "ideas/x");
        var otherType = index.ValidateMarkdown("---\ntype: wiki\ntitle: X\nstage: someday\n---\n# X\n", "wiki/x");

        Assert.Contains(bad.Diagnostics, d => d.Code == "IDEA_STAGE_INVALID" && d.Severity == "error");
        Assert.DoesNotContain(good.Diagnostics, d => d.Code == "IDEA_STAGE_INVALID");
        Assert.DoesNotContain(otherType.Diagnostics, d => d.Code == "IDEA_STAGE_INVALID");
    }
}
