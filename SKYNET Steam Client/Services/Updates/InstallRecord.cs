using System.Text.Json;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

internal sealed class InstallHeader
{
    public string ManifestId { get; set; } = "";
    public uint ClientVersion { get; set; }
    public ulong BuildId { get; set; }
    public uint FromVersion { get; set; }
    /// <summary>clean, updating (resumable) or needs-repair.</summary>
    public string State { get; set; } = "clean";
    public string UpdatedUtc { get; set; } = "";
    /// <summary>What an unfinished update is heading for; the fields above keep describing the last finished state.</summary>
    public string TargetManifestId { get; set; } = "";
    public uint TargetVersion { get; set; }
    /// <summary>The files are the server's version but Steam's state file does not say so yet: the next UPDATE finishes that step.</summary>
    public bool SteamPending { get; set; }
}

/// <summary>
/// The launcher's own record under the update root: <c>.skynet-update\install.json</c> (small header) and <c>files.json</c> (the files of the last
/// applied manifest, used to delete only what an earlier update installed). Absent or unreadable simply means "no record".
/// </summary>
internal static class InstallRecord
{
    public const string FolderName = ".skynet-update";
    private const long MaxHeaderBytes = 1024 * 1024;
    private const long MaxFilesBytes = 512L * 1024 * 1024;

    public static string Folder(string root) => Path.Combine(root, FolderName);

    /// <summary>Why the game should not start (an update begun here was not finished), or null.</summary>
    public static string? UnfinishedMessage(string exePath)
    {
        try
        {
            var root = UpdateLayout.FindRoot(exePath);
            var state = root == null ? null : ReadHeader(root)?.State;
            if (state == "updating") return "The update from the server was not finished, so the game files are a mix of two versions." + Environment.NewLine + "Open the game's settings and press UPDATE to finish it, or launch anyway at your own risk.";
            if (state == "needs-repair") return "A file could not be restored after a failed update, so the game needs a repair." + Environment.NewLine + "Open the game's settings and press UPDATE to repair it, or launch anyway at your own risk.";
        }
        catch (Exception) { }
        return null;
    }

    public static string? ReadManifestId(string root) => ReadHeader(root)?.ManifestId;

