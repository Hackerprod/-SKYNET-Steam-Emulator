using System.Text;

namespace SKYNET_server.Services.Captures;

/// <summary>Classic hex + ASCII dump: offset, sixteen hex bytes, printable characters.</summary>
public static class HexDump
{
    public static string Format(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 4 + 64);
        for (var offset = 0; offset < data.Length; offset += 16)
        {
            var row = data.Slice(offset, Math.Min(16, data.Length - offset));
            sb.Append(offset.ToString("x8")).Append("  ");
            for (var i = 0; i < 16; i++)
            {
                sb.Append(i < row.Length ? row[i].ToString("x2") : "  ").Append(i == 7 ? "  " : " ");
            }

            sb.Append(" |");
            foreach (var b in row)
            {
                sb.Append(b >= 0x20 && b < 0x7f ? (char)b : '.');
            }

            sb.Append("|\n");
        }

        return sb.ToString();
    }
}
