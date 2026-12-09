using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKYNET.Client.Services;

namespace SKYNET.Client.Diag;

/// <summary>Everything one bundle is made of (all text already redacted by the caller unless noted).</summary>
public sealed class BundleInput
{
    public string RunId = "", GameId = "", GameName = "", ExeFile = "";
    public uint AppId;
    public VerdictResult Verdict = new();
    public VerdictResult Worst = new();
    public List<string> Timeline = new();
    public int? ExitCode;
    public long AliveMs;
    public List<string> Samples = new();
    public List<string> WindowChanges = new();
    public List<string> HookLogTail = new();
    public string UgcTraceTail = "";
    public List<string> ConsoleTail = new();
    public string ServerNote = "";
    public DiagThresholds Thresholds = new();
    public string? Note;
}

/// <summary>
/// The local report folder `%AppData%\SKYNET\client\diagnostics\&lt;runId&gt;\`: verdict.json, run.json, steam_api.tail.log, ugc-trace.tail.log, console.tail.log, server.txt.
/// Caps per file; newest 5 bundles per game, 50 MB of bundle files in total, older ones deleted when a new one is written (no background sweeper). Memory dumps are not bundle files
/// (see <see cref="DiagDump"/>): they live in the `dumps` folder and are counted apart.
/// </summary>
public static class DiagBundles
{
    public const int MaxPerGame = 5;
    public const long MaxTotalBytes = 50L * 1024 * 1024;
    public const int VerdictCap = 32 * 1024, RunCap = 64 * 1024, HookTailCap = 128 * 1024, UgcCap = 64 * 1024, ConsoleCap = 64 * 1024, ServerCap = 2 * 1024;
    public const string DumpFolder = "dumps";

    /// <summary>Test seam: a check points the bundles at its own folder.</summary>
    public static string? RootOverride;
    /// <summary>Test seam: the total cap of the bundle files.</summary>
    public static long TotalCap = MaxTotalBytes;
    public static string RootDir => RootOverride ?? Path.Combine(ConfigStore.RootDir, "diagnostics");
    public static string RunDir(string runId) => Path.Combine(RootDir, runId);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Write(BundleInput b)
    {
        var dir = RunDir(b.RunId);
        Directory.CreateDirectory(dir);
        WriteCapped(Path.Combine(dir, "run.json"), RunJson(b), RunCap);
        WriteCapped(Path.Combine(dir, "verdict.json"), VerdictJson(b), VerdictCap);
        WriteCapped(Path.Combine(dir, "steam_api.tail.log"), string.Join("\r\n", b.HookLogTail) + (b.HookLogTail.Count > 0 ? "\r\n" : ""), HookTailCap, fromEnd: true);
        if (b.UgcTraceTail.Length > 0) WriteCapped(Path.Combine(dir, "ugc-trace.tail.log"), b.UgcTraceTail, UgcCap, fromEnd: true);
        if (b.ConsoleTail.Count > 0) WriteCapped(Path.Combine(dir, "console.tail.log"), string.Join("\r\n", b.ConsoleTail) + "\r\n", ConsoleCap, fromEnd: true);
        WriteCapped(Path.Combine(dir, "server.txt"), b.ServerNote, ServerCap);
        Retain(b.GameId, b.RunId);
        return dir;
    }

