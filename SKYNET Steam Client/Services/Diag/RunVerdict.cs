using System.Globalization;

namespace SKYNET.Client.Diag;

/// <summary>The states a diagnosed run can be in. Every one is a hypothesis with its evidence, never a proof.</summary>
public static class VerdictState
{
    public const string Ok = "ok";
    public const string Crashed = "crashed";
    public const string UnsupportedProtectedExe = "unsupported-protected-exe";
    public const string Hung = "hung";
    public const string NotResponding = "not-responding";
    public const string NoServer = "no-server";
    public const string NoGc = "no-gc";
    public const string UgcFailure = "ugc-failure";
    public const string Stalled = "stalled";
    public const string HookSilent = "hook-silent";
    public const string ExitedEarly = "exited-early";
    /// <summary>Not a problem verdict and not ranked: the state cannot be judged (an elevated game).</summary>
    public const string Unknown = "unknown";

    /// <summary>Priority order, strongest first.</summary>
    public static readonly string[] Priority =
    {
        Crashed, UnsupportedProtectedExe, Hung, NotResponding, NoServer, NoGc, UgcFailure, Stalled, HookSilent, ExitedEarly, Ok,
    };
}

/// <summary>Plain data the classifier reads. All times are milliseconds since the launch on the launcher's clock (the time a line was RECEIVED, not the hook's own stamp).</summary>
public sealed class RunFacts
{
    public long NowMs;
    public bool RootAlive = true;
    public int? ExitCode;
    public long ExitAtMs = -1;
    /// <summary>When the whole tree (root and every child) was gone; -1 while something lives.</summary>
    public long EndAtMs = -1;
    /// <summary>Live processes of the tree other than the root.</summary>
    public int TreeAlive;
    public bool WindowSeen;
    /// <summary>`shim armed:` or `stall: game thread` seen in any file of the log family.</summary>
    public bool ArmedSeen;
    public long FirstHookLineMs = -1;
    public bool SessionOkSeen;
    public List<string> FatalLines = new();
    public List<string> WarnLines = new();
    public int WarnCount;
    public long GcSendFirstMs = -1;
    public bool GcRetrieveSeen;
    public List<long> ServerFailMs = new();
    public List<string> ServerFailSamples = new();
    public List<long> UgcFailMs = new();
    public List<string> UgcFailSamples = new();
    /// <summary>Largest `STALL-GAP` of the current episode (ms; 0 = none or ended by `STALL-END`).</summary>
    public long OpenStallGapMs;
    /// <summary>Milliseconds since any log of the family (or console.log) grew; -1 when nothing was ever read.</summary>
    public long LogIdleMs = -1;
    /// <summary>CPU of the tree as a percentage of one core over the CPU window; NaN when unknown.</summary>
    public double CpuPercent = double.NaN;
    public bool HitsEverSeen;
    /// <summary>Age of the oldest hits file whose process is alive; -1 when none.</summary>
    public long HitsStaleMs = -1;
    public bool ProtectedExe;
    /// <summary>Longest time a window of the tree (ghost windows included) has been reported by IsHungAppWindow, ms; 0 = none.</summary>
    public long HungWindowMs;
    /// <summary>The hung window is a ghost (another window of the process, not the one the game created) or an invisible one.</summary>
    public bool HungGhost;
    /// <summary>The probe of a window was denied (an elevated game): the window state cannot be judged.</summary>
    public bool WindowsUnprobeable;
    public List<string> LastLines = new();
}

public sealed class VerdictResult
{
    public string State = VerdictState.Ok;
    public string Confidence = "";
    public string Summary = "";
    public List<string> Evidence = new();
    /// <summary>True when the run is over and nothing more can change the verdict.</summary>
    public bool Final;
    public override string ToString() => Summary;
}

/// <summary>The classifier: a pure function of <see cref="RunFacts"/>, driven by the self-check with synthetic facts.</summary>
public static class RunVerdict
{
    /// <summary>NTSTATUS exit codes that mean a crash. Not 0xC000013A (Ctrl+C / console close) and not 0xC0000142 (shown as "failed to start").</summary>
    public static readonly uint[] CrashCodes = { 0xC0000005, 0xC0000409, 0xC00000FD, 0xE06D7363 };
    public const uint FailedToStartCode = 0xC0000142;

    public static bool IsCrashCode(int code) => Array.IndexOf(CrashCodes, unchecked((uint)code)) >= 0;

