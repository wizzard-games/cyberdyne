using Cyberdyne.Knowledge;
using Cyberdyne.Storage;
using Cyberdyne.Workspaces;

namespace Cyberdyne.Components.Workspace;

public sealed class EditorFile(KnowledgeDocumentContentView view)
{
    public KnowledgeDocumentContentView View { get; } = view;
    public string Id => View.Detail.Id;
    public string Text { get; set; } = view.Markdown;
    public bool Dirty => Text != View.Markdown;
    public string Mode { get; set; } = "Preview";
    public string Label
    {
        get
        {
            var file = Path.GetFileName(View.Detail.RelativePath);
            return file.ToLowerInvariant() is "readme.md" or "index.md" ? View.Detail.RelativePath : file;
        }
    }
}

/// <param name="workspace">The workspace whose documents the editor shows.</param>
/// <param name="files">True for the Files editor, false for the Knowledge editor. See <see cref="DocumentEditors"/>.</param>
public sealed class ExplorerSession(WorkspaceRecord workspace, bool files = false)
{
    private KnowledgeIndexSummary? index;
    private IReadOnlySet<string> wikiLibraries = new HashSet<string>();

    public WorkspaceRecord Workspace { get; } = workspace;
    public bool IsFiles { get; } = files;
    public string Tab => IsFiles ? "files" : "documents";
    public KnowledgeIndexSummary? Index
    {
        get => index;
        set
        {
            index = value;
            wikiLibraries = DocumentEditors.WikiLibraries(AllDocuments);
            Documents = AllDocuments.Where(d => Owns(d.RootKey, d.RelativePath)).ToArray();
        }
    }
    /// <summary>The documents of both editors, to resolve links that cross between them.</summary>
    public IReadOnlyList<KnowledgeDocumentSummary> AllDocuments => index?.Documents ?? [];
    public IReadOnlyList<KnowledgeDocumentSummary> Documents { get; private set; } = [];
    public HashSet<string> Expanded { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Search { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Recent { get; set; } = true;
    public bool Details { get; set; } = true;
    public List<string> Pins { get; } = [];
    public string? Preview { get; private set; }
    public EditorFile? Active { get; private set; }
    public Dictionary<string, EditorFile> Files { get; } = [];
    public IEnumerable<string> Tabs => Preview is null ? Pins : Pins.Append(Preview);
    public bool Dirty => Files.Values.Any(f => f.Dirty);

    public bool Owns(string rootKey, string relativePath) =>
        DocumentEditors.IsKnowledge(rootKey, relativePath, wikiLibraries) != IsFiles;

    /// <summary>The folder that this editor shows as the root of a library: <c>wiki/</c> in Knowledge, else none.</summary>
    public string RootFolder(string rootKey) =>
        !IsFiles && wikiLibraries.Contains(rootKey) ? DocumentEditors.WikiFolder : "";

    public static KnowledgeDocumentSummary? Landing(IEnumerable<KnowledgeDocumentSummary> documents, string folder)
    {
        var prefix = folder.TrimEnd('/') + "/";
        return documents.Where(d => PathOf(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => PathOf(d)[prefix.Length..].Count(c => c == '/'))
            .ThenBy(d => Path.GetFileName(d.RelativePath).ToLowerInvariant() switch
            {
                "readme.md" => 0, "index.md" => 1, _ => 2
            })
            .ThenBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    public static string PathOf(KnowledgeDocumentSummary doc) => $"{doc.RootKey}/{doc.RelativePath}".Replace('\\','/');

    public void Open(EditorFile file)
    {
        if (!Pins.Contains(file.Id))
        {
            if (Preview is { } old && old != file.Id && !Files[old].Dirty) Files.Remove(old);
            Preview = file.Id;
        }
        Active = Files[file.Id] = file;
        var detail = file.View.Detail;
        var path = $"{detail.RootKey}/{detail.RelativePath}".Replace('\\','/');
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            Expanded.Add(path[..i]);
    }

    public void Pin(string id)
    {
        if (Pins.Remove(id)) Open(Files[id]);
        else
        {
            Pins.Add(id);
            Preview = null;
        }
    }

    public void Close(string id)
    {
        Pins.Remove(id);
        if (Preview == id) Preview = null;
        Files.Remove(id);
        if (Active?.Id == id) Active = Tabs.LastOrDefault() is { } next ? Files[next] : null;
    }
}
