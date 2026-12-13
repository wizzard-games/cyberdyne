using System.Text;

namespace Cyberdyne.Knowledge;

/// <summary>The stages of a <c>type: idea</c> doc. See <c>wiki/specs/idea-flow.md</c>.</summary>
public static class IdeaStages
{
    public const string Raw = "raw";
    public const string Shaping = "shaping";
    public const string Choosing = "choosing";
    public const string Promoted = "promoted";
    public const string Parked = "parked";
    public const string Dropped = "dropped";

    /// <summary>Board order: the columns the user works in, then the closed stages.</summary>
    public static readonly IReadOnlyList<string> All = [Raw, Shaping, Choosing, Parked, Promoted, Dropped];

    public static bool IsValid(string? stage) => stage is not null && All.Contains(stage);

    public static bool IsClosed(string stage) => stage is Promoted or Dropped;

    /// <summary>OKF <c>status</c> follows the stage: archived once the Idea is closed.</summary>
    public static string StatusFor(string stage) => IsClosed(stage) ? "archived" : "active";
}

/// <summary>Pure text work for Idea docs: build a captured Idea and set one front-matter scalar.</summary>
public static class IdeaMarkdown
{
    /// <summary>Splits captured text: the first non-empty line is the title, the rest is the body.</summary>
    public static (string Title, string Body) SplitCapture(string text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        var first = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
        if (first < 0)
        {
            return ("", "");
        }

        var title = lines[first].Trim().TrimStart('#').Trim();
        var body = string.Join('\n', lines.Skip(first + 1)).Trim();
        return (title, body);
    }

    public static string Slug(string title)
    {
        var builder = new StringBuilder();
        foreach (var c in title.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > 60)
        {
            slug = slug[..60].TrimEnd('-');
        }

        return slug.Length == 0 ? "idea" : slug;
    }

    public static string NewIdea(string title, string body, string source, string capturedBy, DateOnly capturedOn)
    {
        var safeTitle = title.Replace('"', '\'');
        var builder = new StringBuilder()
            .Append("---\n")
            .Append("type: idea\n")
            .Append("title: \"").Append(safeTitle).Append("\"\n")
            .Append("status: active\n")
            .Append("stage: ").Append(IdeaStages.Raw).Append('\n')
            .Append("source: ").Append(source).Append('\n')
            .Append("captured_by: ").Append(capturedBy).Append('\n')
            .Append("captured_on: ").Append(capturedOn.ToString("yyyy-MM-dd")).Append('\n')
            .Append("---\n")
            .Append("# ").Append(title).Append('\n');
        if (body.Length > 0)
        {
            builder.Append('\n').Append(body).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Sets a top-level front-matter scalar: replaces the line for <paramref name="key"/>, or adds it
    /// before the closing <c>---</c>. Returns null when the doc has no closed front-matter block.
    /// </summary>
    public static string? SetScalar(string markdown, string key, string value)
    {
        var newline = markdown.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = markdown.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count == 0 || lines[0].Trim() != "---")
        {
            return null;
        }

        var end = lines.FindIndex(1, line => line.Trim() == "---");
        if (end < 0)
        {
            return null;
        }

        var line = $"{key}: {value}";
        var existing = lines.FindIndex(1, end - 1, l => l.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            lines[existing] = line;
        }
        else
        {
            lines.Insert(end, line);
        }

        return string.Join(newline, lines);
    }
}