    private static void WriteCapped(string path, string text, int capBytes, bool fromEnd = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? "");
        if (bytes.Length > capBytes)
        {
            var cut = new byte[capBytes];
            Buffer.BlockCopy(bytes, fromEnd ? bytes.Length - capBytes : 0, cut, 0, capBytes);
            bytes = cut;
        }
        File.WriteAllBytes(path, bytes);
    }

    private static string VerdictJson(BundleInput b)
    {
        var o = new Dictionary<string, object?>
        {
            ["state"] = b.Verdict.State, ["confidence"] = b.Verdict.Confidence, ["summary"] = b.Verdict.Summary, ["final"] = b.Verdict.Final,
            ["evidence"] = b.Verdict.Evidence.Take(40).Select(x => DiagUtil.Truncate(x, 600)).ToList(),
            ["worstDuringRun"] = b.Worst.State, ["worstSummary"] = b.Worst.Summary,
            ["timeline"] = b.Timeline.Take(200).ToList(),
            ["thresholds"] = ThresholdsOf(b.Thresholds),
            ["note"] = "A verdict is a hypothesis built from the evidence listed, not a proof.",
        };
        if (b.Note != null) o["extra"] = b.Note;
        return JsonSerializer.Serialize(o, Json);
    }

    private static Dictionary<string, object> ThresholdsOf(DiagThresholds t) => new()
    {
        ["hungMs"] = t.HungMs, ["noGcMs"] = t.NoGcMs, ["noServerCount"] = t.NoServerCount, ["noServerWindowMs"] = t.NoServerWindowMs, ["sessionOkMs"] = t.SessionOkMs,
        ["ugcCount"] = t.UgcCount, ["ugcWindowMs"] = t.UgcWindowMs, ["stalledMs"] = t.StalledMs, ["stalledLogIdleMs"] = t.StalledLogIdleMs, ["stallGapMs"] = t.StallGapMs,
        ["hookSilentMs"] = t.HookSilentMs, ["earlyExitMs"] = t.EarlyExitMs, ["cpuIdlePercent"] = t.CpuIdlePercent,
    };

    private static string RunJson(BundleInput b)
    {
        string hook = "", launcher = "";
        try { hook = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SKYNET.Hook.dll")).FileVersion ?? ""; } catch { }
        try { launcher = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? ""; } catch { }
        var o = new Dictionary<string, object?>
        {
            ["gameId"] = b.GameId, ["game"] = b.GameName, ["appId"] = b.AppId, ["exe"] = b.ExeFile, ["hookVersion"] = hook, ["launcherVersion"] = launcher,
            ["os"] = Environment.OSVersion.Version.ToString(), ["logicalCpus"] = Environment.ProcessorCount, ["exitCode"] = b.ExitCode, ["aliveMs"] = b.AliveMs,
            ["samples"] = b.Samples.Take(360).ToList(), ["windowStateChanges"] = b.WindowChanges.Take(200).ToList(),
        };
        return JsonSerializer.Serialize(o, Json);
    }

    private static readonly Regex GameIdRx = new("\"gameId\":\\s*\"([^\"]*)\"", RegexOptions.Compiled);

    private static string? GameIdOf(string runDir)
    {
        try { var m = GameIdRx.Match(File.ReadAllText(Path.Combine(runDir, "run.json"))); return m.Success ? m.Groups[1].Value : null; } catch { return null; }
    }

    private static long SizeOf(string dir)
    {
        long n = 0;
        try { foreach (var f in Directory.GetFiles(dir)) n += new FileInfo(f).Length; } catch { }
        return n;
    }

    /// <summary>Newest <see cref="MaxPerGame"/> bundles of the game stay; then the oldest bundles of any game go until the total is within <see cref="MaxTotalBytes"/>. The bundle just written is never removed.</summary>
    public static void Retain(string gameId, string keepRunId)
    {
        try
        {
            if (!Directory.Exists(RootDir)) return;
            var all = Directory.GetDirectories(RootDir).Where(d => !string.Equals(Path.GetFileName(d), DumpFolder, StringComparison.OrdinalIgnoreCase))
                .Select(d => new { Dir = d, Name = Path.GetFileName(d), Time = Directory.GetLastWriteTimeUtc(d), Game = GameIdOf(d) }).ToList();
            foreach (var old in all.Where(x => x.Game == gameId && x.Name != keepRunId).OrderByDescending(x => x.Time).ThenByDescending(x => x.Name).Skip(MaxPerGame - 1))
                TryDelete(old.Dir);
            var left = all.Where(x => Directory.Exists(x.Dir)).OrderBy(x => x.Time).ThenBy(x => x.Name).ToList();
            var total = left.Sum(x => SizeOf(x.Dir));
            foreach (var x in left)
            {
                if (total <= TotalCap) break;
                if (x.Name == keepRunId) continue;
                total -= SizeOf(x.Dir); TryDelete(x.Dir);
            }
        }
        catch { }
    }

    private static void TryDelete(string dir) { try { Directory.Delete(dir, true); } catch { } }

    /// <summary>The newest bundle folder of a game, or null (the "open diagnostics folder" button is shown only when there is one).</summary>
    public static string? NewestFor(string gameId)
    {
        try
        {
            if (!Directory.Exists(RootDir)) return null;
            return Directory.GetDirectories(RootDir).Where(d => !string.Equals(Path.GetFileName(d), DumpFolder, StringComparison.OrdinalIgnoreCase) && GameIdOf(d) == gameId)
                .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>Removes every bundle and the dump of a game (the game was removed from the library).</summary>
    public static void DeleteFor(string gameId)
    {
        if (string.IsNullOrEmpty(gameId)) return;   // an empty id would match bundles whose run.json has no game id
        try
        {
            DiagDump.DeleteFor(gameId);
            if (!Directory.Exists(RootDir)) return;
            foreach (var d in Directory.GetDirectories(RootDir)) if (!string.Equals(Path.GetFileName(d), DumpFolder, StringComparison.OrdinalIgnoreCase) && GameIdOf(d) == gameId) TryDelete(d);
        }
        catch { }
    }
}
