using System.Text.Json;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

internal sealed class ManifestFile
{
    public ManifestFile(string path, long size, byte[] chunks) { Path = path; Size = size; Chunks = chunks; }
    public string Path { get; }
    public long Size { get; }
    public byte[] Chunks { get; }

    private string? _fp;
    /// <summary>The server's description of this file's content in 32 hex characters (SHA-256 of the chunk-hash list, first 16 bytes).</summary>
    public string Fingerprint
    {
        get
        {
            if (_fp != null) return _fp;
            byte[] h;
            using (var sha = System.Security.Cryptography.SHA256.Create()) h = sha.ComputeHash(Chunks);
            var sb = new System.Text.StringBuilder(32);
            for (var i = 0; i < 16; i++) sb.Append(h[i].ToString("x2"));
            return _fp = sb.ToString();
        }
    }
}

/// <summary>The server's content manifest as the launcher needs it. Every path goes through the shared rules; anything doubtful rejects the whole manifest.</summary>
internal sealed class ClientManifest
{
    public const int MaxFiles = 2_000_000;

    public string ManifestId { get; private set; } = "";
    public uint ClientVersion { get; private set; }
    public List<ManifestFile> Files { get; } = new();
    public long TotalBytes { get; private set; }

    /// <summary>A copy without the entries <paramref name="drop"/> selects (the exclusion rules); ids and version are kept.</summary>
    public ClientManifest Without(Func<ManifestFile, bool> drop)
    {
        var copy = new ClientManifest { ManifestId = ManifestId, ClientVersion = ClientVersion };
        foreach (var f in Files)
        {
            if (drop(f)) continue;
            copy.Files.Add(f);
            copy.TotalBytes += f.Size;
        }
        return copy;
    }

    public static bool TryParse(byte[] json, out ClientManifest? manifest, out string error)
    {
        manifest = null;
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) || v.GetInt32() != 1
                || !root.TryGetProperty("chunkSize", out var cs) || cs.GetInt32() != ContentHasher.ChunkSize
                || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > MaxFiles)
            {
                error = "unsupported manifest";
                return false;
            }

            var result = new ClientManifest
            {
                ManifestId = root.GetProperty("manifestId").GetString() ?? "",
                ClientVersion = root.TryGetProperty("clientVersion", out var cv) && cv.ValueKind == JsonValueKind.Number ? cv.GetUInt32() : 0
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in files.EnumerateArray())
            {
                var path = item.GetProperty("p").GetString() ?? "";
                var size = item.GetProperty("s").GetInt64();
                var chunks = Convert.FromBase64String(item.GetProperty("c").GetString() ?? "");
                if (!ContentPathRules.IsValidRelative(path) || size < 0 || chunks.Length != ContentHasher.ChunkCount(size) * ContentHasher.HashSize || !seen.Add(path))
                {
                    error = "the manifest holds an invalid or repeated path or a bad chunk list";
                    return false;
                }
                result.Files.Add(new ManifestFile(path, size, chunks));
                result.TotalBytes += size;
            }
            if (result.ManifestId.Length == 0) { error = "the manifest has no id"; return false; }
            manifest = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidOperationException || ex is KeyNotFoundException || ex is OverflowException)
        {
            error = "the manifest could not be read";
            return false;
        }
    }
}
