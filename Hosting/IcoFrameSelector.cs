using System.Buffers.Binary;
using System.Reflection;

namespace Cyberdyne.Hosting;

/// <summary>
/// Platform-independent helpers for reading the embedded application favicon
/// and selecting the best-matching frame from an ICO container.
/// </summary>
public static class IcoFrameSelector
{
    public static byte[]? ReadEmbeddedFaviconBytes(Assembly? assembly = null, string? baseDirectory = null)
    {
        var targetAssembly = assembly ?? typeof(IcoFrameSelector).Assembly;
        var resourceName = targetAssembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith("favicon.ico", StringComparison.OrdinalIgnoreCase));

        if (resourceName is not null)
        {
            using var stream = targetAssembly.GetManifestResourceStream(resourceName);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        var diskPath = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "wwwroot", "favicon.ico");
        return File.Exists(diskPath) ? File.ReadAllBytes(diskPath) : null;
    }

    public static ReadOnlySpan<byte> SelectBestPngFrame(ReadOnlySpan<byte> icoBytes, int desiredSize)
    {
        if (icoBytes.Length < 6)
        {
            return default;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.Slice(4, 2));
        if (count == 0 || icoBytes.Length < 6 + count * 16)
        {
            return default;
        }

        var bestOffset = 0;
        var bestLength = 0;
        var bestScore = int.MaxValue;

        for (var i = 0; i < count; i++)
        {
            var entry = icoBytes.Slice(6 + i * 16, 16);
            int width = entry[0] == 0 ? 256 : entry[0];
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4));

            if (length == 0 || (long)offset + length > icoBytes.Length)
            {
                continue;
            }

            // Prefer the smallest frame >= desiredSize, otherwise closest available.
            var score = width >= desiredSize ? width - desiredSize : 1000 + (desiredSize - width);
            if (score < bestScore)
            {
                bestScore = score;
                bestOffset = (int)offset;
                bestLength = (int)length;
            }
        }

        return bestLength > 0 ? icoBytes.Slice(bestOffset, bestLength) : default;
    }
}
