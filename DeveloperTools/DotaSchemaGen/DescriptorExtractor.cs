using System.Security.Cryptography;
using Google.Protobuf.Reflection;
using ProtoBuf;

namespace SKYNET.DotaSchemaGen;

/// <summary>One serialized FileDescriptorProto found in a binary, before and after the option wire fix.</summary>
internal sealed record DescriptorBlob(string Name, byte[] Raw, byte[] Fixed, FileDescriptorProto File, string Source)
{
    public string Sha256 => Convert.ToHexString(SHA256.HashData(Raw)).ToLowerInvariant();
}

/// <summary>
/// Finds the serialized FileDescriptorProto blobs the game embeds in its binaries and makes them parseable.
///
/// The blobs are plain, uncompressed and contiguous: each starts with the file name (field 1) followed by the
/// other top level fields. The game also stores its own custom options in FieldOptions / FileOptions at low field
/// numbers that newer versions of descriptor.proto use with a different wire type, so a stock parser rejects the
/// whole file. <see cref="FixOptions"/> moves such fields out of the way (they stay as unknown fields). Any
/// option field that is shifted and not on the allowlist below aborts the run, so a game build that adds
/// another colliding option is noticed instead of being silently misread.
/// </summary>
internal static class DescriptorExtractor
{
    private const int Shift = 500_000_000;

    // (message kind, field number, wire type) combinations the game is known to store at low numbers.
    private static readonly HashSet<(string Kind, int Field, int Wire)> AllowedShifts = new()
    {
        ("FieldOptions", 20, 2),
        ("FieldOptions", 21, 2),
        ("FileOptions", 50, 2),
    };

    private static readonly Dictionary<string, Dictionary<int, string>> Sub = new()
    {
        ["File"] = new() { [4] = "Msg", [5] = "Enum", [6] = "Svc", [7] = "Field", [8] = "FileOptions" },
        ["Msg"] = new() { [2] = "Field", [6] = "Field", [3] = "Msg", [4] = "Enum", [7] = "MsgOptions", [8] = "Oneof" },
        ["Oneof"] = new() { [2] = "OneofOptions" },
        ["Field"] = new() { [8] = "FieldOptions" },
        ["Enum"] = new() { [2] = "EnumVal", [3] = "EnumOptions" },
        ["EnumVal"] = new() { [3] = "EnumValOptions" },
        ["Svc"] = new() { [2] = "Method", [3] = "SvcOptions" },
        ["Method"] = new() { [4] = "MethodOptions" },
    };

    // Field number -> wire type of the fields descriptor.proto defines, per options message.
    private static readonly Dictionary<string, Dictionary<int, int>> Known = new()
    {
        ["FileOptions"] = new() { [1] = 2, [8] = 2, [9] = 0, [10] = 0, [11] = 2, [16] = 0, [17] = 0, [18] = 0, [20] = 0, [23] = 0, [27] = 0, [31] = 0, [36] = 2, [37] = 2, [39] = 2, [40] = 2, [41] = 2, [42] = 0, [44] = 2, [45] = 2, [999] = 2 },
        ["MsgOptions"] = new() { [1] = 0, [2] = 0, [3] = 0, [7] = 0, [11] = 0, [12] = 2, [999] = 2 },
        ["FieldOptions"] = new() { [1] = 0, [2] = 0, [3] = 0, [5] = 0, [6] = 0, [10] = 0, [15] = 0, [16] = 0, [17] = 0, [19] = 0, [999] = 2 },
        ["EnumOptions"] = new() { [2] = 0, [3] = 0, [6] = 0, [7] = 2, [999] = 2 },
        ["EnumValOptions"] = new() { [1] = 0, [2] = 2, [3] = 0, [4] = 2, [999] = 2 },
        ["OneofOptions"] = new() { [1] = 2, [999] = 2 },
        ["SvcOptions"] = new() { [33] = 0, [34] = 2, [999] = 2 },
        ["MethodOptions"] = new() { [33] = 0, [34] = 0, [35] = 0, [999] = 2 },
    };

    /// <summary>How often each allowed shift happened, to report and to assert the fix still triggers.</summary>
    public static readonly Dictionary<(string, int, int), int> ShiftCounts = new();

