using System.Globalization;
using SKYNET.Client.Services;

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
    /// <summary>English text: what verdict.json, the timeline and the self-checks read.</summary>
    public string Summary = "";
    /// <summary>The summary as a message code, for the window (null: only the English text exists and it is shown as written).</summary>
    public LocText? SummaryText;
    /// <summary>English lines (verdict.json). Lines that came from a code have their code in <see cref="EvidenceText"/>; log lines and other raw text have none.</summary>
    public List<string> Evidence = new();
    /// <summary>English evidence line to its message code. Keyed by the line itself, so it stays right when lines are added, dropped or redacted (a changed line just shows in English).</summary>
    public Dictionary<string, LocText> EvidenceText = new();
    /// <summary>The summary in the interface language.</summary>
    public string SummaryDisplay => SummaryText?.Display ?? Summary;
    /// <summary>An evidence line in the interface language (raw lines as they are).</summary>
    public string EvidenceDisplay(string line) => EvidenceText.TryGetValue(line, out var t) ? t.Display : line;
    internal void AddEvidence(string key, params object[] args)
    {
        var t = new LocText(key, args);
        var line = t.English;
        Evidence.Add(line);
        EvidenceText[line] = t;
    }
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
            var after = Sec(f.ExitAtMs >= 0 ? f.ExitAtMs : f.NowMs);
            var r = IsCrashCode(ec) ? Coded(VerdictState.Crashed, "likely", "Verdict.Crashed.Code", final, ec.ToString("X8"), after) : Coded(VerdictState.Crashed, "likely", "Verdict.Crashed.Fatal", final, after);
            if (IsCrashCode(ec)) r.AddEvidence("Verdict.Ev.ExitCode", ec.ToString("X8"));
            r.Evidence.AddRange(f.FatalLines.Take(3));
            return Finish(r, f);
        }
        // 2. unsupported protected exe: ended early by itself, carries a protection section, nothing of the tree alive, no window, hook never armed
        if (final && f.ProtectedExe && !f.WindowSeen && !f.ArmedSeen && f.EndAtMs >= 0 && f.EndAtMs < t.EarlyExitMs)
        {
            var r = Coded(VerdictState.UnsupportedProtectedExe, "likely", "Verdict.Protected", true);
            r.AddEvidence("Verdict.Ev.Protected", Sec(f.EndAtMs), f.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?");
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
                var r = Coded(VerdictState.Unknown, "", "Verdict.Unknown", false);
                r.AddEvidence("Verdict.Ev.ProbeDenied");
                return Finish(r, f);
            }
            if ((cpuIdle && silent) || gap)
            {
                var r = Coded(VerdictState.Hung, "likely", "Verdict.Hung", false, Sec(f.HungWindowMs), cpu);
                r.AddEvidence(f.HungGhost ? "Verdict.Ev.HungGhost" : "Verdict.Ev.HungWindow", Sec(f.HungWindowMs));
                if (gap) r.AddEvidence("Verdict.Ev.StallGap", f.OpenStallGapMs); else r.AddEvidence("Verdict.Ev.CpuSilent", cpu, Sec(idle));
                return Finish(r, f);
            }
            var nr = Coded(VerdictState.NotResponding, "low", "Verdict.NotResponding", false, Sec(f.HungWindowMs), cpu);
            nr.AddEvidence("Verdict.Ev.LongLoad", Sec(f.HungWindowMs));
            return Finish(nr, f);
        }
        // 5. no-server
        var burst = CountRecent(f.ServerFailMs, tNow, t.NoServerWindowMs);
        if (burst >= t.NoServerCount)
        {
            var r = Coded(VerdictState.NoServer, "likely", "Verdict.NoServer.Burst", final, burst, Sec(t.NoServerWindowMs));
            r.Evidence.AddRange(DiagUtil.Tail(f.ServerFailSamples, 3));
            return Finish(r, f);
        }
        if (!f.SessionOkSeen && f.FirstHookLineMs >= 0 && alive && f.NowMs - f.FirstHookLineMs >= t.SessionOkMs && f.ArmedSeen)
        {
            var r = Coded(VerdictState.NoServer, "likely", "Verdict.NoServer.NoSession", false, Sec(f.NowMs - f.FirstHookLineMs));
            r.AddEvidence("Verdict.Ev.NoSessionOk");
            r.Evidence.AddRange(DiagUtil.Tail(f.ServerFailSamples, 2));
            return Finish(r, f);
        }
        // 6. no-gc: GC SendMessage, no GC Retrieve, whatever the exchange status
        if (f.GcSendFirstMs >= 0 && !f.GcRetrieveSeen && tNow - f.GcSendFirstMs >= t.NoGcMs)
        {
            var r = Coded(VerdictState.NoGc, "possible", "Verdict.NoGc", final, Sec(t.NoGcMs));
            r.AddEvidence("Verdict.Ev.GcSend", Sec(tNow - f.GcSendFirstMs));
            r.AddEvidence("Verdict.Ev.GcNoReply");
            return Finish(r, f);
        }
        // 7. ugc-failure
        var ugc = CountRecent(f.UgcFailMs, tNow, t.UgcWindowMs);
        if (ugc >= t.UgcCount)
        {
            var r = Coded(VerdictState.UgcFailure, "possible", "Verdict.Ugc", final, ugc, Sec(t.UgcWindowMs));
            r.Evidence.AddRange(DiagUtil.Tail(f.UgcFailSamples, 3));
            return Finish(r, f);
        }
        // 8. stalled
        if (alive)
        {
            if (f.OpenStallGapMs >= t.StallGapMs)
            {
                var r = Coded(VerdictState.Stalled, "low", "Verdict.Stalled.Gap", false, Sec(f.OpenStallGapMs));
                r.AddEvidence("Verdict.Ev.StallGapOpen", f.OpenStallGapMs);
                return Finish(r, f);
            }
            if (f.NowMs >= t.StalledMs && idle >= t.StalledLogIdleMs && !double.IsNaN(f.CpuPercent) && f.CpuPercent < t.CpuIdlePercent)
            {
                var r = Coded(VerdictState.Stalled, "low", "Verdict.Stalled.Idle", false, Sec(idle), f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture));
                r.AddEvidence("Verdict.Ev.NoLogGrowth", Sec(idle), f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture));
                return Finish(r, f);
            }
        }
        // 9. hook-silent
        if (alive && f.HitsEverSeen && f.HitsStaleMs >= t.HookSilentMs)
        {
            var r = Coded(VerdictState.HookSilent, "likely", "Verdict.HookSilent", false, Sec(f.HitsStaleMs));
            r.AddEvidence("Verdict.Ev.HitsRewrite");
            return Finish(r, f);
        }
        // 10. exited-early
        if (ended && f.EndAtMs >= 0 && f.EndAtMs < t.EarlyExitMs && !f.ArmedSeen && final)
        {
            var failedStart = f.ExitCode is int c2 && unchecked((uint)c2) == FailedToStartCode;
            var r = failedStart ? Coded(VerdictState.ExitedEarly, "likely", "Verdict.Exited.Failed", true) : Coded(VerdictState.ExitedEarly, "likely", "Verdict.Exited.Early", true, Sec(f.EndAtMs));
            r.AddEvidence("Verdict.Ev.ExitCodeOf", f.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?");
            return Finish(r, f);
        }
        var ok = Make(VerdictState.Ok, "", ended ? (final ? "ended" + (f.ExitCode is int e && e != 0 ? " (exit code " + e.ToString(CultureInfo.InvariantCulture) + ")" : "") : "closing") : "no problem seen", final); // i18n-ignore: the summary of a run without a problem is never shown in a dialog; English like verdict.json
        if (f.WarnCount > 0) { ok.AddEvidence("Verdict.Ev.WarnLines", f.WarnCount); ok.Evidence.AddRange(f.WarnLines.Take(2)); }
        return Finish(ok, f);
    }

    // The states Ok and "not a problem" keep a plain English summary (no dialog shows them); every problem verdict is built from a code.
    private static VerdictResult Make(string state, string confidence, string summary, bool final) => new() { State = state, Confidence = confidence, Summary = summary, Final = final };

    private static VerdictResult Coded(string state, string confidence, string key, bool final, params object[] args)
    {
        var t = new LocText(key, args);
        return new VerdictResult { State = state, Confidence = confidence, Summary = t.English, SummaryText = t, Final = final };
    }

    private static VerdictResult Finish(VerdictResult r, RunFacts f)
    {
        if (f.WarnCount > 0 && r.State != VerdictState.Ok) r.AddEvidence("Verdict.Ev.WarnHook", f.WarnCount);
        if (!double.IsNaN(f.CpuPercent)) r.AddEvidence("Verdict.Ev.Cpu", f.CpuPercent.ToString("0.0", CultureInfo.InvariantCulture));
        foreach (var l in DiagUtil.Tail(f.LastLines, 5)) r.AddEvidence("Verdict.Ev.Log", l);
        return r;
    }

    /// <summary>How many of the times fall in the window that ends now.</summary>
    internal static int CountRecent(List<long> times, long nowMs, int windowMs) => times.Count(x => nowMs - x <= windowMs);
}
