using System.Text;

namespace Cyberdyne.Markdown;

/// <summary>
/// Strips YAML frontmatter and extracts ATX heading sections from Markdown documents
/// while respecting fenced code blocks.
/// </summary>
public static class MarkdownSectionExtractor
{
    public static string StripFrontMatter(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        _ = FrontMatter.Parse(markdown, out var body);
        return body.Trim();
    }

    public static string? ExtractSection(
        string markdown,
        string sectionSelector,
        bool includeHeading = true)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        if (string.IsNullOrWhiteSpace(sectionSelector))
        {
            return null;
        }

        var normalizedTarget = Uri.UnescapeDataString(sectionSelector).Trim();
        if (string.IsNullOrWhiteSpace(normalizedTarget))
        {
            return null;
        }

        var targetSlug = Slugify(normalizedTarget);
        _ = FrontMatter.Parse(markdown, out var body);
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        char? fenceChar = null;
        var fenceLength = 0;
        var matchedIndex = -1;
        var matchedLevel = 0;
        var endIndex = lines.Length;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (fenceChar is not null)
            {
                if (IsClosingFence(trimmed, fenceChar.Value, fenceLength))
                {
                    fenceChar = null;
                    fenceLength = 0;
                }

                continue;
            }

            if (TryGetOpeningFence(trimmed, out var ch, out var len))
            {
                fenceChar = ch;
                fenceLength = len;
                continue;
            }

            if (!TryParseHeading(trimmed, out var level, out var headingText))
            {
                continue;
            }

            if (matchedIndex < 0)
            {
                if (string.Equals(headingText, normalizedTarget, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(targetSlug)
                        && string.Equals(Slugify(headingText), targetSlug, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedIndex = i;
                    matchedLevel = level;
                }
            }
            else if (level <= matchedLevel)
            {
                endIndex = i;
                break;
            }
        }

        if (matchedIndex < 0)
        {
            return null;
        }

        var start = includeHeading ? matchedIndex : matchedIndex + 1;
        while (start < endIndex && string.IsNullOrWhiteSpace(lines[start]))
        {
            start++;
        }

        while (endIndex > start && string.IsNullOrWhiteSpace(lines[endIndex - 1]))
        {
            endIndex--;
        }

        return start >= endIndex
            ? ""
            : string.Join('\n', lines[start..endIndex]);
    }

    public static string Slugify(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var sb = new StringBuilder(text.Length);
        var lastWasHyphen = false;

        foreach (var ch in text.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasHyphen = false;
            }
            else if ((char.IsWhiteSpace(ch) || ch is '-' or '_') && !lastWasHyphen && sb.Length > 0)
            {
                sb.Append('-');
                lastWasHyphen = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '-')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static bool TryParseHeading(string trimmedLine, out int level, out string text)
    {
        level = 0;
        text = "";
        if (trimmedLine.Length < 2 || trimmedLine[0] != '#')
        {
            return false;
        }

        var hashes = 0;
        while (hashes < trimmedLine.Length && hashes < 7 && trimmedLine[hashes] == '#')
        {
            hashes++;
        }

        if (hashes is < 1 or > 6 || hashes >= trimmedLine.Length || !char.IsWhiteSpace(trimmedLine[hashes]))
        {
            return false;
        }

        var raw = trimmedLine[hashes..].Trim();
        // Strip optional ATX closing hashes preceded by whitespace.
        var trimmedEnd = raw.TrimEnd('#');
        if (trimmedEnd.Length < raw.Length && (trimmedEnd.Length == 0 || char.IsWhiteSpace(trimmedEnd[^1])))
        {
            raw = trimmedEnd.TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        level = hashes;
        text = raw;
        return true;
    }

    private static bool TryGetOpeningFence(string trimmedLine, out char fenceChar, out int fenceLength)
    {
        fenceChar = default;
        fenceLength = 0;
        if (trimmedLine.Length < 3 || trimmedLine[0] is not ('`' or '~'))
        {
            return false;
        }

        var ch = trimmedLine[0];
        var len = 0;
        while (len < trimmedLine.Length && trimmedLine[len] == ch)
        {
            len++;
        }

        if (len < 3)
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = len;
        return true;
    }

    private static bool IsClosingFence(string trimmedLine, char fenceChar, int openingLength)
    {
        if (trimmedLine.Length < openingLength || trimmedLine[0] != fenceChar)
        {
            return false;
        }

        var len = 0;
        while (len < trimmedLine.Length && trimmedLine[len] == fenceChar)
        {
            len++;
        }

        return len >= openingLength && string.IsNullOrWhiteSpace(trimmedLine[len..]);
    }
}
