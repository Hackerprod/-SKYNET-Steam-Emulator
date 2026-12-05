using System.Globalization;
using System.Text;

namespace SKYNET.Client.Services.Updates;

internal enum AcfPatchStatus { Patch, NoChange, Refused }

internal sealed class AcfPatch
{
    public AcfPatchStatus Status { get; set; }
    public string Text { get; set; } = "";
    /// <summary>English text of the refusal (logs, self-checks); <see cref="ReasonText"/> renders in the interface language.</summary>
    public string Reason => ReasonText.English;
    public LocText ReasonText { get; set; } = LocText.Literal("");
}

/// <summary>
/// Builds the new text of Steam's <c>appmanifest_570.acf</c> from the server's state of the served build. Only a closed list of values is
/// touched, in place (the rest of the file stays byte for byte); anything unexpected refuses and nothing is written:
/// StateFlags 4, UpdateResult 0, buildid, TargetBuildID 0, the byte counters 0, the StagedDepots block removed, manifest and size of the
/// depots the server publishes (each must already be in the file: none is added), SizeOnDisk = sum of all installed depot sizes, LastUpdated.
/// </summary>
internal static class SteamAcfPatcher
{
    private static readonly string[] ZeroKeys = { "TargetBuildID", "UpdateResult", "BytesToDownload", "BytesDownloaded", "StagingSize", "BytesToStage", "BytesStaged" };

    public static AcfPatch Compute(string original, SteamInfo steam, long lastUpdated)
    {
        // LastUpdated is the one value that changes every time: it is only set when something else changes, so a finished state is a fixed point
        var first = Build(original, steam, null);
        if (first.Status != AcfPatchStatus.Patch) return first;
        return Build(original, steam, lastUpdated);
    }

