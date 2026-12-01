using System.Text;
using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// Turns payload bytes into the most readable section: pretty JSON, text, an inline image, a protobuf wire dump or a hex dump.
/// Only the displayed copy is capped; stored data is never touched.
/// </summary>
public static class PayloadView
{
    public const int TextCap = 256 * 1024;
    public const int HexCap = 64 * 1024;
    public const int ImageCap = 2 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="data">The available bytes (possibly only a prefix of the payload).</param>
    /// <param name="totalSize">Size of the whole payload in the unit shown to the reader (0 = same as data).</param>
    /// <param name="imageUrl">Where the full payload can be fetched as an image, when it is one.</param>
    public static CaptureSection Describe(string title, ReadOnlySpan<byte> data, string? contentType, long totalSize, string? imageUrl)
    {
        var total = totalSize > 0 ? totalSize : data.Length;
        var cutNote = total > data.Length ? $"showing the first {data.Length:N0} of {total:N0} bytes" : null;
        if (data.Length == 0)
        {
            return new CaptureSection(title, "text", string.Empty, "empty");
        }

        var imageType = ImageType(data);
        if (imageType != null && imageUrl != null && total <= ImageCap)
        {
            return new CaptureSection(title, "image", string.Empty, imageType + ", " + total.ToString("N0") + " bytes", imageUrl);
        }

        var ct = (contentType ?? string.Empty).ToLowerInvariant();
        if (TryText(data, total > data.Length, out var text))
        {
            var shown = text;
            var note = cutNote;
            if (shown.Length > TextCap)
            {
                shown = shown[..TextCap];
                note = $"showing the first {TextCap:N0} characters of {total:N0} bytes";
            }

            if (note == null && (ct.Contains("json") || LooksLikeJson(shown)))
            {
                try
                {
                    using var doc = JsonDocument.Parse(shown);
                    return new CaptureSection(title, "json", JsonSerializer.Serialize(doc.RootElement, Indented));
                }
                catch (JsonException)
                {
                }
            }

            return new CaptureSection(title, "text", shown, note);
        }

        if (ct.Contains("protobuf"))
        {
            var dump = ProtoWireDump.TryFormat(data);
            if (dump != null)
            {
                return new CaptureSection(title, "tree", dump, cutNote);
            }
        }

        var hexLen = Math.Min(data.Length, HexCap);
        var hexNote = hexLen < total ? $"showing the first {hexLen:N0} of {total:N0} bytes" : null;
        return new CaptureSection(title, "hex", HexDump.Format(data[..hexLen]), hexNote);
    }

    /// <summary>Image type recognised from the leading bytes (png, jpeg, gif, webp, bmp), or null.</summary>
    public static string? ImageType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G')
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff)
        {
            return "image/jpeg";
        }

        if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8')
        {
            return "image/gif";
        }

        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
        {
            return "image/webp";
        }

        if (data.Length >= 2 && data[0] == 'B' && data[1] == 'M')
        {
            return "image/bmp";
        }

        return null;
    }

    /// <summary>Valid UTF-8 without control characters; a copy cut in the middle of a character still counts.</summary>
    public static bool TryText(ReadOnlySpan<byte> data, bool cut, out string text)
    {
        text = string.Empty;
        foreach (var b in data)
        {
            if (b < 0x20 && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
            {
                return false;
            }
        }

        for (var drop = 0; drop <= (cut ? 3 : 0) && drop <= data.Length; drop++)
        {
            try
            {
                text = StrictUtf8.GetString(data[..^drop]);
                return true;
            }
            catch (DecoderFallbackException)
            {
            }
        }

        return false;
    }

    private static bool LooksLikeJson(string text)
    {
        var t = text.AsSpan().TrimStart();
        return t.Length > 1 && (t[0] == '{' || t[0] == '[');
    }
}