    public static InstallHeader? ReadHeader(string root)
    {
        try
        {
            var path = Path.Combine(Folder(root), "install.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxHeaderBytes) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var h = new InstallHeader();
            if (r.TryGetProperty("manifestId", out var id) && id.ValueKind == JsonValueKind.String) h.ManifestId = id.GetString() ?? "";
            if (r.TryGetProperty("clientVersion", out var cv) && cv.ValueKind == JsonValueKind.Number && cv.TryGetUInt32(out var v)) h.ClientVersion = v;
            if (r.TryGetProperty("fromVersion", out var fv) && fv.ValueKind == JsonValueKind.Number && fv.TryGetUInt32(out var f)) h.FromVersion = f;
            if (r.TryGetProperty("buildId", out var bi) && bi.ValueKind == JsonValueKind.Number && bi.TryGetUInt64(out var b)) h.BuildId = b;
            if (r.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String) h.State = st.GetString() ?? "clean";
            if (r.TryGetProperty("targetManifestId", out var tm) && tm.ValueKind == JsonValueKind.String) h.TargetManifestId = tm.GetString() ?? "";
            if (r.TryGetProperty("targetVersion", out var tv) && tv.ValueKind == JsonValueKind.Number && tv.TryGetUInt32(out var t)) h.TargetVersion = t;
            if (r.TryGetProperty("steamPending", out var sp) && (sp.ValueKind == JsonValueKind.True || sp.ValueKind == JsonValueKind.False)) h.SteamPending = sp.GetBoolean();
            if (r.TryGetProperty("updatedUtc", out var u) && u.ValueKind == JsonValueKind.String) h.UpdatedUtc = u.GetString() ?? "";
            return h;
        }
        catch (Exception) { return null; }
    }

    public static void WriteHeader(string root, uint appId, InstallHeader h)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteNumber("appId", appId);
            w.WriteString("manifestId", h.ManifestId);
            w.WriteNumber("clientVersion", h.ClientVersion);
            w.WriteNumber("buildId", h.BuildId);
            w.WriteNumber("fromVersion", h.FromVersion);
            w.WriteString("state", h.State);
            w.WriteString("targetManifestId", h.TargetManifestId);
            w.WriteNumber("targetVersion", h.TargetVersion);
            w.WriteBoolean("steamPending", h.SteamPending);
            w.WriteString("updatedUtc", h.UpdatedUtc);
            w.WriteEndObject();
        }
        AtomicWrite(Path.Combine(Folder(root), "install.json"), ms.ToArray());
    }

    /// <summary>One row of files.json: what a file looked like when the launcher last verified it. Fp is null for a row without a content fingerprint (never trusted).</summary>
    internal readonly struct RecordRow
    {
        public RecordRow(long size, long ticks, string? fp) { Size = size; Ticks = ticks; Fp = fp; }
        public long Size { get; }
        public long Ticks { get; }
        public string? Fp { get; }
    }

    /// <summary>
    /// The rows of files.json. Rows are [path, size, ticks] or [path, size, ticks, fp]; a row whose fp is not exactly 32 hex characters is read as one
    /// without fp. Anything else (another length, a wrong type, a repeated path, text that is not a JSON array) means there is no usable record.
    /// </summary>
    public static Dictionary<string, RecordRow>? ReadRecord(string root)
    {
        try
        {
            var path = Path.Combine(Folder(root), "files.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFilesBytes) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var map = new Dictionary<string, RecordRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array) return null;
                var n = item.GetArrayLength();
                if (n != 3 && n != 4) return null;
                if (item[0].ValueKind != JsonValueKind.String || item[1].ValueKind != JsonValueKind.Number || item[2].ValueKind != JsonValueKind.Number) return null;
                string? fp = null;
                if (n == 4)
                {
                    if (item[3].ValueKind != JsonValueKind.String) return null;
                    var t = item[3].GetString() ?? "";
                    if (IsFingerprint(t)) fp = t;
                }
                var key = item[0].GetString() ?? "";
                if (map.ContainsKey(key)) return null;
                map[key] = new RecordRow(item[1].GetInt64(), item[2].GetInt64(), fp);
            }
            return map;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// The rows for the files of a manifest: a file with a verified stamp gets its fingerprint (only when the stamp passes the racy rule), any other existing file a
    /// row without one (so a later update still knows it may delete it). Rows of <paramref name="carry"/> for paths the manifest does not list are kept as they were.
    /// </summary>
    internal static List<(string Path, long Size, long Ticks, string? Fp)> VerifiedRows(string root, IEnumerable<ManifestFile> files, IReadOnlyDictionary<string, (long Size, long Ticks)> stats,
        IReadOnlyDictionary<string, long> verifiedAt, IReadOnlyDictionary<string, RecordRow>? carry)
    {
        var list = new List<(string, long, long, string?)>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            listed.Add(f.Path);
            if (stats.TryGetValue(f.Path, out var st))
            {
                var ok = verifiedAt.TryGetValue(f.Path, out var at) && UpdatePlanner.Recordable(st.Ticks, at);
                list.Add((f.Path, st.Size, st.Ticks, ok ? f.Fingerprint : null));
                continue;
            }
            if (!ContentPathRules.TryResolve(root, f.Path, out var path)) continue;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists) list.Add((f.Path, fi.Length, fi.LastWriteTimeUtc.Ticks, null));
            }
            catch (Exception) { }
        }
        if (carry != null)
            foreach (var kv in carry)
                if (!listed.Contains(kv.Key)) list.Add((kv.Key, kv.Value.Size, kv.Value.Ticks, kv.Value.Fp));
        return list;
    }

    /// <summary>
    /// The record, only when it may vouch for files: it is readable and holds at least one fingerprint, and the header is absent, clean or (with
    /// <paramref name="allowUpdating"/>) an interrupted update. An install that needs repair, or whose header exists but cannot be read, has none.
    /// </summary>
    public static Dictionary<string, RecordRow>? ReadTrusted(string root, bool allowUpdating)
    {
        var h = ReadHeader(root);
        if (h == null ? File.Exists(Path.Combine(Folder(root), "install.json")) : (h.State != "clean" && !(allowUpdating && h.State == "updating"))) return null;
        var rec = ReadRecord(root);
        return rec != null && rec.Values.Any(r => r.Fp != null) ? rec : null;
    }

    /// <summary>
    /// <c>observed.json</c>: paths whose rows were written by a check (or by the record-less all-match run) rather than by an update, so the launcher did not install them and never
    /// deletes them. Missing file: none. Present but unreadable: null (the caller deletes nothing). An earlier launcher ignores the file and reads no 4-item row, so it deletes nothing either.
    /// </summary>
    public static HashSet<string>? ReadObserved(string root)
    {
        var path = Path.Combine(Folder(root), "observed.json");
        try
        {
            if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) return null;
                set.Add(item.GetString() ?? "");
            }
            return set;
        }
        catch (Exception) { return null; }
    }

    public static void WriteObserved(string root, IEnumerable<string> paths)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var p in paths) w.WriteStringValue(p);
            w.WriteEndArray();
        }
        AtomicWrite(Path.Combine(Folder(root), "observed.json"), ms.ToArray());
    }

    /// <summary>
    /// Saves rows learned by a check: every path is marked observed (never deleted by the launcher) except a path an earlier update recorded
    /// (it had a row and was not marked), which keeps its meaning. The marks go first, so a cut never leaves unmarked rows.
    /// </summary>
    internal static void SaveObservedRows(string root, List<(string Path, long Size, long Ticks, string? Fp)> rows)
    {
        var prev = ReadRecord(root);
        var prevObs = ReadObserved(root);
        WriteObserved(root, rows.Select(r => r.Path).Where(p => !(prev != null && prevObs != null && prev.ContainsKey(p) && !prevObs.Contains(p))));
        WriteFiles(root, rows);
    }

    public static bool IsFingerprint(string t)
    {
        if (t.Length != 32) return false;
        foreach (var c in t) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        return true;
    }

    /// <summary>Relative path -> (size, mtime ticks) of the last applied manifest; null when there is no usable record.</summary>
    public static Dictionary<string, (long Size, long Ticks)>? ReadFiles(string root)
    {
        var rec = ReadRecord(root);
        if (rec == null) return null;
        var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in rec) map[kv.Key] = (kv.Value.Size, kv.Value.Ticks);
        return map;
    }

    public static void WriteFiles(string root, IEnumerable<(string Path, long Size, long Ticks)> files)
        => WriteFiles(root, files.Select(f => (f.Path, f.Size, f.Ticks, (string?)null)));

    public static void WriteFiles(string root, IEnumerable<(string Path, long Size, long Ticks, string? Fp)> files)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var f in files)
            {
                w.WriteStartArray();
                w.WriteStringValue(f.Path);
                w.WriteNumberValue(f.Size);
                w.WriteNumberValue(f.Ticks);
                if (f.Fp != null) w.WriteStringValue(f.Fp);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        AtomicWrite(Path.Combine(Folder(root), "files.json"), ms.ToArray());
    }

    /// <summary>Writes beside the target and swaps it in, so a cut never leaves a half-written record.</summary>
    public static void AtomicWrite(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data, 0, data.Length);
            fs.Flush(true);
        }
        if (File.Exists(path)) File.Replace(tmp, path, null, true);
        else File.Move(tmp, path);
    }
}
