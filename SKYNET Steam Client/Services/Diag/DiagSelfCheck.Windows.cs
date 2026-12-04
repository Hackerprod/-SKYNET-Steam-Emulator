using System.Diagnostics;

namespace SKYNET.Client.Diag;

internal static partial class DiagSelfCheck
{
    /// <summary>True when the fixture could show a window (an interactive desktop); without one the window checks are skipped.</summary>
    private static bool HasDesktop()
    {
        var o = Run("desktop", "window", 0.3, false, 4, null, 15000, during: x => { });
        var log = Path.Combine(o.Dir, "SKYNET", "steam_api.log");
        return File.Exists(log) && File.ReadAllText(log).Contains("window ready");
    }

    private static string DumpCount(string id) { var d = Path.GetDirectoryName(DiagDump.PathFor(id))!; return Directory.Exists(d) ? string.Join(",", Directory.GetFiles(d).Select(Path.GetFileName)) : "(no folder)"; }

    private static partial void Extra()
    {
        // pure parts of step 2 first (no desktop needed)
        var t = DiagThresholds.Default;
        RunFacts F() => new() { NowMs = 60000, HungWindowMs = 12000 };
        var f = F(); f.CpuPercent = 0.2; f.LogIdleMs = 15000;
        var r = RunVerdict.Classify(f, t);
        Check(r.State == VerdictState.Hung && r.Summary.StartsWith("hung: window not responding for 12"), "classifier: a window hung 12 s, CPU 0.2 % and a silent log is hung");
        f = F(); f.CpuPercent = 30; f.LogIdleMs = 15000;
        Check(RunVerdict.Classify(f, t).State == VerdictState.NotResponding, "classifier: a hung window with a busy CPU is only not-responding (may be loading)");
        f = F(); f.CpuPercent = 0.2; f.LogIdleMs = 500;
        Check(RunVerdict.Classify(f, t).State == VerdictState.NotResponding, "classifier: a hung window while the log still grows is only not-responding");
        f = F(); f.CpuPercent = 30; f.LogIdleMs = 500; f.OpenStallGapMs = 11000;
        Check(RunVerdict.Classify(f, t).State == VerdictState.Hung, "classifier: a coinciding STALL-GAP of 11 s makes it hung");
        f = F(); f.CpuPercent = double.NaN; f.LogIdleMs = 15000;
        Check(RunVerdict.Classify(f, t).State == VerdictState.NotResponding, "classifier: an unknown CPU never gives hung");
        f = F(); f.CpuPercent = 0.2; f.LogIdleMs = 15000; f.WindowsUnprobeable = true;
        Check(RunVerdict.Classify(f, t).State == VerdictState.Unknown, "classifier: an elevated game (probe denied) is unknown, never hung");
        f = F(); f.HungWindowMs = 8000; f.CpuPercent = 0.2; f.LogIdleMs = 15000;
        Check(RunVerdict.Classify(f, t).State == VerdictState.Ok, "classifier: 8 s of not responding is below the 10 s threshold");
        f = F(); f.CpuPercent = 0.2; f.LogIdleMs = 15000; f.ServerFailMs.AddRange(new long[] { 59000, 59100, 59200 });
        Check(RunVerdict.Classify(f, t).State == VerdictState.Hung, "classifier: hung beats no-server");

        // dump rules (seams, no game needed)
        DiagBundles.RootOverride = Path.Combine(_work, "dumpcheck");
        DiagDump.WriterOverride = (pid, path) => { File.WriteAllBytes(path, new byte[2048]); return 0; };
        var note = DiagDump.Write(Process.GetCurrentProcess().Id, "g1");
        Check(note.StartsWith("saved") && File.Exists(DiagDump.PathFor("g1")), "dump: written (" + note.Substring(0, Math.Min(20, note.Length)) + ")");
        DiagDump.FreeBytesProbe = _ => 100L * 1024 * 1024;
        File.Delete(DiagDump.PathFor("g1"));
        note = DiagDump.Write(1, "g1");
        Check(note.Contains("under 256 MB free") && !File.Exists(DiagDump.PathFor("g1")), "dump: skipped below 256 MB free disk");
        DiagDump.FreeBytesProbe = null; DiagDump.CapOverride = 1024;
        note = DiagDump.Write(1, "g1");
        Check(note.StartsWith("deleted") && !File.Exists(DiagDump.PathFor("g1")) && !File.Exists(DiagDump.PathFor("g1") + ".tmp"), "dump: deleted right after writing when over the cap");
        DiagDump.CapOverride = -1; DiagDump.WriterOverride = (pid, path) => 5;
        note = DiagDump.Write(1, "g1");
        Check(note.Contains("access denied") && !File.Exists(DiagDump.PathFor("g1")), "dump: an elevated game (access denied) is skipped and noted");
        DiagDump.WriterOverride = (pid, path) => { File.WriteAllBytes(path, new byte[100]); return 0; };
        DiagDump.Write(1, "g1"); var m1 = File.GetLastWriteTimeUtc(DiagDump.PathFor("g1")); Thread.Sleep(50);
        DiagDump.WriterOverride = (pid, path) => { File.WriteAllBytes(path, new byte[200]); return 0; };
        DiagDump.Write(1, "g1");
        Check(new FileInfo(DiagDump.PathFor("g1")).Length == 200 && DumpCount("g1") == "hang.dmp", "dump: a new dump replaces the old one (one per game)");
        DiagBundles.DeleteFor("g1");
        Check(DumpCount("g1") == "(no folder)", "dump: removing the game removes its dump");
        DiagDump.WriterOverride = null;
        DiagBundles.RootOverride = Path.Combine(_work, "diagnostics");

        if (!HasDesktop()) { Info("SKIP window fixtures: no interactive desktop here (detector 2 is covered locally only)"); _out.WriteLine("diag SKIP: hang, not-responding, ghost window, child tree, elevated probe and dump fixtures need a desktop"); return; }

        var o = Run("window", "window", 0.3, true, 12, null, 25000);
        Check(!Saw(o, VerdictState.Hung) && !Saw(o, VerdictState.NotResponding), "run window: a responsive window is never reported (states " + Seen(o) + ")");

        o = Run("hang", "hang", 0.3, true, 60, VerdictState.Hung, 40000);
        Check(Saw(o, VerdictState.Hung), "run hang: a window that stops pumping, with an idle CPU and a silent log, gives hung (states " + Seen(o) + ")");
        var rj = o.Report?.BundleDir != null && File.Exists(Path.Combine(o.Report.BundleDir, "run.json")) ? File.ReadAllText(Path.Combine(o.Report.BundleDir, "run.json")) : "";
        var winLines = rj.Split('\n').Where(x => x.Contains("class ")).ToList();
        Info("hang: windows of the tree seen: " + winLines.Count + (winLines.Any(x => x.Contains("hidden")) ? " (including a hidden/ghost one)" : "") + "; not-responding lines: " + winLines.Count(x => x.Contains("not responding")));
        Check(winLines.Any(x => x.Contains("not responding")), "run hang: run.json records the window state change");

        o = Run("hangbusy", "hangbusy", 0.3, true, 60, VerdictState.NotResponding, 40000);
        Check(Saw(o, VerdictState.NotResponding) && !Saw(o, VerdictState.Hung), "run hangbusy: a hung window while the CPU burns is only not-responding (states " + Seen(o) + ")");

        o = Run("hangloop", "hangloop", 0.3, true, 60, VerdictState.NotResponding, 40000);
        Check(Saw(o, VerdictState.NotResponding) && !Saw(o, VerdictState.Hung), "run hangloop: a hung window while the log keeps growing is only not-responding (states " + Seen(o) + ")");

        o = Run("unhang", "unhang", 0.3, true, 12, null, 25000);
        Check(!Saw(o, VerdictState.Hung), "run unhang: a 3 s freeze is not a hang (states " + Seen(o) + ")");

        o = Run("hangchild", "hangchild", 0.3, true, 60, VerdictState.Hung, 40000);
        Check(Saw(o, VerdictState.Hung), "run hangchild: the hung window belongs to a child of the root: the tree is searched (states " + Seen(o) + ")");

        DiagNative.ProbeOverride = _ => 5;
        try
        {
            o = Run("elev", "hang", 0.3, true, 60, VerdictState.Unknown, 40000);
            Check(Saw(o, VerdictState.Unknown) && !Saw(o, VerdictState.Hung), "run elevated (probe denied): the state is unknown, never hung (states " + Seen(o) + ")");
        }
        finally { DiagNative.ProbeOverride = null; }

        // opt-in dump, end to end with the real MiniDumpWriteDump
        var id = "dumpgame";
        DateTime Stamp() => File.Exists(DiagDump.PathFor(id)) ? File.GetLastWriteTimeUtc(DiagDump.PathFor(id)) : DateTime.MinValue;
        // the process is ended only after the dump finished (a dump of a killed process cannot be written)
        Action<Outcome> waitDump(DateTime since) => _ => { for (var i = 0; i < 150 && Stamp() <= since; i++) Thread.Sleep(100); };
        o = Run("dump1", "hang", 0.3, true, 60, VerdictState.Hung, 40000, gameId: id, dump: true, during: waitDump(DateTime.MinValue));
        for (var i = 0; i < 100 && !File.Exists(DiagDump.PathFor(id)); i++) Thread.Sleep(100);
        var ok1 = File.Exists(DiagDump.PathFor(id));
        var size = ok1 ? new FileInfo(DiagDump.PathFor(id)).Length : 0;
        Check(ok1 && size > 0 && size <= DiagDump.CapBytes, "run dump: the opt-in dump of a hung game is written (" + size / 1024 + " KB, cap 64 MB)");
        var m0 = ok1 ? File.GetLastWriteTimeUtc(DiagDump.PathFor(id)) : DateTime.MinValue;
        o = Run("dump2", "hang", 0.3, true, 60, VerdictState.Hung, 40000, gameId: id, dump: true, during: waitDump(m0));
        Check(DumpCount(id) == "hang.dmp" && File.GetLastWriteTimeUtc(DiagDump.PathFor(id)) > m0, "run dump: a second hang replaces the dump (" + DumpCount(id) + ")");
        o = Run("nodump", "hang", 0.3, true, 60, VerdictState.Hung, 40000, gameId: "nodumpgame", dump: false);
        Thread.Sleep(1500);
        Check(DumpCount("nodumpgame") == "(no folder)", "run no-dump: without the checkbox no dump is ever written");
    }
}
