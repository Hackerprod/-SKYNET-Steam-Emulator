using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SKYNET.Client.Services.Updates;

/// <summary>
/// Which 1 MiB chunks of each staging file were verified, so an interrupted update resumes in place. The map is only a hint: every chunk it
/// claims is hashed again against the current manifest before it is trusted, which is also what makes A->B->C resumes safe.
/// </summary>
internal sealed class ApplyJournal
{
    private sealed class Part { public string Path = ""; public long Size; public bool[] Map = new bool[0]; }

    private readonly Dictionary<string, Part> _parts = new();
    private readonly string _file;
    private readonly System.Diagnostics.Stopwatch _since = System.Diagnostics.Stopwatch.StartNew();
    private int _dirty;

    public ApplyJournal(string root) { _file = Path.Combine(InstallRecord.Folder(root), "journal.json"); }

    public static string PartId(string relPath)
    {
        using var sha = SHA256.Create();
        var h = sha.ComputeHash(Encoding.UTF8.GetBytes(relPath.ToLowerInvariant()));
        return ContentHashHex(h, 8);
    }

    private static string ContentHashHex(byte[] h, int n)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < n; i++) sb.Append(h[i].ToString("x2"));
        return sb.ToString();
    }

    public void Load()
    {
        _parts.Clear();
        try
        {
            var info = new FileInfo(_file);
            if (!info.Exists || info.Length > 256L * 1024 * 1024) return;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_file));
            if (!doc.RootElement.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return;
            foreach (var p in parts.EnumerateArray())
            {
                var path = p.GetProperty("p").GetString() ?? "";
                var bits = Convert.FromBase64String(p.GetProperty("b").GetString() ?? "");
                var map = new bool[bits.Length * 8];
                for (var i = 0; i < map.Length; i++) map[i] = (bits[i / 8] & (1 << (i % 8))) != 0;
                _parts[PartId(path)] = new Part { Path = path, Size = p.GetProperty("s").GetInt64(), Map = map };
            }
        }
        catch (Exception) { _parts.Clear(); }
    }

    /// <summary>The live map of a file's chunks (what the journal claims verified), sized to <paramref name="count"/>; all false when unknown.</summary>
    public bool[] Map(string relPath, long size, int count)
    {
        var id = PartId(relPath);
        var map = new bool[count];
        if (_parts.TryGetValue(id, out var old)) Array.Copy(old.Map, map, Math.Min(count, old.Map.Length));
        _parts[id] = new Part { Path = relPath, Size = size, Map = map };
        _dirty++;
        return map;
    }

    /// <summary>One more chunk was verified.</summary>
    public void Touch() => _dirty++;

    public void Remove(string relPath)
    {
        if (_parts.Remove(PartId(relPath))) _dirty++;
    }

    public bool Knows(string id) => _parts.ContainsKey(id);

    /// <summary>Saves when 16 chunks changed or 2 s passed since the last save (or when forced).</summary>
    public void Flush(bool force)
    {
        if (_dirty == 0 || (!force && _dirty < 16 && _since.ElapsedMilliseconds < 2000)) return;
        try
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("v", 1);
                w.WriteStartArray("parts");
                foreach (var p in _parts.Values)
                {
                    w.WriteStartObject();
                    w.WriteString("p", p.Path);
                    w.WriteNumber("s", p.Size);
                    var bits = new byte[(p.Map.Length + 7) / 8];
                    for (var i = 0; i < p.Map.Length; i++) if (p.Map[i]) bits[i / 8] |= (byte)(1 << (i % 8));
                    w.WriteString("b", Convert.ToBase64String(bits));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            InstallRecord.AtomicWrite(_file, ms.ToArray());
            _dirty = 0;
            _since.Restart();
        }
        catch (Exception) { /* a missed save only costs a re-check of the staging file */ }
    }
}
