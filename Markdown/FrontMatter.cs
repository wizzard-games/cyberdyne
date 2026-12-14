using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Cyberdyne.Markdown;

public sealed class FrontMatter
{
    private readonly Dictionary<string, string> _scalars;
    private readonly Dictionary<string, List<string>> _lists;

    private FrontMatter(
        Dictionary<string, string> scalars,
        Dictionary<string, List<string>> lists,
        IReadOnlyList<string> lines,
        bool hasBlock,
        bool isTerminated,
        IReadOnlyList<string> invalidLines,
        IReadOnlyList<string> duplicateKeys)
    {
        _scalars = scalars;
        _lists = lists;
        Lines = lines;
        HasBlock = hasBlock;
        IsTerminated = isTerminated;
        InvalidLines = invalidLines;
        DuplicateKeys = duplicateKeys;
    }

    public IReadOnlyList<string> Lines { get; }

    public bool HasBlock { get; }

    public bool IsTerminated { get; }

    public IReadOnlyList<string> InvalidLines { get; }

    public IReadOnlyList<string> DuplicateKeys { get; }

    public IReadOnlyDictionary<string, string> Scalars => _scalars;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Lists =>
        _lists.ToDictionary(item => item.Key, item => (IReadOnlyList<string>)item.Value, StringComparer.OrdinalIgnoreCase);

    public string? GetScalar(string key) =>
        _scalars.TryGetValue(key, out var value) ? value : null;

    public IReadOnlyList<string> GetList(string key) =>
        _lists.TryGetValue(key, out var values) ? values : [];

    public static FrontMatter Parse(string text, out string body)
    {
        body = text;
        var scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var lines = SplitLines(text);

        if (lines.Length == 0 || lines[0].TrimStart('\uFEFF').Trim() != "---")
        {
            return new FrontMatter(scalars, lists, [], hasBlock: false, isTerminated: false, [], []);
        }

        var end = Array.FindIndex(lines, 1, line =>
        {
            var trimmed = line.Trim();
            return trimmed is "---" or "...";
        });
        if (end < 0)
        {
            return new FrontMatter(scalars, lists, [], hasBlock: true, isTerminated: false, [], []);
        }

        var frontMatterLines = lines.Skip(1).Take(end - 1).ToArray();
        body = string.Join('\n', lines.Skip(end + 1));

        var invalidLines = new List<string>();
        var duplicateKeys = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var yamlText = string.Join('\n', frontMatterLines);

        if (!string.IsNullOrWhiteSpace(yamlText))
        {
            ParseYaml(yamlText, frontMatterLines, scalars, lists, seenKeys, duplicateKeys, invalidLines);
        }

        return new FrontMatter(
            scalars,
            lists,
            frontMatterLines,
            hasBlock: true,
            isTerminated: true,
            invalidLines,
            duplicateKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static void ParseYaml(
        string yamlText,
        string[] frontMatterLines,
        Dictionary<string, string> scalars,
        Dictionary<string, List<string>> lists,
        HashSet<string> seenKeys,
        List<string> duplicateKeys,
        List<string> invalidLines)
    {
        try
        {
            var parser = new Parser(new StringReader(yamlText));
            parser.Consume<StreamStart>();
            if (!parser.TryConsume<DocumentStart>(out _))
            {
                return;
            }

            if (parser.Accept<DocumentEnd>(out _) || parser.Accept<StreamEnd>(out _))
            {
                return;
            }

            if (!parser.TryConsume<MappingStart>(out _))
            {
                var firstContentLine = frontMatterLines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#'))
                    ?? yamlText;
                invalidLines.Add(firstContentLine);
                return;
            }

            while (!parser.TryConsume<MappingEnd>(out _))
            {
                if (!parser.TryConsume<Scalar>(out var keyEvent))
                {
                    SkipNode(parser);
                    SkipNode(parser);
                    continue;
                }

                var key = keyEvent.Value.Trim();
                if (key.Length > 0 && !seenKeys.Add(key))
                {
                    duplicateKeys.Add(key);
                }

                if (parser.TryConsume<Scalar>(out var scalarValue))
                {
                    if (key.Length > 0 && !(scalarValue.IsPlainImplicit && scalarValue.Value.Length == 0))
                    {
                        scalars[key] = scalarValue.Value.TrimEnd('\n');
                    }
                }
                else if (parser.TryConsume<SequenceStart>(out _))
                {
                    var items = new List<string>();
                    while (!parser.TryConsume<SequenceEnd>(out _))
                    {
                        if (parser.TryConsume<Scalar>(out var itemScalar))
                        {
                            items.Add(itemScalar.Value);
                        }
                        else
                        {
                            SkipNode(parser);
                        }
                    }

                    if (key.Length > 0)
                    {
                        lists[key] = items;
                    }
                }
                else
                {
                    // Nested mappings or aliases from external tools (Obsidian, Hugo, Jekyll, etc.)
                    // are valid YAML and should not break indexing or saving.
                    SkipNode(parser);
                }
            }
        }
        catch (YamlException exception)
        {
            var lineIndex = (int)exception.Start.Line - 1;
            var offendingLine = lineIndex >= 0 && lineIndex < frontMatterLines.Length
                ? frontMatterLines[lineIndex]
                : exception.Message;
            invalidLines.Add(offendingLine);
        }
    }

    private static void SkipNode(IParser parser)
    {
        if (parser.TryConsume<Scalar>(out _))
        {
            return;
        }

        if (parser.TryConsume<MappingStart>(out _))
        {
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                SkipNode(parser);
                SkipNode(parser);
            }

            return;
        }

        if (parser.TryConsume<SequenceStart>(out _))
        {
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                SkipNode(parser);
            }

            return;
        }

        parser.MoveNext();
    }

    public static string Unquote(string value)
    {
        value = value.Trim();
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"')
                || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value;
    }

    private static string[] SplitLines(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n');
}
