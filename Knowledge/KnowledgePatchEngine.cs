namespace Cyberdyne.Knowledge;

public sealed record KnowledgePatchEdit(string OldText, string NewText);

public sealed record KnowledgePatchResult(
    bool Applied,
    string? Content = null,
    string? Error = null);

public sealed record KnowledgeDiffLine(
    string Kind,
    string Text,
    int? OldLineNumber = null,
    int? NewLineNumber = null);

public sealed record KnowledgeDiffHunk(
    int OldStart,
    int OldCount,
    int NewStart,
    int NewCount,
    IReadOnlyList<KnowledgeDiffLine> Lines);

public static class KnowledgePatchEngine
{
    public static KnowledgePatchResult Apply(string originalContent, IReadOnlyList<KnowledgePatchEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(originalContent);

        if (edits is null || edits.Count == 0)
        {
            return new KnowledgePatchResult(false, Error: "At least one edit is required.");
        }

        var useCrlf = DetectCrlf(originalContent);
        var current = NormalizeLf(originalContent);

        for (var index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            if (edit is null || string.IsNullOrEmpty(edit.OldText))
            {
                return new KnowledgePatchResult(false, Error: $"Edit #{index + 1} must provide non-empty oldText.");
            }

            var oldText = NormalizeLf(edit.OldText);
            var newText = NormalizeLf(edit.NewText ?? string.Empty);

            var firstIndex = current.IndexOf(oldText, StringComparison.Ordinal);
            if (firstIndex < 0)
            {
                return new KnowledgePatchResult(
                    false,
                    Error: $"Edit #{index + 1} oldText was not found in the document (the file may have changed).");
            }

            var secondIndex = current.IndexOf(oldText, firstIndex + 1, StringComparison.Ordinal);
            if (secondIndex >= 0)
            {
                var matchCount = CountOccurrences(current, oldText);
                return new KnowledgePatchResult(
                    false,
                    Error: $"Edit #{index + 1} oldText matched {matchCount} times; include more surrounding context to make it unique.");
            }

            current = string.Concat(
                current.AsSpan(0, firstIndex),
                newText,
                current.AsSpan(firstIndex + oldText.Length));
        }

        var restored = useCrlf ? current.Replace("\n", "\r\n", StringComparison.Ordinal) : current;
        return new KnowledgePatchResult(true, Content: restored);
    }

    public static IReadOnlyList<KnowledgeDiffHunk> BuildDiff(
        string? originalContent,
        string? proposedContent,
        int contextLines = 3)
    {
        contextLines = Math.Max(0, contextLines);
        var oldLines = SplitLines(originalContent);
        var newLines = SplitLines(proposedContent);

        if (oldLines.Length == 0 && newLines.Length == 0)
        {
            return [];
        }

        var rawOps = ComputeLineOps(oldLines, newLines);
        if (!rawOps.Any(op => op.Kind != "context"))
        {
            return [];
        }

        var hunks = new List<KnowledgeDiffHunk>();
        var total = rawOps.Count;
        var i = 0;

        while (i < total)
        {
            while (i < total && rawOps[i].Kind == "context")
            {
                i++;
            }

            if (i >= total)
            {
                break;
            }

            var start = Math.Max(0, i - contextLines);
            var end = i;

            while (end < total)
            {
                while (end < total && rawOps[end].Kind != "context")
                {
                    end++;
                }

                var trailingContextStart = end;
                var nextChange = end;
                while (nextChange < total && rawOps[nextChange].Kind == "context")
                {
                    nextChange++;
                }

                if (nextChange < total && nextChange - trailingContextStart <= contextLines * 2)
                {
                    end = nextChange;
                }
                else
                {
                    end = Math.Min(total, trailingContextStart + contextLines);
                    break;
                }
            }

            var slice = rawOps.GetRange(start, end - start);
            var oldStart = slice.FirstOrDefault(l => l.OldLineNumber.HasValue)?.OldLineNumber ?? 0;
            var newStart = slice.FirstOrDefault(l => l.NewLineNumber.HasValue)?.NewLineNumber ?? 0;
            var oldCount = slice.Count(l => l.Kind is "context" or "remove");
            var newCount = slice.Count(l => l.Kind is "context" or "add");

            hunks.Add(new KnowledgeDiffHunk(oldStart, oldCount, newStart, newCount, slice));
            i = end;
        }

        return hunks;
    }

    private static List<KnowledgeDiffLine> ComputeLineOps(string[] oldLines, string[] newLines)
    {
        // Guard against huge O(n*m) LCS matrices on very large files by falling back to a single replace hunk.
        if ((long)oldLines.Length * newLines.Length > 250_000)
        {
            var fallback = new List<KnowledgeDiffLine>(oldLines.Length + newLines.Length);
            for (var oi = 0; oi < oldLines.Length; oi++)
            {
                fallback.Add(new KnowledgeDiffLine("remove", oldLines[oi], OldLineNumber: oi + 1));
            }

            for (var ni = 0; ni < newLines.Length; ni++)
            {
                fallback.Add(new KnowledgeDiffLine("add", newLines[ni], NewLineNumber: ni + 1));
            }

            return fallback;
        }

        var n = oldLines.Length;
        var m = newLines.Length;
        var dp = new int[n + 1, m + 1];

        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                dp[i, j] = string.Equals(oldLines[i], newLines[j], StringComparison.Ordinal)
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<KnowledgeDiffLine>(n + m);
        var x = 0;
        var y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(oldLines[x], newLines[y], StringComparison.Ordinal))
            {
                ops.Add(new KnowledgeDiffLine("context", oldLines[x], x + 1, y + 1));
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                ops.Add(new KnowledgeDiffLine("remove", oldLines[x], OldLineNumber: x + 1));
                x++;
            }
            else
            {
                ops.Add(new KnowledgeDiffLine("add", newLines[y], NewLineNumber: y + 1));
                y++;
            }
        }

        while (x < n)
        {
            ops.Add(new KnowledgeDiffLine("remove", oldLines[x], OldLineNumber: x + 1));
            x++;
        }

        while (y < m)
        {
            ops.Add(new KnowledgeDiffLine("add", newLines[y], NewLineNumber: y + 1));
            y++;
        }

        return ops;
    }

    private static string[] SplitLines(string? content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return [];
        }

        return NormalizeLf(content).Split('\n');
    }

    private static bool DetectCrlf(string content) =>
        content.Contains("\r\n", StringComparison.Ordinal);

    private static string NormalizeLf(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var offset = 0;
        while ((offset = haystack.IndexOf(needle, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += 1;
        }

        return count;
    }
}
