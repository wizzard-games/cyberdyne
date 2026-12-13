using System.Security.Cryptography;
using System.Text;

namespace Cyberdyne.Knowledge;

internal static class KnowledgeHasher
{
    public static string HashText(string value)
    {
        var normalized = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return $"sha256:{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }
}
