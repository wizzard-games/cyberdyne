using System.Text.RegularExpressions;

namespace Cyberdyne.Knowledge;

/// <summary>
/// Pure builder that turns the indexed Knowledge documents into a tag tree.
///
/// Tags are identified by a slug key. A <c>type: tag</c> document defines a tag's label,
/// description, parent (<c>cyberdyne_parent</c>, with <c>parent</c>/<c>parent-tag</c> aliases)
/// and manual sort weight (<c>cyberdyne_order</c>, alias <c>order</c>). Ordinary documents
/// carry tags through their merged <c>tags</c>/<c>topics</c> front matter. A tag that is
/// referenced by an item but has no backing document is a default tag: a root-level node
/// labelled with the referenced name.
/// </summary>
public static partial class KnowledgeTagGraph
{
    private const string TagKind = "tag";

    public static KnowledgeTagModel Build(IReadOnlyList<KnowledgeDocument> documents, KnowledgeTagSort sort)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var builders = new Dictionary<string, TagBuilder>(StringComparer.OrdinalIgnoreCase);

        // 1. Tag documents define the vocabulary, hierarchy and display metadata.
        foreach (var document in documents.Where(IsTagDocument))
        {
            var key = Slug(FirstNonEmpty(
                Metadata(document, "cyberdyne_tag"),
                Metadata(document, "tag"),
                document.Title,
                LeafSegment(document.ConceptId),
                LeafSegment(document.Id)));
            if (key.Length == 0 || builders.ContainsKey(key))
            {
                continue;
            }

            builders[key] = new TagBuilder(key)
            {
                Label = FirstNonEmpty(document.Title, key) ?? key,
                DocumentId = document.Id,
                Description = NullIfBlank(Metadata(document, "description")),
                ParentKey = SlugOrNull(FirstNonEmpty(
                    Metadata(document, "cyberdyne_parent"),
                    Metadata(document, "parent"),
                    Metadata(document, "parent-tag"),
                    Metadata(document, "parent_tag"))),
                Order = ParseOrder(FirstNonEmpty(
                    Metadata(document, "cyberdyne_order"),
                    Metadata(document, "order"))),
                HasDocument = true
            };
        }

        // 2. Item references build membership and surface any undocumented (default) tags.
        var taggedDocumentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            if (document.Tags.Count == 0)
            {
                continue;
            }