    private static int Count(AcfNode parent, string key)
    {
        if (key.Length == 0 || parent.Children == null) return 0;
        var n = 0;
        foreach (var c in parent.Children) if (string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    private sealed class Edit { public int Start, End; public string With = ""; }

    private static AcfPatch Refuse(string key, params object[] args) => new AcfPatch { Status = AcfPatchStatus.Refused, ReasonText = new LocText(key, args) };
    private static AcfPatch Refuse(LocText reason) => new AcfPatch { Status = AcfPatchStatus.Refused, ReasonText = reason };

    private static AcfPatch Build(string original, SteamInfo steam, long? lastUpdated)
    {
        if (original.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal)) return Refuse("Acf.Bom");
        if (!AcfText.TryParse(original, out var root) || root == null || !string.Equals(root.Key, "AppState", StringComparison.OrdinalIgnoreCase))
            return Refuse("Acf.Unreadable");
        var build = root.Child("buildid");
        var flags = root.Child("StateFlags");
        var depots = root.Child("InstalledDepots");
        if (build?.Value == null || flags?.Value == null || depots?.Children == null) return Refuse("Acf.NotGame");
        foreach (var key in new[] { "buildid", "StateFlags", "InstalledDepots", "StagedDepots", "SizeOnDisk", "LastUpdated" }.Concat(ZeroKeys))
            if (Count(root, key) > 1) return Refuse("Acf.RepeatsKey", key);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in depots.Children)
        {
            if (!seen.Add(d.Key.TrimStart('0'))) return Refuse("Acf.RepeatsDepot");
            if (Count(d, "manifest") > 1 || Count(d, "size") > 1) return Refuse("Acf.RepeatsDepotValue");
        }
        if (!ulong.TryParse(build.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var current)) return Refuse("Acf.NoBuild");
        if (current > steam.BuildId) return Refuse("Acf.Newer");

        var edits = new List<Edit>();
        void Set(AcfNode? node, string value)
        {
            if (node?.Value == null || node.Value == value) return;
            edits.Add(new Edit { Start = node.ValueStart, End = node.ValueEnd, With = value });
        }

        Set(build, steam.BuildId.ToString(CultureInfo.InvariantCulture));
        Set(flags, "4");
        foreach (var key in ZeroKeys) Set(root.Child(key), "0");

        long total = 0;
        var served = new Dictionary<string, SteamDepotInfo>(StringComparer.Ordinal);
        foreach (var d in steam.Depots) served[d.Id] = d;
        var found = 0;
        foreach (var depot in depots.Children)
        {
            var manifest = depot.Child("manifest");
            var size = depot.Child("size");
            if (!depot.IsBlock || manifest?.Value == null || size?.Value == null) return Refuse("Acf.DepotUnreadable");
            if (served.TryGetValue(depot.Key.TrimStart('0'), out var s))
            {
                found++;
                Set(manifest, s.Manifest);
                Set(size, s.Size.ToString(CultureInfo.InvariantCulture));
                total += s.Size;
            }
            else
            {
                if (!long.TryParse(size.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var own)) return Refuse("Acf.DepotSize");
                total += own; // a depot the server does not have (a DLC) stays as it is
            }
        }
        if (found != served.Count) return Refuse("Acf.DepotsMissing", served.Count - found);

        Set(root.Child("SizeOnDisk"), total.ToString(CultureInfo.InvariantCulture));
        if (lastUpdated != null) Set(root.Child("LastUpdated"), lastUpdated.Value.ToString(CultureInfo.InvariantCulture));

        var staged = root.Child("StagedDepots");
        if (staged != null)
        {
            // the whole lines of the block go: from the start of the key's line to the end of the closing brace's line
            var start = staged.KeyStart;
            while (start > 0 && (original[start - 1] == ' ' || original[start - 1] == '\t')) start--;
            var end = staged.End;
            var probe = end;
            while (probe < original.Length && (original[probe] == ' ' || original[probe] == '\t')) probe++;
            if (probe < original.Length && original[probe] == '\r') probe++;
            if (probe < original.Length && original[probe] == '\n') { end = probe + 1; }
            else if (probe >= original.Length) end = probe;
            if (start > 0 && original[start - 1] != '\n') start = staged.KeyStart; // something else shares the line: only the block itself
            edits.Add(new Edit { Start = start, End = end, With = "" });
        }

        if (edits.Count == 0) return new AcfPatch { Status = AcfPatchStatus.NoChange, Text = original };
        edits.Sort((x, y) => y.Start.CompareTo(x.Start));
        var sb = new StringBuilder(original);
        var lastStart = int.MaxValue;
        foreach (var e in edits)
        {
            if (e.End > lastStart) return Refuse("Acf.NotPatchable");
            sb.Remove(e.Start, e.End - e.Start).Insert(e.Start, e.With);
            lastStart = e.Start;
        }
        var text = sb.ToString();
        var check = Validate(original, text, steam, total);
        return check != null ? Refuse(check) : new AcfPatch { Status = AcfPatchStatus.Patch, Text = text };
    }

    /// <summary>The new text must parse, differ from the old one only at the allowed values (and the removed block) and have a SizeOnDisk equal to the depot sizes.</summary>
    private static LocText? Validate(string before, string after, SteamInfo steam, long total)
    {
        if (!AcfText.TryParse(before, out var a) || !AcfText.TryParse(after, out var b) || a == null || b == null) return new LocText("Acf.NoParse");
        var fa = new Dictionary<string, string>(); var fb = new Dictionary<string, string>();
        AcfText.Flatten(a, "", fa); AcfText.Flatten(b, "", fb);
        var allowed = new HashSet<string>(new[] { "buildid", "stateflags", "sizeondisk", "lastupdated" }, StringComparer.Ordinal);
        foreach (var k in ZeroKeys) allowed.Add(k.ToLowerInvariant());
        foreach (var d in steam.Depots) { allowed.Add("installeddepots/" + d.Id + "/manifest"); allowed.Add("installeddepots/" + d.Id + "/size"); }
        foreach (var kv in fa)
        {
            var removed = kv.Key == "stageddepots" || kv.Key.StartsWith("stageddepots/", StringComparison.Ordinal);
            if (!fb.TryGetValue(kv.Key, out var now)) { if (!removed) return new LocText("Acf.ValueMissing"); continue; }
            if (now != kv.Value && !allowed.Contains(AllowedKey(kv.Key))) return new LocText("Acf.ValueOutside");
        }
        foreach (var kv in fb) if (!fa.ContainsKey(kv.Key)) return new LocText("Acf.ValueAdded");
        if (!fb.TryGetValue("sizeondisk", out var sod) || sod != total.ToString(CultureInfo.InvariantCulture)) { if (fa.ContainsKey("sizeondisk")) return new LocText("Acf.SizeMismatch"); }
        return null;
    }

