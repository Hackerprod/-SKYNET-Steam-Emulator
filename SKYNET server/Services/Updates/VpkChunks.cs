using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

/// <summary>
/// The MD5 checksums a VPK v2 directory file (<c>pak01_dir.vpk</c>) carries for the byte ranges of its archives (<c>pak01_NNN.vpk</c>). Steam
/// verifies those archives against them, so they describe the files as Steam left them. Only the facts the indexer needs are kept: per archive,
/// the range at an offset and its MD5.
/// </summary>
public sealed class VpkDirectory
{
    private const uint Signature = 0x55AA1234;
    private const int HeaderSize = 28;
    private const long MaxFile = 256L * 1024 * 1024;
    private const int MaxSection = 64 * 1024 * 1024;
    private const int EntrySize = 28;

    public sealed record Range(uint Length, byte[] Md5);

    private VpkDirectory(Dictionary<int, Dictionary<uint, Range>> archives, Dictionary<int, long> extent)
    {
        Archives = archives;
        Extent = extent;
    }

    /// <summary>Archive number to (offset to range). A range listed twice at one offset is ambiguous and left out.</summary>
    public Dictionary<int, Dictionary<uint, Range>> Archives { get; }

    /// <summary>Archive number to the end of its last range: the size the directory implies for the file.</summary>
    public Dictionary<int, long> Extent { get; }

    public static long MaxDirectoryBytes => MaxFile;

    /// <summary>Parses and verifies (the tree and the archive checksum section against the directory's own MD5s). On any doubt it returns false with a reason.</summary>
    public static bool TryParse(byte[] data, out VpkDirectory? directory, out string reason)
    {
        directory = null;
        reason = string.Empty;
        if (data.Length < HeaderSize)
        {
            reason = "truncated header";
            return false;
        }

        var span = data.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(span) != Signature || BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4)) != 2)
        {
            reason = "not a VPK v2 directory";
            return false;
        }

        long tree = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8));
        long fileData = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12));
        long sums = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(16));
        long other = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(20));
        var sumsStart = HeaderSize + tree + fileData;
        var otherStart = sumsStart + sums;
        if (sums % EntrySize != 0 || sums > MaxSection || other < 32 || otherStart + other > data.Length)
        {
            reason = "sections do not fit the file";
            return false;
        }

        var treeHash = MD5.HashData(span.Slice(HeaderSize, (int)tree));
        var sumsHash = MD5.HashData(span.Slice((int)sumsStart, (int)sums));
        if (!span.Slice((int)otherStart, 16).SequenceEqual(treeHash) || !span.Slice((int)otherStart + 16, 16).SequenceEqual(sumsHash))
        {
            reason = "checksums of the directory do not match";
            return false;
        }

        var archives = new Dictionary<int, Dictionary<uint, Range>>();
        var extent = new Dictionary<int, long>();
        var ambiguous = new HashSet<(int, uint)>();
        for (var at = (int)sumsStart; at < sumsStart + sums; at += EntrySize)
        {
            var archiveField = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(at));
            if (archiveField > 0xFFFF)
            {
                // Entries carrying the 0x10000 flag (about half of the game's archives) do not describe the MD5 of the chunk at that offset of that archive
                // (checked on the real directory); nothing is known about what they hash, so their archives are always read.
                continue;
            }

            var archive = (int)archiveField;
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(at + 4));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(at + 8));
            if (length == 0)
            {
                continue;
            }

            if (!archives.TryGetValue(archive, out var ranges))
            {
                archives[archive] = ranges = new Dictionary<uint, Range>();
            }

            extent[archive] = Math.Max(extent.GetValueOrDefault(archive), (long)offset + length);
            if (ambiguous.Contains((archive, offset)))
            {
                continue;
            }

            if (ranges.ContainsKey(offset))
            {
                ranges.Remove(offset);
                ambiguous.Add((archive, offset));
                continue;
            }

            ranges[offset] = new Range(length, span.Slice(at + 12, 16).ToArray());
        }

        directory = new VpkDirectory(archives, extent);
        return true;
    }
}

/// <summary>
/// What an index run learned about the archives of one game: per archive file, its size and for every 1 MiB chunk the MD5 of the content that was read
/// and the SHA-256 the index published for it. A server-private file next to the index (never part of the manifest). The next run reuses a chunk's
/// SHA-256 when the (new) VPK directory lists the same MD5 for that chunk of a file of the same size.
/// </summary>
public sealed class VpkCache
{
    private const int Format = 1;
    private const long MaxGzipBytes = 64L * 1024 * 1024;
    private const long MaxJsonBytes = 512L * 1024 * 1024;

    public sealed record Entry(long Size, byte[] Md5, byte[] Sha);

    public Dictionary<string, Entry> Files { get; } = new(StringComparer.Ordinal);

    public static bool Valid(Entry entry)
    {
        var count = ContentHasher.ChunkCount(entry.Size);
        return entry.Size > 0 && entry.Md5.Length == count * 16 && entry.Sha.Length == count * ContentHasher.HashSize;
    }

    /// <summary>The cache at <paramref name="path"/>; null when it is missing, unreadable, from another format or damaged in any way (the caller reads everything).</summary>
    public static VpkCache? Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxGzipBytes)
            {
                return null;
            }

            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var limited = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                limited.Write(buffer, 0, n);
                if (limited.Length > MaxJsonBytes)
                {
                    return null;
                }
            }

            using var doc = JsonDocument.Parse(limited.ToArray());
            var root = doc.RootElement;
            if (root.GetProperty("v").GetInt32() != Format || root.GetProperty("chunkSize").GetInt32() != ContentHasher.ChunkSize)
            {
                return null;
            }

            var cache = new VpkCache();
            foreach (var f in root.GetProperty("files").EnumerateArray())
            {
                var entry = new Entry(f.GetProperty("s").GetInt64(), Convert.FromBase64String(f.GetProperty("m").GetString()!), Convert.FromBase64String(f.GetProperty("h").GetString()!));
                if (!Valid(entry) || !cache.Files.TryAdd(f.GetProperty("n").GetString()!, entry))
                {
                    return null;
                }
            }

            return cache;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // whatever is wrong with the file (a null field, a wrong type, bad base64, a damaged gzip): there is no cache

            return null;
        }
    }

    /// <summary>Writes the cache whole (temporary file, then a move): a reader never sees half of one.</summary>
    public void Save(string path)
    {
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
        using (var w = new Utf8JsonWriter(gzip))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Format);
            w.WriteNumber("chunkSize", ContentHasher.ChunkSize);
            w.WriteStartArray("files");
            foreach (var pair in Files.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject();
                w.WriteString("n", pair.Key);
                w.WriteNumber("s", pair.Value.Size);
                w.WriteString("m", Convert.ToBase64String(pair.Value.Md5));
                w.WriteString("h", Convert.ToBase64String(pair.Value.Sha));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        File.Move(temp, path, overwrite: true);
    }
}