    public static List<DescriptorBlob> ExtractAll(string dllPath)
    {
        var data = File.ReadAllBytes(dllPath);
        var source = Path.GetFileName(dllPath);
        var byName = new Dictionary<string, DescriptorBlob>(StringComparer.Ordinal);
        int occurrences = 0;
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0x0A) continue;
            int len = data[i + 1];
            if (len < 7 || len > 0x7F || i + 2 + len > data.Length) continue;
            if (!IsProtoName(data, i + 2, len)) continue;
            var name = System.Text.Encoding.ASCII.GetString(data, i + 2, len);
            int end = WalkTopLevel(data, i);
            var raw = data.AsSpan(i, end - i).ToArray();
            byte[] fixedBlob;
            FileDescriptorProto fd;
            try
            {
                fixedBlob = FixOptions(raw);
                fd = Serializer.Deserialize<FileDescriptorProto>(new ReadOnlyMemory<byte>(fixedBlob));
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException($"{source}: descriptor '{name}' at offset {i} (length {raw.Length}) does not parse: {ex.Message}", ex);
            }
            if (fd.Name != name)
                throw new InvalidOperationException($"{source}: descriptor at offset {i} parsed as '{fd.Name}' but was found as '{name}'");
            occurrences++;
            var blob = new DescriptorBlob(name, raw, fixedBlob, fd, source);
            if (byName.TryGetValue(name, out var prev))
            {
                if (!prev.Raw.AsSpan().SequenceEqual(raw))
                    throw new InvalidOperationException($"{source}: two different descriptors named '{name}' (lengths {prev.Raw.Length} and {raw.Length})");
                continue;
            }
            byName[name] = blob;
        }
        if (byName.Count == 0) throw new InvalidOperationException($"{source}: no embedded descriptors found");
        Console.WriteLine($"{source}: {byName.Count} descriptors ({occurrences} occurrences)");
        return byName.Values.OrderBy(b => b.Name, StringComparer.Ordinal).ToList();
    }

    private static bool IsProtoName(byte[] d, int start, int len)
    {
        const string suffix = ".proto";
        if (len <= suffix.Length) return false;
        for (int k = 0; k < len; k++)
        {
            byte c = d[start + k];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '/' || c == '.' || c == '-';
            if (!ok) return false;
        }
        for (int k = 0; k < suffix.Length; k++)
            if (d[start + len - suffix.Length + k] != suffix[k]) return false;
        return true;
    }

    private static bool TryVarint(byte[] b, ref int i, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (i < b.Length)
        {
            byte c = b[i++];
            value |= (ulong)(c & 0x7F) << shift;
            if (c < 0x80) return true;
            shift += 7;
            if (shift > 63) return false;
        }
        return false;
    }

    /// <summary>End offset of the FileDescriptorProto that starts at <paramref name="start"/> (a second field 1 starts the next file).</summary>
    private static int WalkTopLevel(byte[] b, int start)
    {
        int i = start, n = b.Length;
        while (i < n)
        {
            int j = i;
            if (!TryVarint(b, ref j, out var tag)) break;
            int f = (int)(tag >> 3), w = (int)(tag & 7);
            if (f < 1 || f > 12) break;
            if (f == 1 && i != start) break;
            if (f == 10 || f == 11)
            {
                if (w != 0) break;
                if (!TryVarint(b, ref j, out _)) break;
                i = j;
            }
            else
            {
                if (w != 2) break;
                if (!TryVarint(b, ref j, out var l)) break;
                if (l > (ulong)(n - j)) break;
                i = j + (int)l;
            }
        }
        return i;
    }

    public static byte[] FixOptions(byte[] blob) => WalkFix(blob, "File");

    private static byte[] WalkFix(byte[] b, string kind)
    {
        var o = new MemoryStream(b.Length + 16);
        int i = 0;
        while (i < b.Length)
        {
            if (!TryVarint(b, ref i, out var t)) throw new InvalidDataException("bad tag");
            int f = (int)(t >> 3), w = (int)(t & 7);
            byte[] body;
            if (w == 0)
            {
                int s = i;
                if (!TryVarint(b, ref i, out _)) throw new InvalidDataException("bad varint");
                body = b[s..i];
            }
            else if (w == 2)
            {
                if (!TryVarint(b, ref i, out var l) || l > (ulong)(b.Length - i)) throw new InvalidDataException("bad length");
                var val = b[i..(i + (int)l)];
                i += (int)l;
                if (Sub.TryGetValue(kind, out var map) && map.TryGetValue(f, out var subKind)) val = WalkFix(val, subKind);
                body = Concat(Enc((ulong)val.Length), val);
            }
            else if (w == 1) { body = b[i..(i + 8)]; i += 8; }
            else if (w == 5) { body = b[i..(i + 4)]; i += 4; }
            else throw new InvalidDataException($"unsupported wire type {w}");

            if (Known.TryGetValue(kind, out var known) && f < 1000)
            {
                if (!known.TryGetValue(f, out var kw) || kw != w)
                {
                    var key = (kind, f, w);
                    if (!AllowedShifts.Contains(key))
                        throw new InvalidOperationException($"New option field in {kind}: number {f}, wire type {w} collides with descriptor.proto and is not on the known list. Review it and add it to AllowedShifts.");
                    ShiftCounts[key] = ShiftCounts.GetValueOrDefault(key) + 1;
                    f += Shift;
                }
            }
            o.Write(Enc(((ulong)f << 3) | (uint)w));
            o.Write(body);
        }
        return o.ToArray();
    }

    private static byte[] Enc(ulong v)
    {
        var o = new List<byte>(5);
        while (true)
        {
            byte c = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) o.Add((byte)(c | 0x80));
            else { o.Add(c); return o.ToArray(); }
        }
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }
}