    private static string AllowedKey(string flatKey)
    {
        // depot ids are compared without leading zeros
        if (!flatKey.StartsWith("installeddepots/", StringComparison.Ordinal)) return flatKey;
        var parts = flatKey.Split('/');
        if (parts.Length == 3) parts[1] = parts[1].TrimStart('0');
        return string.Join("/", parts);
    }
}

internal enum AcfWriteStatus { Written, NoChange, SteamOpen, Locked, Refused, Failed }

internal sealed class AcfWriteResult
{
    public AcfWriteStatus Status { get; set; }
    /// <summary>English text (logs, self-checks); <see cref="Text"/> renders in the interface language.</summary>
    public string Message => Text.English;
    public LocText Text { get; set; } = LocText.Literal("");
    public bool Ok => Status == AcfWriteStatus.Written || Status == AcfWriteStatus.NoChange;
}

/// <summary>
/// Writes Steam's state file: Steam must be closed (checked again right before the swap), a copy of the original is kept first, the new
/// file is written beside it and swapped in atomically, then read back; on any failure the original is put back.
/// </summary>
internal sealed class SteamAcfWriter
{
    public const int MaxBytes = 64 * 1024;
    private const int KeepBackups = 10;
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    private readonly Func<bool> _steamRunning;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string>? _hook;

    /// <param name="hook">Called at "tmp" (new file written beside the original) and "replaced" (swapped in); the self-check throws from it to cut the write.</param>
    public SteamAcfWriter(Func<bool> steamRunning, Func<DateTimeOffset> now, Action<string>? hook = null)
    {
        _steamRunning = steamRunning; _now = now; _hook = hook;
    }

    /// <summary>Reads the file for planning (no lock needed, nothing is written). Null when it cannot be read.</summary>
    public static string? ReadText(string acfPath)
    {
        try
        {
            using var s = new FileStream(acfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (s.Length > MaxBytes) return null;
            var bytes = new byte[s.Length];
            var n = 0;
            while (n < bytes.Length) { var r = s.Read(bytes, n, bytes.Length - n); if (r <= 0) return null; n += r; }
            return Latin1.GetString(bytes);
        }
        catch (Exception) { return null; }
    }

    public AcfPatch Plan(string acfPath, SteamInfo steam)
    {
        var text = ReadText(acfPath);
        if (text == null) return new AcfPatch { Status = AcfPatchStatus.Refused, ReasonText = new LocText("Acf.Unreadable") };
        return SteamAcfPatcher.Compute(text, steam, _now().ToUnixTimeSeconds());
    }

    public AcfWriteResult Write(string acfPath, string backupFolder, SteamInfo steam)
    {
        if (_steamRunning()) return Result(AcfWriteStatus.SteamOpen, "Acf.SteamRunning");
        byte[] original;
        try
        {
            // Steam keeps the file open at times: an exclusive open is the proof that nobody is using it
            using var s = new FileStream(acfPath, FileMode.Open, FileAccess.Read, FileShare.None);
            if (s.Length > MaxBytes) return Result(AcfWriteStatus.Refused, "Acf.TooLarge");
            original = new byte[s.Length];
            var n = 0;
            while (n < original.Length) { var r = s.Read(original, n, original.Length - n); if (r <= 0) return Result(AcfWriteStatus.Failed, "Acf.Lost"); n += r; }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Result(AcfWriteStatus.Locked, "Acf.InUse"); }

        var patch = SteamAcfPatcher.Compute(Latin1.GetString(original), steam, _now().ToUnixTimeSeconds());
        if (patch.Status == AcfPatchStatus.Refused) return Result(AcfWriteStatus.Refused, patch.ReasonText);
        if (patch.Status == AcfPatchStatus.NoChange) return Result(AcfWriteStatus.NoChange, "Acf.NoChange");
        var next = Latin1.GetBytes(patch.Text);

        var tmp = acfPath + ".skynet-tmp";
        string backup;
        try
        {
            Directory.CreateDirectory(backupFolder);
            backup = Path.Combine(backupFolder, Path.GetFileNameWithoutExtension(acfPath) + "." + _now().UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + ".acf");
            File.WriteAllBytes(backup, original);
            if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original)) return Result(AcfWriteStatus.Failed, "Acf.BackupNoVerify");
            Prune(backupFolder);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Result(AcfWriteStatus.Failed, "Acf.BackupFailed", ex.Message); }