            var perDocument = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in document.Tags)
            {
                var key = Slug(raw);
                if (key.Length == 0 || !perDocument.Add(key))
                {
                    continue;
                }

                if (!builders.TryGetValue(key, out var builder))
                {
                    builder = new TagBuilder(key) { Label = raw.Trim() };
                    builders[key] = builder;
                }

                builder.Items.Add(new KnowledgeTagItem(
                    document.Id,
                    FirstNonEmpty(document.Title, LeafSegment(document.RelativePath), document.Id) ?? document.Id,
                    document.RelativePath,
                    document.Kind));
                taggedDocumentIds.Add(document.Id);
            }
        }

        var tags = builders.Values.ToDictionary(builder => builder.Key, builder => builder.ToTag(), StringComparer.OrdinalIgnoreCase);

        // 3. Resolve parent edges into a forest. A parent edge counts only when it resolves to a
        //    different, known tag; everything else (null, self, dangling) is a root candidate.
        var childKeysByParent = tags.Values
            .Where(tag => tag.ParentKey is not null
                && !string.Equals(tag.ParentKey, tag.Key, StringComparison.OrdinalIgnoreCase)
                && tags.ContainsKey(tag.ParentKey))
            .GroupBy(tag => tag.ParentKey!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(tag => tag.Key).ToList(), StringComparer.OrdinalIgnoreCase);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootBuilders = new List<NodeBuilder>();

        NodeBuilder BuildNode(string key, int depth)
        {
            visited.Add(key);
            var node = new NodeBuilder(tags[key], depth);
            if (childKeysByParent.TryGetValue(key, out var childKeys))
            {
                foreach (var childKey in childKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    if (visited.Contains(childKey))
                    {
                        continue; // cycle guard: never re-enter a tag already on/under the tree
                    }

                    node.Children.Add(BuildNode(childKey, depth + 1));
                }
            }

            return node;
        }

        bool IsRoot(KnowledgeTag tag) =>
            tag.ParentKey is null
            || string.Equals(tag.ParentKey, tag.Key, StringComparison.OrdinalIgnoreCase)
            || !tags.ContainsKey(tag.ParentKey);

        foreach (var tag in tags.Values.Where(IsRoot).OrderBy(tag => tag.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!visited.Contains(tag.Key))
            {
                rootBuilders.Add(BuildNode(tag.Key, 0));
            }
        }

        // Any tag left unvisited is part of a pure cycle; promote it to a root and break the cycle.
        foreach (var tag in tags.Values.OrderBy(tag => tag.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!visited.Contains(tag.Key))
            {
                rootBuilders.Add(BuildNode(tag.Key, 0));
            }
        }

        foreach (var root in rootBuilders)
        {
            CollectSubtree(root);
        }

        var roots = SortNodes(rootBuilders.Select(builder => ToNode(builder, sort)).ToList(), sort);
        var documented = tags.Values.Count(tag => tag.HasDocument);

        return new KnowledgeTagModel(
            roots,
            tags.Count,
            taggedDocumentIds.Count,
            documented,
            tags.Count - documented,
            sort);
    }

    private static void CollectSubtree(NodeBuilder node)
    {
        foreach (var item in node.Tag.Items)
        {
            node.SubtreeDocumentIds.Add(item.DocumentId);
        }

        foreach (var child in node.Children)
        {
            CollectSubtree(child);
            foreach (var id in child.SubtreeDocumentIds)
            {
                node.SubtreeDocumentIds.Add(id);
            }
        }
    }

    private static KnowledgeTagNode ToNode(NodeBuilder node, KnowledgeTagSort sort)
    {
        var children = SortNodes(node.Children.Select(child => ToNode(child, sort)).ToList(), sort);
        return new KnowledgeTagNode(node.Tag, node.Depth, node.SubtreeDocumentIds.Count, children);
    }

    private static IReadOnlyList<KnowledgeTagNode> SortNodes(List<KnowledgeTagNode> nodes, KnowledgeTagSort sort)
    {
        return sort switch
        {
            KnowledgeTagSort.Count => nodes
                .OrderByDescending(node => node.TotalItemCount)
                .ThenBy(node => node.Tag.Label, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            KnowledgeTagSort.Order => nodes
                .OrderBy(node => node.Tag.Order ?? int.MaxValue)
                .ThenBy(node => node.Tag.Label, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            _ => nodes
                .OrderBy(node => node.Tag.Label, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
    }

    public static IReadOnlyList<KnowledgeTagNode> FlattenNodes(IReadOnlyList<KnowledgeTagNode> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var flattened = new List<KnowledgeTagNode>();
        void Walk(IReadOnlyList<KnowledgeTagNode> current)
        {
            foreach (var node in current)
            {
                flattened.Add(node);
                if (node.Children.Count > 0)
                {
                    Walk(node.Children);
                }
            }
        }

        Walk(roots);
        return flattened;
    }

    public static KnowledgeTagSort ParseSort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "count" => KnowledgeTagSort.Count,
        "order" => KnowledgeTagSort.Order,
        _ => KnowledgeTagSort.Name
    };

    private static bool IsTagDocument(KnowledgeDocument document) =>
        string.Equals(document.Kind, TagKind, StringComparison.OrdinalIgnoreCase);

    private static string? Metadata(KnowledgeDocument document, string key) =>
        document.Metadata.TryGetValue(key, out var value) ? value : null;

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? ParseOrder(string? value) =>
        int.TryParse(value, out var order) ? order : null;

    private static string? LeafSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : parts[^1];
    }

    public static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return SlugInvalidRegex().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
    }

    private static string? SlugOrNull(string? value)
    {
        var slug = Slug(value);
        return slug.Length == 0 ? null : slug;
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex SlugInvalidRegex();

    private sealed class TagBuilder(string key)
    {
        public string Key { get; } = key;
        public string Label { get; set; } = key;
        public string? DocumentId { get; set; }
        public string? Description { get; set; }
        public string? ParentKey { get; set; }
        public int? Order { get; set; }
        public bool HasDocument { get; set; }
        public List<KnowledgeTagItem> Items { get; } = [];

        public KnowledgeTag ToTag() => new(
            Key,
            Label,
            DocumentId,
            Description,
            ParentKey,
            Order,
            HasDocument,
            Items
                .GroupBy(item => item.DocumentId, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    private sealed class NodeBuilder(KnowledgeTag tag, int depth)
    {
        public KnowledgeTag Tag { get; } = tag;
        public int Depth { get; } = depth;
        public List<NodeBuilder> Children { get; } = [];
        public HashSet<string> SubtreeDocumentIds { get; } = new(StringComparer.Ordinal);
    }
}
