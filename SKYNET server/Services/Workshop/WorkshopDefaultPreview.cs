using System.IO.Compression;

namespace SKYNET_server.Services.Workshop;

/// <summary>
/// The preview of a hosted item that has none of its own: a small generated PNG (128x128, flat colour with a lighter frame), built once from code so no asset is shipped.
/// The game's Workshop dialog drops a row whose preview address is empty, so every hosted item gets a preview address.
/// </summary>
internal static class WorkshopDefaultPreview
{
    public const int Size = 128;
    private static readonly Lazy<byte[]> Image = new(Build);

    public static byte[] Bytes => Image.Value;

    private static byte[] Build()
    {
        var raw = new byte[Size * (1 + Size * 3)];
        for (var y = 0; y < Size; y++)
        {
            var row = y * (1 + Size * 3);
            raw[row] = 0; // filter: none
            for (var x = 0; x < Size; x++)
            {
                var frame = x < 6 || y < 6 || x >= Size - 6 || y >= Size - 6;
                var mark = x >= 40 && x < 88 && y >= 40 && y < 88 && (x < 52 || x >= 76 || y < 52 || y >= 76); // a square ring in the middle
                var o = row + 1 + x * 3;
                (raw[o], raw[o + 1], raw[o + 2]) = frame || mark ? ((byte)0x6C, (byte)0x8E, (byte)0xBF) : ((byte)0x23, (byte)0x2F, (byte)0x45);
            }
        }

        using var z = new MemoryStream();
        using (var d = new ZLibStream(z, CompressionLevel.Optimal, true)) { d.Write(raw, 0, raw.Length); }
        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, Size); WriteBe(ihdr, 4, Size); ihdr[8] = 8; ihdr[9] = 2; // 8 bit, truecolour
        Chunk(png, "IHDR", ihdr); Chunk(png, "IDAT", z.ToArray()); Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WriteBe(byte[] b, int at, uint v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var head = new byte[8]; WriteBe(head, 0, (uint)data.Length);
        for (var i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
        s.Write(head);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in head.Skip(4).Concat(data)) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1; }
        var tail = new byte[4]; WriteBe(tail, 0, ~crc); s.Write(tail);
    }
}
