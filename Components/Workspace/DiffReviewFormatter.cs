using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cyberdyne.Knowledge;

namespace Cyberdyne.Components.Workspace;

public sealed record ParsedDiffLine(
    int Index,
    int? OldLine,
    int? NewLine,
    string Kind,
    string Text);

public sealed record InlineReviewComment(
    string Id,
    string FilePath,
    int? LineNumber,
    string? LineSnippet,
    string Body);

public static partial class DiffReviewFormatter
{
    [GeneratedRegex(@"^@@ -(?<old>\d+)(?:,\d+)? \+(?<new>\d+)(?:,\d+)? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeaderRegex();

    public static IReadOnlyList<ParsedDiffLine> ParseLines(string? patch)
    {
        if (string.IsNullOrEmpty(patch))
        {
            return [];
        }

        var rawLines = patch.Split('\n');
        var result = new List<ParsedDiffLine>(rawLines.Length);
        int? oldLine = null;
        int? newLine = null;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var text = rawLines[i].TrimEnd('\r');
            var kind = ClassifyLine(text);

            if (kind == "diff-hunk")
            {
                var match = HunkHeaderRegex().Match(text);
                if (match.Success)
                {
                    oldLine = int.Parse(match.Groups["old"].Value, CultureInfo.InvariantCulture);
                    newLine = int.Parse(match.Groups["new"].Value, CultureInfo.InvariantCulture);
                }
                result.Add(new ParsedDiffLine(i, null, null, kind, text));
                continue;
            }

            if (kind == "diff-meta")
            {
                result.Add(new ParsedDiffLine(i, null, null, kind, text));
                continue;
            }

            if (kind == "diff-add")
            {
                var currentNew = newLine;
                if (newLine.HasValue) newLine++;
                result.Add(new ParsedDiffLine(i, null, currentNew, kind, text));
            }
            else if (kind == "diff-del")
            {
                var currentOld = oldLine;
                if (oldLine.HasValue) oldLine++;
                result.Add(new ParsedDiffLine(i, currentOld, null, kind, text));
            }
            else
            {
                var currentOld = oldLine;
                var currentNew = newLine;
                if (oldLine.HasValue) oldLine++;
                if (newLine.HasValue) newLine++;
                result.Add(new ParsedDiffLine(i, currentOld, currentNew, kind, text));
            }
        }

        return result;
    }

    public static string ClassifyLine(string line)
    {
        if (line.StartsWith("+++ ", StringComparison.Ordinal)
            || line.StartsWith("--- ", StringComparison.Ordinal)
            || line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("index ", StringComparison.Ordinal)
            || line.StartsWith("new file mode ", StringComparison.Ordinal)
            || line.StartsWith("deleted file mode ", StringComparison.Ordinal)
            || line.StartsWith("rename ", StringComparison.Ordinal))
        {
            return "diff-meta";
        }

        if (line.StartsWith("@@", StringComparison.Ordinal))
        {
            return "diff-hunk";
        }

        if (line.StartsWith('+'))
        {
            return "diff-add";
        }

        if (line.StartsWith('-'))
        {
            return "diff-del";
        }

        return "diff-ctx";
    }

    public static string FormatReviewFeedback(
        IReadOnlyList<InlineReviewComment> comments,
        string? diffLabel = null,
        IReadOnlyList<MatchedKnowledgePathRule>? matchedRules = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(diffLabel)
            ? "## Diff Review Comments"
            : $"## Diff Review Comments ({diffLabel})");
        sb.AppendLine();

        foreach (var group in comments.GroupBy(c => c.FilePath, StringComparer.Ordinal))
        {
            sb.AppendLine($"### `{group.Key}`");
            foreach (var comment in group)
            {
                var anchor = comment.LineNumber.HasValue
                    ? $"`{comment.FilePath}:{comment.LineNumber.Value}`"
                    : $"`{comment.FilePath}`";
                sb.Append($"- **{anchor}**");
                if (!string.IsNullOrWhiteSpace(comment.LineSnippet))
                {
                    var snippet = comment.LineSnippet.Trim();
                    if (snippet.Length > 80) snippet = snippet[..80] + "...";
                    sb.Append($" (`{snippet.Replace("`", "'", StringComparison.Ordinal)}`)");
                }
                sb.AppendLine($": {comment.Body.Trim()}");
            }
            sb.AppendLine();
        }

        if (matchedRules is { Count: > 0 })
        {
            var rulesWithPrompts = matchedRules.Where(r => !string.IsNullOrWhiteSpace(r.AgentPrompt)).ToArray();
            if (rulesWithPrompts.Length > 0)
            {
                sb.AppendLine("### Matched Knowledge Rules");
                foreach (var rule in rulesWithPrompts)
                {
                    sb.AppendLine($"- **{rule.Title}** (`{rule.ResourceUri}`): {rule.AgentPrompt}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }
}