    private static string Sec(long ms) => (ms / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s";

    public static VerdictResult Classify(RunFacts f, DiagThresholds t)
    {
        var rootEnded = !f.RootAlive;
        var treeGone = f.TreeAlive == 0;
        var ended = rootEnded && treeGone;
        var alive = !ended;
        var quiet = f.LogIdleMs < 0 || f.LogIdleMs >= t.EarlyQuietMs;
        var final = ended && quiet;
        // time of the measurement: while the game lives it is now, after the end it is the instant the game ended (a verdict must not grow out of the quiet time after a normal exit)
        var tNow = ended && f.EndAtMs >= 0 ? f.EndAtMs : f.NowMs;
        // a log of which no line was ever read counts as silent since the launch (a game that hangs before the hook wrote anything must still be judged)
        var idle = f.LogIdleMs >= 0 ? f.LogIdleMs : f.NowMs;

        // 1. crashed
        if (rootEnded && f.ExitCode is int ec && (IsCrashCode(ec) || (ended && f.FatalLines.Count > 0)))
        {
            var r = Make(VerdictState.Crashed, "likely", "crashed: " + (IsCrashCode(ec) ? "exit code 0x" + ec.ToString("X8") : "the hook logged a fatal error") + " after " + Sec(f.ExitAtMs >= 0 ? f.ExitAtMs : f.NowMs), final);
            if (IsCrashCode(ec)) r.Evidence.Add("exit code 0x" + ec.ToString("X8"));
            r.Evidence.AddRange(f.FatalLines.Take(3));
            return Finish(r, f);
        }
        // 2. unsupported protected exe: ended early by itself, carries a protection section, nothing of the tree alive, no window, hook never armed
        if (final && f.ProtectedExe && !f.WindowSeen && !f.ArmedSeen && f.EndAtMs >= 0 && f.EndAtMs < t.EarlyExitMs)
        {
            var r = Make(VerdictState.UnsupportedProtectedExe, "likely", "this game closed by itself within seconds of starting and carries a protection section; this is not supported", true);
            r.Evidence.Add("exe has a .bind section; closed after " + Sec(f.EndAtMs) + " with exit code " + (f.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?") + "; no window and no hook marker");
            return Finish(r, f);
        }
        // 3/4. hung / not-responding: a window of the tree (ghost windows included) that IsHungAppWindow reports for HungMs. Windows also flags a long synchronous load as "not responding"
        // after about 5 s, so `hung` needs a second sign: an idle CPU and a silent log, or a hook STALL-GAP that coincides. Without it the verdict is only `not-responding`, low confidence.
        if (alive && f.HungWindowMs >= t.HungMs)
        {
            var cpuIdle = !double.IsNaN(f.CpuPercent) && f.CpuPercent < t.CpuIdlePercent;
            var silent = idle >= t.HungMs;
            var gap = f.OpenStallGapMs >= t.StallGapMs;
            var cpu = double.IsNaN(f.CpuPercent) ? "?" : f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture);
            if (f.WindowsUnprobeable)
            {
                var r = Make(VerdictState.Unknown, "", "window state unknown: the game runs elevated, its windows cannot be probed from this launcher", false);
                r.Evidence.Add("the probe was denied (access denied): never reported as hung");
                return Finish(r, f);
            }
            if ((cpuIdle && silent) || gap)
            {
                var r = Make(VerdictState.Hung, "likely", "hung: window not responding for " + Sec(f.HungWindowMs) + ", CPU " + cpu + " %", false);
                r.Evidence.Add("IsHungAppWindow true for " + Sec(f.HungWindowMs) + (f.HungGhost ? " (a ghost window)" : ""));
                r.Evidence.Add(gap ? "hook STALL-GAP " + f.OpenStallGapMs + " ms coincides" : "CPU " + cpu + " % and no log growth for " + Sec(idle));
                return Finish(r, f);
            }
            var nr = Make(VerdictState.NotResponding, "low", "not-responding (may be loading): window not responding for " + Sec(f.HungWindowMs) + ", CPU " + cpu + " %", false);
            nr.Evidence.Add("IsHungAppWindow true for " + Sec(f.HungWindowMs) + ", but the CPU is busy or the log still grows: a long load looks the same");
            return Finish(nr, f);
        }
        // 5. no-server
        var burst = CountRecent(f.ServerFailMs, tNow, t.NoServerWindowMs);
        if (burst >= t.NoServerCount)
        {
            var r = Make(VerdictState.NoServer, "likely", "no-server: " + burst + " failed server calls within " + Sec(t.NoServerWindowMs), final);
            r.Evidence.AddRange(DiagUtil.Tail(f.ServerFailSamples, 3));
            return Finish(r, f);
        }
        if (!f.SessionOkSeen && f.FirstHookLineMs >= 0 && alive && f.NowMs - f.FirstHookLineMs >= t.SessionOkMs && f.ArmedSeen)
        {
            var r = Make(VerdictState.NoServer, "likely", "no-server: no session with the server " + Sec(f.NowMs - f.FirstHookLineMs) + " after the hook started", false);
            r.Evidence.Add("`session ok` was never logged");
            r.Evidence.AddRange(DiagUtil.Tail(f.ServerFailSamples, 2));
            return Finish(r, f);
        }
        // 6. no-gc: GC SendMessage, no GC Retrieve, whatever the exchange status
        if (f.GcSendFirstMs >= 0 && !f.GcRetrieveSeen && tNow - f.GcSendFirstMs >= t.NoGcMs)
        {
            var r = Make(VerdictState.NoGc, "possible", "no-gc: no answer from the game coordinator in " + Sec(t.NoGcMs), final);
            r.Evidence.Add("`GC SendMessage` logged " + Sec(tNow - f.GcSendFirstMs) + " ago and no `GC Retrieve` since");
            r.Evidence.Add("a game may send without expecting a reply");
            return Finish(r, f);
        }
        // 7. ugc-failure
        var ugc = CountRecent(f.UgcFailMs, tNow, t.UgcWindowMs);
        if (ugc >= t.UgcCount)
        {
            var r = Make(VerdictState.UgcFailure, "possible", "ugc-failure: " + ugc + " failed Workshop calls within " + Sec(t.UgcWindowMs), final);
            r.Evidence.AddRange(DiagUtil.Tail(f.UgcFailSamples, 3));
            return Finish(r, f);
        }
        // 8. stalled
        if (alive)
        {
            if (f.OpenStallGapMs >= t.StallGapMs)
            {
                var r = Make(VerdictState.Stalled, "low", "stalled: the game thread made no frame call for " + Sec(f.OpenStallGapMs) + "; may be a long load", false);
                r.Evidence.Add("hook STALL-GAP " + f.OpenStallGapMs + " ms, not ended");
                return Finish(r, f);
            }
            if (f.NowMs >= t.StalledMs && idle >= t.StalledLogIdleMs && !double.IsNaN(f.CpuPercent) && f.CpuPercent < t.CpuIdlePercent)
            {
                var r = Make(VerdictState.Stalled, "low", "stalled: no activity for " + Sec(idle) + " (CPU " + f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture) + " %); may be a long load", false);
                r.Evidence.Add("no log growth for " + Sec(idle) + ", CPU " + f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture) + " % of one core");
                return Finish(r, f);
            }
        }
        // 9. hook-silent
        if (alive && f.HitsEverSeen && f.HitsStaleMs >= t.HookSilentMs)
        {
            var r = Make(VerdictState.HookSilent, "likely", "hook-silent: the hook has not refreshed its hits file for " + Sec(f.HitsStaleMs), false);
            r.Evidence.Add("the hook rewrites it every 2 s while it runs");
            return Finish(r, f);
        }
        // 10. exited-early
        if (ended && f.EndAtMs >= 0 && f.EndAtMs < t.EarlyExitMs && !f.ArmedSeen && final)
        {
            var failedStart = f.ExitCode is int c2 && unchecked((uint)c2) == FailedToStartCode;
            var r = Make(VerdictState.ExitedEarly, "likely", failedStart ? "exited-early: failed to start (a DLL could not initialise, exit code 0xC0000142)" : "exited-early: the game ended after " + Sec(f.EndAtMs) + " without the hook ever arming", true);
            r.Evidence.Add("exit code " + (f.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"));
            return Finish(r, f);
        }
        var ok = Make(VerdictState.Ok, "", ended ? (final ? "ended" + (f.ExitCode is int e && e != 0 ? " (exit code " + e.ToString(CultureInfo.InvariantCulture) + ")" : "") : "closing") : "no problem seen", final);
        if (f.WarnCount > 0) { ok.Evidence.Add(f.WarnCount + " SHIM-WARN line(s)"); ok.Evidence.AddRange(f.WarnLines.Take(2)); }
        return Finish(ok, f);
    }

    private static VerdictResult Make(string state, string confidence, string summary, bool final) => new() { State = state, Confidence = confidence, Summary = summary, Final = final };

    private static VerdictResult Finish(VerdictResult r, RunFacts f)
    {
        if (f.WarnCount > 0 && r.State != VerdictState.Ok) r.Evidence.Add(f.WarnCount + " SHIM-WARN line(s) in the hook log");
        if (!double.IsNaN(f.CpuPercent)) r.Evidence.Add("CPU " + f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture) + " % of one core");
        foreach (var l in DiagUtil.Tail(f.LastLines, 5)) r.Evidence.Add("log: " + l);
        return r;
    }

    /// <summary>How many of the times fall in the window that ends now.</summary>
    internal static int CountRecent(List<long> times, long nowMs, int windowMs) => times.Count(x => nowMs - x <= windowMs);
}
