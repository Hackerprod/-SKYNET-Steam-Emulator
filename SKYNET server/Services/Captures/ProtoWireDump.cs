using System.Text;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// Schema-less protobuf reader: lists every field as number, wire type and value, trying to read length-delimited
/// fields as text first and as a nested message second. Used for messages without a known contract.
/// </summary>
public static class ProtoWireDump
{
    private const int MaxDepth = 8;
    private const int MaxLines = 4000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The dump, or null when the bytes do not parse as a protobuf message.</summary>
    public static string? TryFormat(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        var lines = 0;
        if (!TryParse(data, 0, sb, ref lines, true))
        {
            return null;
        }

        if (lines >= MaxLines)
        {
            sb.Append("... (dump cut at ").Append(MaxLines).Append(" lines)\n");
        }

        return sb.ToString();
    }

    private static bool TryParse(ReadOnlySpan<byte> data, int depth, StringBuilder sb, ref int lines, bool top)
    {
        var pos = 0;
        var local = new StringBuilder();
        var count = 0;
        while (pos < data.Length)
        {
            if (!ReadVarint(data, ref pos, out var tag))
            {
                return false;
            }

            var number = tag >> 3;
            var wire = (int)(tag & 7);
            if (number == 0 || number > 536870911)
            {
                return false;
            }

            var pad = new string(' ', depth * 2);
            switch (wire)
            {
                case 0:
                    if (!ReadVarint(data, ref pos, out var v))
                    {
                        return false;
                    }

                    local.Append(pad).Append(number).Append(": varint ").Append(v);
                    if (v > long.MaxValue)
                    {
                        local.Append(" (signed ").Append((long)v).Append(')');
                    }

                    local.Append('\n');
                    break;
                case 1:
                    if (data.Length - pos < 8)
                    {
                        return false;
                    }

                    var u64 = BitConverter.ToUInt64(data.Slice(pos, 8));
                    local.Append(pad).Append(number).Append(": fixed64 ").Append(u64).Append(" (double ").Append(BitConverter.UInt64BitsToDouble(u64).ToString("R")).Append(")\n");
                    pos += 8;
                    break;
                case 5:
                    if (data.Length - pos < 4)
                    {
                        return false;
                    }

                    var u32 = BitConverter.ToUInt32(data.Slice(pos, 4));
                    local.Append(pad).Append(number).Append(": fixed32 ").Append(u32).Append(" (float ").Append(BitConverter.UInt32BitsToSingle(u32).ToString("R")).Append(")\n");
                    pos += 4;
                    break;
                case 2:
                    if (!ReadVarint(data, ref pos, out var len) || len > (ulong)(data.Length - pos))
                    {
                        return false;
                    }

                    AppendLengthDelimited(data.Slice(pos, (int)len), number, depth, pad, local);
                    pos += (int)len;
                    break;
                default:
                    return false;
            }

            count++;
            if (lines + count >= MaxLines)
            {
                break;
            }
        }

        if (count == 0 && !top)
        {
            return false;
        }

        lines += count;
        sb.Append(local);
        return true;
    }

    private static void AppendLengthDelimited(ReadOnlySpan<byte> bytes, ulong number, int depth, string pad, StringBuilder sb)
    {
        if (bytes.Length == 0)
        {
            sb.Append(pad).Append(number).Append(": bytes (empty)\n");
            return;
        }

        var text = TryPrintable(bytes);
        if (text != null)
        {
            sb.Append(pad).Append(number).Append(": string ").Append(text).Append('\n');
            return;
        }

        if (depth < MaxDepth)
        {
            var nested = new StringBuilder();
            var nestedLines = 0;
            if (TryParse(bytes, depth + 1, nested, ref nestedLines, false))
            {
                sb.Append(pad).Append(number).Append(": message (").Append(bytes.Length).Append(" bytes) {\n").Append(nested).Append(pad).Append("}\n");
                return;
            }
        }

        var shown = bytes[..Math.Min(bytes.Length, 64)];
        sb.Append(pad).Append(number).Append(": bytes (").Append(bytes.Length).Append(") ").Append(Convert.ToHexString(shown).ToLowerInvariant());
        sb.Append(bytes.Length > shown.Length ? "...\n" : "\n");
    }

    private static string? TryPrintable(ReadOnlySpan<byte> bytes)
    {
        string s;
        try
        {
            s = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        foreach (var c in s)
        {
            if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
            {
                return null;
            }
        }

        return System.Text.Json.JsonSerializer.Serialize(s.Length > 400 ? s[..400] + "..." : s, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static bool ReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 70 && pos < data.Length; shift += 7)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }
        }

        return false;
    }
}
