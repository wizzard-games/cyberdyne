using Cyberdyne.Components.Workspace;
using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Xunit;

namespace Cyberdyne.Tests;

public class WorkspaceExplorerTests
{
    private static EditorFile FileTab(string id) => new(new KnowledgeDocumentContentView(
        new KnowledgeDocumentDetail(id,"kb",id+".md","wiki",id,null,"hash",DateTimeOffset.UtcNow,[],[],"hello"),
        "hello","",[]));

    [Fact]
    public void BrowsingReusesThePreviewAndRetainsPinnedFilesAndDrafts()
    {
        var session = new ExplorerSession(new WorkspaceRecord("one","One",null,default,default));
        var draft = FileTab("wiki/draft");
        session.Open(draft);
        draft.Text = "updated";
        session.Open(FileTab("other"));
        Assert.Equal(["other"],session.Tabs);
        Assert.Equal("updated",session.Files[draft.Id].Text);
        session.Pin("other");
        session.Open(draft);
        session.Open(FileTab("third"));
        Assert.Equal(["other","third"],session.Tabs);
        session.Pin("other");
        Assert.Equal(["other"],session.Tabs);
        session.Close("other");
        Assert.Null(session.Active);
        Assert.True(session.Dirty);
    }

    [Fact]
    public void FolderDefaultsAreLocalAndCaseInsensitive()
    {
        static KnowledgeDocumentSummary Doc(string path)=>new(path,"kb",path,"wiki",null,null);
        var docs = new[]{Doc("wiki/deep/README.md"),Doc("wiki/b.md"),Doc("wiki/a.md"),Doc("wiki/Index.md"),Doc("wiki/Readme.md")};
        Assert.Equal(docs[4],ExplorerSession.Landing(docs,"kb/wiki"));
        Assert.Equal(docs[3],ExplorerSession.Landing(docs.Take(4),"kb/wiki"));
        Assert.Equal(docs[2],ExplorerSession.Landing(docs.Take(3),"kb/wiki"));
        Assert.Null(ExplorerSession.Landing(docs,"kb/wik"));
    }

    [Fact]
    public async Task EachDocumentIsInOneEditorAndKnowledgeStartsAtTheWiki()
    {
        using var temp=TestDataRoot.Create();
        var wikiRoot=Path.Combine(temp.Root,"kb");
        var plainRoot=Path.Combine(temp.Root,"notes");
        foreach (var file in new[]{"kb/wiki/guide.md","kb/.cyberdyne/PLAN.md","kb/.cyberdyne/skills/ship/SKILL.md","kb/ideas/one.md","notes/a.md","notes/.cyberdyne/index.md"})
        {
            var path=Path.Combine(temp.Root,file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path,"# "+file);
        }
        var workspace=await temp.CreateWorkspaceAsync(key:"example",knowledge:new WorkspaceKnowledgeConfig
        {
            Libraries=[new("kb",wikiRoot),new("notes",plainRoot,"/notes")]
        });
        var index=await temp.CreateKnowledgeIndex().RebuildWorkspaceAsync(workspace);
        var knowledge=new ExplorerSession(workspace){Index=index};
        var files=new ExplorerSession(workspace,files:true){Index=index};

        Assert.Equal(["kb/wiki/guide.md","notes/a.md"],knowledge.Documents.Select(ExplorerSession.PathOf).Order());
        Assert.Equal(["kb/.cyberdyne/PLAN.md","kb/.cyberdyne/skills/ship/SKILL.md","kb/ideas/one.md","notes/.cyberdyne/index.md"],
            files.Documents.Select(ExplorerSession.PathOf).Order(StringComparer.Ordinal));
        Assert.Equal(index.DocumentCount,knowledge.AllDocuments.Count);
        Assert.Equal("wiki/",knowledge.RootFolder("kb"));
        Assert.Equal("",knowledge.RootFolder("notes"));
        Assert.Equal("",files.RootFolder("kb"));
    }

    [Fact]
    public async Task EditorDoesNotClobberExternalEditsOrExistingPaths()
    {
        using var temp=TestDataRoot.Create();
        var root=temp.CreateKnowledgeRoot();
        var workspace=await temp.CreateStore().CreateWorkspaceAsync("Example","example",root);
        var service=temp.CreateKnowledgeMutations(temp.CreateKnowledgeIndex());
        const string text="---\ntype: wiki\ntitle: Example\nstatus: active\n---\n# Example\n";
        var created=await service.WriteAsync(workspace,"workspace","file.md",text,createOnly:true);
        Assert.True(created.Applied,created.Error);
        var saved=await service.WriteAsync(workspace,"workspace","file.md",text+"changed",expectedHash:created.ContentHash);
        Assert.True(saved.Applied,saved.Error);
        Assert.False((await service.WriteAsync(workspace,"workspace","file.md",text,expectedHash:created.ContentHash)).Applied);
        await Assert.ThrowsAsync<IOException>(()=>service.WriteAsync(workspace,"workspace","file.md",text,createOnly:true));
        Assert.Equal(text+"changed",await File.ReadAllTextAsync(Path.Combine(root,"file.md")));
    }
}
