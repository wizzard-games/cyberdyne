using System.Net;

namespace Cyberdyne.Hosting;

public static class LoopbackAddresses
{
    public static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    public static IReadOnlyList<string> FindExposed(IEnumerable<string> listenAddresses)
    {
        ArgumentNullException.ThrowIfNull(listenAddresses);

        // Kestrel writes "any address" as * or +, which Uri cannot parse as a host.
        return listenAddresses
            .Where(address => !Uri.TryCreate(address.Replace("://*", "://0.0.0.0").Replace("://+", "://0.0.0.0"), UriKind.Absolute, out var uri)
                || !IsLoopbackHost(uri.Host))
            .ToArray();
    }
}
