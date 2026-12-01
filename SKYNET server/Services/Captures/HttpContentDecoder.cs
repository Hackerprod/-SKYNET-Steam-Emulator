using System.IO.Compression;

namespace SKYNET_server.Services.Captures;

/// <summary>Opens a decoding stream for the content encodings the relay records (gzip, deflate, br).</summary>
public static class HttpContentDecoder
{
    /// <summary>The encoding named by a recorded bodyEnc value ("chunked+gzip" gives "gzip"); empty when the stored bytes are not encoded.</summary>
    public static string EncodingOf(string? bodyEnc)
    {
        var enc = (bodyEnc ?? string.Empty).ToLowerInvariant();
        var plus = enc.LastIndexOf('+');
        if (plus >= 0)
        {
            enc = enc[(plus + 1)..];
        }

        return enc is "gzip" or "deflate" or "br" ? enc : string.Empty;
    }

    public static Stream Wrap(Stream raw, string encoding)
    {
        return encoding switch
        {
            "gzip" => new GZipStream(raw, CompressionMode.Decompress),
            "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
            "br" => new BrotliStream(raw, CompressionMode.Decompress),
            _ => raw,
        };
    }

    /// <summary>Reads at most max bytes from the (optionally decoded) stream; a corrupt stream yields what was read before the error.</summary>
    public static byte[] ReadPrefix(Stream raw, string encoding, int max, out bool more)
    {
        more = false;
        using var stream = Wrap(raw, encoding);
        var buffer = new byte[max + 1];
        var total = 0;
        try
        {
            while (total < buffer.Length)
            {
                var n = stream.Read(buffer, total, buffer.Length - total);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }
        }
        catch (InvalidDataException)
        {
        }

        more = total > max;
        return buffer.AsSpan(0, Math.Min(total, max)).ToArray();
    }
}
