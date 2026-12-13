using Cyberdyne.Storage;

namespace Cyberdyne.Knowledge;

public sealed record IdeaCard(
    string ConceptId,
    string LibraryKey,
    string RelativePath,
    string Title,
    string Stage,
    string Source,
    string CapturedBy,
    string CapturedOn,
    string Description,
    IReadOnlyList<string> Tags)
{
    public bool FromAgent => string.Equals(Source, "agent", StringComparison.OrdinalIgnoreCase);
}

public sealed record IdeaWriteResult(bool Applied, string? RelativePath = null, string? Error = null);

/// <summary>
/// Lists, captures and moves Ideas: <c>type: idea</c> docs under <c>ideas/</c> in the workspace's own
/// read-write library. See <c>wiki/specs/idea-flow.md</c>.
/// </summary>
public sealed class IdeaService(KnowledgeIndexService index, KnowledgeMutationService mutations)
{
    public const string Folder = "ideas";

    private const string ListQuery = """
        select
          c.concept as concept, c.library as library, c.path as path,
          coalesce(c.title, c.path) as title,
          coalesce(c.description, '') as description,
          coalesce(st.value, 'raw') as stage,
          coalesce(src.value, 'human') as source,
          coalesce(cb.value, '') as captured_by,
          coalesce(co.value, substr(c.modified, 1, 10)) as captured_on,
          coalesce((select group_concat(t.tag, ',') from tags t where t.concept = c.concept), '') as tags
        from concepts c
        left join properties st on st.concept = c.concept and st.name = 'stage'
        left join properties src on src.concept = c.concept and src.name = 'source'
        left join properties cb on cb.concept = c.concept and cb.name = 'captured_by'
        left join properties co on co.concept = c.concept and co.name = 'captured_on'
        where c.type = 'idea'
        order by captured_on desc, title
        """;

    public async Task<IReadOnlyList<IdeaCard>> ListAsync(WorkspaceRecord workspace, CancellationToken cancellationToken = default)
    {
        var summary = await index.RebuildWorkspaceAsync(workspace, cancellationToken);
        if (summary.State != "indexed" || string.IsNullOrWhiteSpace(summary.IndexPath))
        {
            return [];
        }

        var mounts = WorkspaceKnowledgeRoots.Resolve(workspace, index.GlobalKbRoot)
            .ToDictionary(root => root.LibraryKey, root => root.MountPath.Trim('/'), StringComparer.OrdinalIgnoreCase);
        var rows = await index.ExecuteReadOnlyQueryAsync(summary.IndexPath, ListQuery, 2000, TimeSpan.FromSeconds(5), cancellationToken);
        return rows.Select(row => new IdeaCard(
                row["concept"],
                row["library"],
                LibraryRelativePath(row["path"], mounts.GetValueOrDefault(row["library"], "")),
                row["title"],
                IdeaStages.IsValid(row["stage"]) ? row["stage"] : IdeaStages.Raw,
                row["source"],
                row["captured_by"],
                row["captured_on"],
                row["description"],
                row["tags"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            .ToList();
    }

    /// <summary>The index holds the virtual path, mount included. Writes need the path inside the library.</summary>
    public static string LibraryRelativePath(string virtualPath, string mount)
    {
        var path = virtualPath.TrimStart('/');
        return mount.Length > 0 && path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase)
            ? path[(mount.Length + 1)..]
            : path;
    }

    /// <summary>Writes a <c>raw</c> Idea from free text: the first line is the title, the rest is the body.</summary>
    public async Task<IdeaWriteResult> CaptureAsync(
        WorkspaceRecord workspace,
        string text,
        string capturedBy,
        CancellationToken cancellationToken = default)
    {
        var (title, body) = IdeaMarkdown.SplitCapture(text);
        if (title.Length == 0)
        {
            return new(false, Error: "Type an idea first.");
        }

        var library = WorkspaceKnowledgeRoots.Resolve(workspace)
            .FirstOrDefault(root => string.Equals(root.Access, "readwrite", StringComparison.OrdinalIgnoreCase));
        if (library is null)
        {
            return new(false, Error: "This workspace has no read-write Knowledge library for Ideas.");
        }

        var markdown = IdeaMarkdown.NewIdea(title, body, "human", capturedBy, DateOnly.FromDateTime(DateTime.Now));
        var slug = IdeaMarkdown.Slug(title);
        for (var attempt = 1; attempt <= 50; attempt++)
        {
            var path = $"{Folder}/{(attempt == 1 ? slug : $"{slug}-{attempt}")}.md";
            if (!mutations.TryResolveWritableTarget(workspace, library.LibraryKey, path, out var target, out var error))
            {
                return new(false, Error: error);
            }

            if (File.Exists(target!.FullPath))
            {
                continue;
            }

            var result = await mutations.WriteAsync(workspace, library.LibraryKey, path, markdown, cancellationToken, createOnly: true);
            return new(result.Applied, result.RelativePath, result.Error);
        }

        return new(false, Error: $"Too many Ideas named '{slug}'.");
    }

    /// <summary>Moves an Idea to a stage, and sets OKF <c>status</c> to follow it.</summary>
    public async Task<IdeaWriteResult> SetStageAsync(
        WorkspaceRecord workspace,
        IdeaCard idea,
        string stage,
        CancellationToken cancellationToken = default)
    {
        if (!IdeaStages.IsValid(stage))
        {
            return new(false, Error: $"Unknown stage '{stage}'.");
        }

        if (!mutations.TryResolveWritableTarget(workspace, idea.LibraryKey, idea.RelativePath, out var target, out var error))
        {
            return new(false, Error: error);
        }

        if (!File.Exists(target!.FullPath))
        {
            return new(false, Error: "The Idea file is gone. Refresh the board.");
        }

        var original = await File.ReadAllTextAsync(target.FullPath, cancellationToken);
        var updated = IdeaMarkdown.SetScalar(original, "stage", stage) is { } staged
            ? IdeaMarkdown.SetScalar(staged, "status", IdeaStages.StatusFor(stage))
            : null;
        if (updated is null)
        {
            return new(false, Error: "The Idea has no front matter to update.");
        }

        var result = await mutations.WriteAsync(
            workspace, idea.LibraryKey, idea.RelativePath, updated, cancellationToken,
            expectedHash: KnowledgeHasher.HashText(original));
        return new(result.Applied, result.RelativePath, result.Error);
    }
}
