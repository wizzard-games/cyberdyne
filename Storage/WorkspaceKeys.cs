using System.Text.RegularExpressions;

namespace Cyberdyne.Storage;

public static partial class WorkspaceKeys
{
    public static string Slugify(string value)
    {
        value = value.Trim().ToLowerInvariant();
        value = NonKeyCharacterRegex().Replace(value, "-");
        value = RepeatedHyphenRegex().Replace(value, "-").Trim('-');
        return value.Length > 64 ? value[..64].Trim('-') : value;
    }

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && WorkspaceKeyRegex().IsMatch(value);

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonKeyCharacterRegex();

    [GeneratedRegex("-+")]
    private static partial Regex RepeatedHyphenRegex();

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{1,62})[a-z0-9]$")]
    private static partial Regex WorkspaceKeyRegex();
}
