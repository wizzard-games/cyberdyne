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

        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return new FrontMatter(scalars, lists, [], hasBlock: false, isTerminated: false, [], []);
        }

        var end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        if (end < 0)
        {
            return new FrontMatter(scalars, lists, [], hasBlock: true, isTerminated: false, [], []);
        }

        var frontMatterLines = lines.Skip(1).Take(end - 1).ToArray();
        body = string.Join('\n', lines.Skip(end + 1));
        string? currentListKey = null;
        var invalidLines = new List<string>();
        var duplicateKeys = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < frontMatterLines.Length; index++)
        {
            var line = frontMatterLines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) && currentListKey is not null)
            {
                lists.GetValueOrDefault(currentListKey)?.Add(Unquote(trimmed[2..]));
                continue;
            }

            if (char.IsWhiteSpace(line[0]))
            {
                invalidLines.Add(line);
                continue;
            }

            var separator = trimmed.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                invalidLines.Add(line);
                continue;
            }

            var key = trimmed[..separator].Trim();
            var value = trimmed[(separator + 1)..].Trim();
            currentListKey = null;
            if (!seenKeys.Add(key))
            {
                duplicateKeys.Add(key);
            }

            if (value.Length == 0)
            {
                currentListKey = key;
                lists.TryAdd(key, []);
            }
            else if (IsBlockScalar(value))
            {
                var blockLines = new List<string>();
                while (index + 1 < frontMatterLines.Length
                    && IsBlockScalarContent(frontMatterLines[index + 1]))
                {
                    index++;
                    blockLines.Add(UnindentBlockScalarLine(frontMatterLines[index]));
                }

                scalars[key] = value[0] == '>'
                    ? FoldBlockScalar(blockLines)
                    : string.Join('\n', blockLines).TrimEnd('\n');
            }
            else if (value.StartsWith("[", StringComparison.Ordinal) && value.EndsWith("]", StringComparison.Ordinal))
            {
                lists[key] = value[1..^1]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(Unquote)
                    .ToList();
            }
            else
            {
                scalars[key] = Unquote(value);
            }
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

    private static bool IsBlockScalar(string value) =>
        value is "|" or ">" or "|-" or ">-" or "|+" or ">+";

    private static bool IsBlockScalarContent(string line) =>
        string.IsNullOrWhiteSpace(line)
        || (line.Length > 0 && char.IsWhiteSpace(line[0]));

    private static string UnindentBlockScalarLine(string line)
    {
        if (line.StartsWith("  ", StringComparison.Ordinal))
        {
            return line[2..];
        }

        return line.Length > 0 && char.IsWhiteSpace(line[0])
            ? line[1..]
            : line;
    }

    private static string FoldBlockScalar(IReadOnlyList<string> lines) =>
        string.Join(
                ' ',
                lines.Select(line => line.Trim()).Where(line => line.Length > 0))
            .Trim();

    private static string[] SplitLines(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n');
}
