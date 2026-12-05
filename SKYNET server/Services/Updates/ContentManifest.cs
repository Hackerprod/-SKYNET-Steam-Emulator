using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

/// <summary>One file of the manifest: relative path, size, the server's mtime (cache and drift check only) and the 32-byte hash of every 1 MiB chunk.</summary>
public sealed class ContentFile
{
    public ContentFile(string path, long size, long mtimeTicks, int flags, byte[] chunks)
    {
        Path = path;
        Size = size;
        MtimeTicks = mtimeTicks;
        Flags = flags;
        Chunks = chunks;
        Hash = ContentHasher.FileHash(chunks);
    }

    public string Path { get; }
    public long Size { get; }
    public long MtimeTicks { get; }
    public int Flags { get; }
    public byte[] Chunks { get; }
    public byte[] Hash { get; }
    public string HashHex => ContentHasher.Hex(Hash);
}

/// <summary>
/// The published description of a game folder. Own format: SHA-256 per 1 MiB chunk. The manifest id covers what a client must end up with
/// (app, chunk size, paths, sizes, flags, hashes) and nothing about the server (no mtime, no index time, no build), so indexing the same
/// content twice gives the same id.
/// </summary>
public sealed class ContentManifest
{
    public const int Version = 1;
    public const int MaxFiles = 2_000_000;

    public ContentManifest(uint appId, string buildId, uint clientVersion, string versionDate, DateTime indexedUtc, IReadOnlyList<ContentFile> files)
    {
        AppId = appId;
        BuildId = buildId;
        ClientVersion = clientVersion;
        VersionDate = versionDate;
        IndexedUtc = indexedUtc;
        Files = files;
        ByPath = new Dictionary<string, ContentFile>(files.Count, StringComparer.Ordinal);
        foreach (var file in files)
        {
            ByPath[file.Path] = file;
            TotalBytes += file.Size;
            LargestFile = Math.Max(LargestFile, file.Size);
        }

        ManifestId = ComputeId(appId, files);
    }

    public uint AppId { get; }
    public string BuildId { get; }
    public uint ClientVersion { get; }
    public string VersionDate { get; }
    public DateTime IndexedUtc { get; }
    public IReadOnlyList<ContentFile> Files { get; }
    public Dictionary<string, ContentFile> ByPath { get; }
    public string ManifestId { get; }
    public long TotalBytes { get; }
    public long LargestFile { get; }

    public static string ComputeId(uint appId, IReadOnlyList<ContentFile> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Put(string text) => sha.AppendData(Encoding.UTF8.GetBytes(text));

        Put("skynet-content-v1\n" + appId.ToString(CultureInfo.InvariantCulture) + "\n" + ContentHasher.ChunkSize.ToString(CultureInfo.InvariantCulture) + "\n");
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            Put(file.Path + "\0" + file.Size.ToString(CultureInfo.InvariantCulture) + "\0" + file.Flags.ToString(CultureInfo.InvariantCulture) + "\0" + file.HashHex + "\n");
        }

        return ContentHasher.Hex(sha.GetHashAndReset()).Substring(0, 16);
    }

    /// <summary>The manifest as UTF-8 JSON (the shape documented with the API).</summary>
    public byte[] ToJson()
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", Version);
            w.WriteNumber("appId", AppId);
            w.WriteString("buildId", BuildId);
            w.WriteNumber("clientVersion", ClientVersion);
            w.WriteString("versionDate", VersionDate);
            w.WriteString("manifestId", ManifestId);
            w.WriteNumber("chunkSize", ContentHasher.ChunkSize);
            w.WriteString("hash", "sha256");
            w.WriteNumber("totalBytes", TotalBytes);
            w.WriteNumber("fileCount", Files.Count);
            w.WriteString("indexedUtc", IndexedUtc.ToString("o", CultureInfo.InvariantCulture));
            w.WriteStartArray("files");
            foreach (var file in Files)
            {
                w.WriteStartObject();
                w.WriteString("p", file.Path);
                w.WriteNumber("s", file.Size);
                w.WriteNumber("m", file.MtimeTicks);
                w.WriteNumber("f", file.Flags);
                w.WriteString("h", file.HashHex);
                w.WriteString("c", Convert.ToBase64String(file.Chunks));
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.ToArray();
    }

    public byte[] ToGzip()
    {
        var json = ToJson();
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(json, 0, json.Length);
        }

        return output.ToArray();
    }

    public static bool TryParseGzip(byte[] gzip, long maxJsonBytes, out ContentManifest? manifest, out string error)
    {
        manifest = null;
        try
        {
            using var input = new MemoryStream(gzip);
            using var zip = new GZipStream(input, CompressionMode.Decompress);
            using var json = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = zip.Read(buffer, 0, buffer.Length)) > 0)
            {
                json.Write(buffer, 0, read);
                if (json.Length > maxJsonBytes)
                {
                    error = "the manifest is too large";
                    return false;
                }
            }

            return TryParse(json.ToArray(), out manifest, out error);
        }
        catch (InvalidDataException)
        {
            error = "the manifest is not valid gzip";
            return false;
        }
    }

    /// <summary>Parses and fully validates a manifest: every path through the shared rules, every chunk list matching its size, the stored id matching the recomputed one.</summary>
    public static bool TryParse(byte[] json, out ContentManifest? manifest, out string error)
    {
        manifest = null;
        error = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) || v.GetInt32() != Version
                || !root.TryGetProperty("chunkSize", out var chunkSize) || chunkSize.GetInt32() != ContentHasher.ChunkSize
                || !root.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array || filesElement.GetArrayLength() > MaxFiles)
            {
                error = "unsupported manifest";
                return false;
            }

            var files = new List<ContentFile>(filesElement.GetArrayLength());
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in filesElement.EnumerateArray())
            {
                var path = item.GetProperty("p").GetString() ?? string.Empty;
                var size = item.GetProperty("s").GetInt64();
                var chunks = Convert.FromBase64String(item.GetProperty("c").GetString() ?? string.Empty);
                if (!ContentPathRules.IsValidRelative(path) || size < 0 || chunks.Length != ContentHasher.ChunkCount(size) * ContentHasher.HashSize || !seen.Add(path))
                {
                    error = "the manifest holds an invalid or repeated path or a bad chunk list";
                    return false;
                }

                var file = new ContentFile(path, size, item.GetProperty("m").GetInt64(), item.GetProperty("f").GetInt32(), chunks);
                if (!string.Equals(file.HashHex, item.GetProperty("h").GetString(), StringComparison.Ordinal))
                {
                    error = "a file hash does not match its chunks";
                    return false;
                }

                files.Add(file);
            }

            var appId = root.GetProperty("appId").GetUInt32();
            var parsed = new ContentManifest(appId, root.GetProperty("buildId").GetString() ?? string.Empty, root.GetProperty("clientVersion").GetUInt32(),
                root.GetProperty("versionDate").GetString() ?? string.Empty,
                DateTime.Parse(root.GetProperty("indexedUtc").GetString() ?? string.Empty, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), files);
            if (!string.Equals(parsed.ManifestId, root.GetProperty("manifestId").GetString(), StringComparison.Ordinal))
            {
                error = "the manifest id does not match its content";
                return false;
            }

            manifest = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            error = "the manifest could not be read";
            return false;
        }
    }
}