        var swapped = false;
        try
        {
            File.WriteAllBytes(tmp, next);
            _hook?.Invoke("tmp");
            if (!File.ReadAllBytes(tmp).AsSpan().SequenceEqual(next)) throw new IOException("the new state file did not verify");
            if (_steamRunning()) return Result(AcfWriteStatus.SteamOpen, "Acf.StartedNow");
            File.Replace(tmp, acfPath, null, true);
            swapped = true;
            _hook?.Invoke("replaced");
            if (!File.ReadAllBytes(acfPath).AsSpan().SequenceEqual(next)) throw new IOException("the state file did not read back as written");
            return Result(AcfWriteStatus.Written, "Acf.Written");
        }
        catch (Exception ex) when (!(ex is OutOfMemoryException))
        {
            var restored = true;
            try { if (!File.Exists(acfPath) || !File.ReadAllBytes(acfPath).AsSpan().SequenceEqual(original)) { File.Copy(backup, acfPath, true); } }
            catch (Exception) { restored = false; }
            return swapped || !restored
                ? (restored ? Result(AcfWriteStatus.Failed, "Acf.Failed.Restored", ex.Message) : Result(AcfWriteStatus.Failed, "Acf.Failed.NotRestored", backup, ex.Message))
                : Result(AcfWriteStatus.Failed, "Acf.Failed.Plain", ex.Message);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
        }
    }

    private static AcfWriteResult Result(AcfWriteStatus s, string key, params object[] args) => new AcfWriteResult { Status = s, Text = new LocText(key, args) };
    private static AcfWriteResult Result(AcfWriteStatus s, LocText text) => new AcfWriteResult { Status = s, Text = text };

    private static void Prune(string folder)
    {
        try
        {
            var files = Directory.GetFiles(folder, "appmanifest_*.acf").OrderBy(f => f, StringComparer.Ordinal).ToList();
            for (var i = 0; i < files.Count - KeepBackups; i++) File.Delete(files[i]);
        }
        catch (Exception) { }
    }
}

/// <summary>Is Steam running? steam.exe and its steamwebhelper.exe helpers, in any session of this PC (the helpers outlive the main window for a few seconds).</summary>
internal static class SteamProbe
{
    public static bool IsRunning()
    {
        try
        {
            foreach (var name in new[] { "steam", "steamwebhelper" })
            {
                var list = System.Diagnostics.Process.GetProcessesByName(name);
                var any = list.Length > 0;
                foreach (var p in list) p.Dispose();
                if (any) return true;
            }
            return false;
        }
        catch (Exception) { return true; } // cannot tell: assume it is
    }
}
