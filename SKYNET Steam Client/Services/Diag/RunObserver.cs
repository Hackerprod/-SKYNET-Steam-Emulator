using System.Diagnostics;
using System.Globalization;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Diag;

namespace SKYNET.Client.Diag;

/// <summary>What a finished diagnosed run leaves for the UI.</summary>
public sealed class RunReport
{
    public GameEntry Game = null!;
    /// <summary>The verdict the player is told: the final one when it is a problem, else the worst one seen during the run.</summary>
    public VerdictResult Verdict = new();
    public bool WorstWasEarlier;
    public string? BundleDir;
    /// <summary>Work counters of the observer (thread CPU cycles, not wall time): ticks, ticks after the first three, and the cycles of those.</summary>
    public long Ticks, SteadyTicks, SteadyCycles;
}

/// <summary>
/// Watches ONE game run from the launcher and classifies it (see <see cref="RunVerdict"/>). It is created only when the game's "Diagnose problems" setting is on:
/// with the setting off no instance, no timer and no thread exist and nothing is read (<see cref="Created"/> and <see cref="TimersCreated"/> are the self-check's seam).
/// One System.Threading.Timer (pool thread, re-armed after every tick, never overlapping) polls the process tree, the CPU and the hook log family. It only reads: it never kills,
/// restarts, injects or suspends anything. Everything it concludes is a hypothesis shown with its evidence.
/// </summary>
public sealed class RunObserver : IDisposable
{
    /// <summary>Observers alive now / created since the process started / timers created. Self-check seams, all 0 when no game was diagnosed.</summary>
    public static int Instances, Created, TimersCreated;

    /// <summary>The server's reachability for server.txt of the bundle (one short call): set by the launcher (the same call it uses elsewhere); null = not asked.</summary>
    public Func<string>? ServerProbe;

    public event Action<GameEntry, VerdictResult>? VerdictChanged;
    public event Action<RunReport>? Finished;

    private readonly GameEntry _game;
    private readonly DiagThresholds _th;
    private readonly string _runId;
    private readonly string _skynetDir;
    private readonly LogFamilyTail _tail;
    private readonly Stopwatch _clock = new();
    private readonly object _gate = new();

    private Process? _proc;
    private Timer? _timer;
    private int _busy, _disposed, _finished;
    private int _rootPid;
    private DateTime _launchUtc;
    private bool _protected;

    // process tree
    private readonly HashSet<int> _tree = new();
    private readonly Dictionary<int, Process> _procs = new();
    private readonly Dictionary<int, TimeSpan> _cpuLast = new();
    private long _cpuTotalMs;
    private readonly List<KeyValuePair<long, long>> _cpuSamples = new();
    private long _lastSnapshotMs = -1_000_000;
    private int _treeAlive;
    private bool _windowSeen;
    private long _exitAtMs = -1, _endAtMs = -1;
    private int? _exitCode;

    // log facts
    private bool _armed, _sessionOk, _gcRetrieve;
    private long _firstHookMs = -1, _gcSendMs = -1, _lastGrowthMs = -1, _openGap;
    private readonly List<string> _fatal = new(), _warnLines = new(), _failSamples = new(), _ugcSamples = new();
    private readonly List<long> _failMs = new(), _ugcMs = new();
    private int _warnCount;
    private readonly List<string> _ring = new();
    private bool _hitsEver;
    private long _hitsStale = -1;

    // console.log
    private string? _console, _gameRoot;
    private long _consoleLen = -1;
    private bool _consoleLooked;

    // verdicts
    private VerdictResult _current = new() { Summary = "starting" };
    private VerdictResult _worst = new() { Summary = "" };
    private int _worstRank = int.MaxValue;
    private readonly List<string> _timeline = new();
    private long _problemSinceMs = -1;
    private string _problemState = "";
    private int _bundles;
    private string? _bundleDir;
    private readonly List<string> _samples = new();
    private long _nextSampleMs;

    // cost counters (for the report numbers)
    public long Ticks, BusyTicks, MaxTickTicks, SteadyTicks, SteadyCycles;
    /// <summary>Busy time of the ticks (Ticks, BusyTicks, MaxTickTicks) is in thread CPU cycles. Where it went: [0] process tree snapshot, [1] CPU + windows, [2] log family + console, in thread CPU cycles (not wall time).</summary>
    public readonly long[] PhaseTicks = new long[3];

    public string RunId => _runId;
    public VerdictResult Current => _current;
    public string? BundleDir => _bundleDir;

    /// <summary>Takes the start offsets of the log family; call BEFORE the game starts so the hook's first lines are not skipped.</summary>
    public RunObserver(GameEntry game, string logSuffix, DiagThresholds? thresholds = null)
    {
        _game = game;
        _th = thresholds ?? DiagThresholds.Default;
        _skynetDir = IniWriter.SkynetDir(game);
        _runId = CaptureSessions.New(game.Name, "d-");
        _tail = new LogFamilyTail(_skynetDir, logSuffix ?? "", _th.MaxReadBytesPerFile);
        _tail.Snapshot();
        Interlocked.Increment(ref Instances); Interlocked.Increment(ref Created);
    }

    /// <summary>Starts watching the running process (the root of the game).</summary>
    public void Attach(Process proc)
    {
        _proc = proc;
        _rootPid = proc.Id;
        _launchUtc = DateTime.UtcNow;
        _clock.Start();
        _tree.Add(_rootPid);
        _procs[_rootPid] = proc;
        try { _protected = PeSections.HasBindSection(_game.ExecutablePath); } catch { }
        Interlocked.Increment(ref TimersCreated);
        _timer = new Timer(_ => Tick(), null, _th.FastPollMs, Timeout.Infinite);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _timer?.Dispose(); } catch { }
        Release();
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref _finished, 1) == 0) Interlocked.Decrement(ref Instances);
        try { _tail.Dispose(); } catch { }
        lock (_gate)
        {
            foreach (var kv in _procs) if (kv.Key != _rootPid) { try { kv.Value.Dispose(); } catch { } }
            _procs.Clear();
        }
    }

    private void Rearm(long now)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var next = now < _th.FastPhaseMs ? _th.FastPollMs : now < _th.SteadyAfterMs ? _th.SlowPollMs : _th.SteadyPollMs;
        try { _timer?.Change(next, Timeout.Infinite); } catch { }
    }

    private void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _busy, 1) != 0) return;
        var t0 = DiagNative.ThreadCycles();
        long now = 0; var done = false;
        try
        {
            now = _clock.ElapsedMilliseconds;
            done = Step(now);
        }
        catch (Exception ex) { App.LogToFile("diagnosis tick failed: " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            var dt = DiagNative.ThreadCycles() - t0;
            Ticks++; BusyTicks += dt; if (dt > MaxTickTicks) MaxTickTicks = dt;
            if (Ticks > 3) { SteadyTicks++; SteadyCycles += dt; }
            Volatile.Write(ref _busy, 0);
        }
        if (done) { try { _timer?.Dispose(); } catch { } return; }
        Rearm(now);
    }

    private bool Step(long now)
    {
        // 1. the root
        var rootAlive = true;
        try { rootAlive = !_proc!.HasExited; } catch { rootAlive = false; }
        var snapshotNow = false;
        if (!rootAlive && _exitAtMs < 0)
        {
            _exitAtMs = now;
            try { _exitCode = _proc!.ExitCode; } catch { }
            snapshotNow = true;
        }
        // 2. the tree (one Toolhelp snapshot every TreeSnapshotMs, and right when the root ends)
        var p0 = DiagNative.ThreadCycles();
        if (snapshotNow || now - _lastSnapshotMs >= (now < _th.FastPhaseMs ? _th.TreeSnapshotMs : _th.SlowTreeSnapshotMs)) SnapshotTree(now);
        // liveness of known children costs a handle wait each; the process LIST (about 20 ms on a busy machine) is only taken at the cadence above
        _treeAlive = _procs.Count(kv => kv.Key != _rootPid && SafeAlive(kv.Value));
        if (now - _lastHitsMs >= _th.TreeSnapshotMs) { _lastHitsMs = now; UpdateHits(now); }
        var p1 = DiagNative.ThreadCycles(); PhaseTicks[0] += p1 - p0;
        // 3. CPU of the tree
        UpdateCpu(now);
        PollWindows(now, rootAlive || _treeAlive > 0);
        var p2 = DiagNative.ThreadCycles(); PhaseTicks[1] += p2 - p1;
        // 4. the logs
        var lines = _tail.Poll(out var grew);
        if (grew) _lastGrowthMs = now;
        foreach (var l in lines) Ingest(l, now);
        PollConsole(now);
        var p3 = DiagNative.ThreadCycles(); PhaseTicks[2] += p3 - p2;
        // 5. facts and verdict
        var alive = rootAlive || _treeAlive > 0;
        if (!alive && _endAtMs < 0) _endAtMs = now;
        var facts = BuildFacts(now, rootAlive);
        var v = RunVerdict.Classify(facts, _th);
        Apply(v, now);
        SampleResources(now, rootAlive);
        MaybeBundle(v, now, v.Final);
        if (v.Final) { Finish(v, now); return true; }
        return false;
    }

    // ------------------------------------------------------------------ process tree

    private void SnapshotTree(long now)
    {
        _lastSnapshotMs = now;
        var parents = DiagNative.ProcessParents();
        var grew = true;
        while (grew)   // a child of a child: repeat until nothing new joins
        {
            grew = false;
            foreach (var kv in parents)
            {
                if (_tree.Contains(kv.Key) || !_tree.Contains(kv.Value)) continue;
                if (!StartedAfterLaunch(kv.Key)) continue;
                _tree.Add(kv.Key); grew = true;
                try { _procs[kv.Key] = Process.GetProcessById(kv.Key); } catch { }
            }
        }
        foreach (var dead in _tree.Where(p => p != _rootPid && !parents.ContainsKey(p)).ToList())
        {
            if (_procs.TryGetValue(dead, out var pr)) { try { pr.Dispose(); } catch { } _procs.Remove(dead); }
        }
    }

    private long _lastHitsMs = -1_000_000;

    private bool StartedAfterLaunch(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime() >= _launchUtc.AddSeconds(-5); }
        catch { return false; }
    }

    private void UpdateCpu(long now)
    {
        long add = 0;
        foreach (var kv in _procs.ToList())
        {
            try
            {
                if (kv.Value.HasExited) continue;
                var cpu = kv.Value.TotalProcessorTime;
                if (_cpuLast.TryGetValue(kv.Key, out var last) && cpu > last) add += (long)(cpu - last).TotalMilliseconds;
                _cpuLast[kv.Key] = cpu;
            }
            catch { }
        }
        _cpuTotalMs += add;
        _cpuSamples.Add(new KeyValuePair<long, long>(now, _cpuTotalMs));
        while (_cpuSamples.Count > 2 && now - _cpuSamples[1].Key >= _th.CpuWindowMs) _cpuSamples.RemoveAt(0);
    }

    private double CpuPercent(long now)
    {
        if (_cpuSamples.Count < 2) return double.NaN;
        var a = _cpuSamples[0]; var b = _cpuSamples[_cpuSamples.Count - 1];
        var dt = b.Key - a.Key;
        if (dt < _th.CpuWindowMs * 0.8) return double.NaN;
        return 100.0 * (b.Value - a.Value) / dt;
    }

    private void UpdateHits(long now)
    {
        var files = _tail.Hits();
        long worst = -1;
        foreach (var h in files)
        {
            if (h.LastWriteUtc < _launchUtc.AddSeconds(-1)) continue;   // left by an earlier run: not evidence of this one
            _hitsEver = true;
            var alive = h.Pid == 0 ? _procs.TryGetValue(_rootPid, out var rp) && SafeAlive(rp) : _procs.TryGetValue(h.Pid, out var cp) && SafeAlive(cp);
            if (!alive) continue;
            var age = (long)(DateTime.UtcNow - h.LastWriteUtc).TotalMilliseconds;
            if (age > worst) worst = age;
        }
        _hitsStale = worst;
    }

    private static bool SafeAlive(Process p) { try { return !p.HasExited; } catch { return false; } }

    // ------------------------------------------------------------------ windows

    private readonly Dictionary<IntPtr, long> _hungSince = new();
    private readonly HashSet<IntPtr> _probed = new();
    private readonly HashSet<IntPtr> _seenWindows = new();
    private readonly List<string> _windowChanges = new();
    private bool _unprobeable, _hungGhost;

    /// <summary>
    /// Every top-level window of the tree (NOT filtered by IsWindowVisible: a hung window gets a DWM ghost window, and the check must cover it) is asked IsHungAppWindow. A window counts as hung
    /// from the first tick it was reported until the first tick it was not. The first sighting of each window is probed once (SendMessageTimeout WM_NULL, 1 s, abort if hung): access denied means
    /// an elevated game, whose windows cannot be judged. Cost: one EnumWindows pass and one cheap call per window of the game.
    /// </summary>
    private void PollWindows(long now, bool alive)
    {
        if (!alive) { _hungSince.Clear(); return; }
        List<DiagNative.WindowInfo> ws;
        try { ws = DiagNative.WindowsOf(_tree); } catch { return; }
        var present = new HashSet<IntPtr>();
        foreach (var w in ws)
        {
            present.Add(w.Handle);
            if (w.Visible) _windowSeen = true;
            if (_seenWindows.Add(w.Handle) && _windowChanges.Count < 200) _windowChanges.Add(Sec(now) + " window 0x" + w.Handle.ToString("X") + " class " + DiagNative.ClassOf(w.Handle) + (w.Visible ? " visible" : " hidden"));
            var hung = DiagNative.IsHung(w.Handle);
            if (hung)
            {
                _lastHungPid = w.Pid;
                if (!_hungSince.ContainsKey(w.Handle))
                {
                    _hungSince[w.Handle] = now;
                    if (_windowChanges.Count < 200) _windowChanges.Add(Sec(now) + " window 0x" + w.Handle.ToString("X") + " class " + DiagNative.ClassOf(w.Handle) + " not responding");
                }
            }
            else if (_hungSince.Remove(w.Handle) && _windowChanges.Count < 200) _windowChanges.Add(Sec(now) + " window 0x" + w.Handle.ToString("X") + " responds again");
            // the UIPI probe: once per window, and once more when a window turns hung (a healthy window answers at once; a hung one is aborted at once)
            if (_probed.Add(w.Handle) || hung && !_unprobeable)
            {
                var err = DiagNative.Probe(w.Handle);
                if (err == 5) { _unprobeable = true; if (_windowChanges.Count < 200) _windowChanges.Add(Sec(now) + " probe denied (elevated game): window state unknown"); }
            }
        }
        foreach (var gone in _hungSince.Keys.Where(k => !present.Contains(k)).ToList()) _hungSince.Remove(gone);
        _hungGhost = _hungSince.Count > 0 && _hungSince.Keys.Any(h => _firstWindow != IntPtr.Zero && h != _firstWindow);
        if (_firstWindow == IntPtr.Zero) { var first = ws.FirstOrDefault(w => w.Visible); if (first != null) _firstWindow = first.Handle; }
    }

    private IntPtr _firstWindow;
    private int _lastHungPid;

    /// <summary>The opt-in "save a memory dump when the game hangs" (Game settings): one dump per game, local only. Set by the launcher.</summary>
    public bool DumpEnabled;
    private bool _dumpDone;
    private volatile string _dumpNote = "";

    private long HungNow(long now) => _hungSince.Count == 0 ? 0 : now - _hungSince.Values.Min();

    // ------------------------------------------------------------------ log lines

    private void Ingest(LogLine l, long now)
    {
        var m = l.Msg;
        _ring.Add((l.Pid != 0 ? "[pid" + l.Pid + "] " : "") + l.Raw);
        if (_ring.Count > 400) _ring.RemoveRange(0, _ring.Count - 400);
        if (_firstHookMs < 0) _firstHookMs = now;

        if (m.StartsWith(DiagMarkers.ShimArmed, StringComparison.Ordinal) || m.StartsWith(DiagMarkers.StallGameThread, StringComparison.Ordinal)) _armed = true;
        if (m.StartsWith(DiagMarkers.ShimFatal, StringComparison.Ordinal) || m.StartsWith(DiagMarkers.HookFatal, StringComparison.Ordinal) || m.StartsWith(DiagMarkers.Unhandled, StringComparison.Ordinal))
        {
            if (_fatal.Count < 5) _fatal.Add(DiagUtil.Truncate(m, 300));
        }
        else if (m.StartsWith(DiagMarkers.ShimWarn, StringComparison.Ordinal))
        {
            _warnCount++; if (_warnLines.Count < 3) _warnLines.Add(DiagUtil.Truncate(m, 200));
        }
        else if (m.StartsWith(DiagMarkers.GcSend, StringComparison.Ordinal)) { if (_gcSendMs < 0) _gcSendMs = now; }
        else if (m.StartsWith(DiagMarkers.GcRetrieve, StringComparison.Ordinal)) _gcRetrieve = true;
        else if (m.StartsWith(DiagMarkers.GcExchange, StringComparison.Ordinal))
        {
            var st = IntAfter(m, DiagMarkers.GcExchangeStatus); var by = IntAfter(m, DiagMarkers.GcExchangeBytes);
            if (st / 100 != 2 || by < 0) Fail(m, now);
        }
        else if (m.StartsWith(DiagMarkers.SessionOk, StringComparison.Ordinal)) _sessionOk = true;
        else if (m.StartsWith(DiagMarkers.SessionPost, StringComparison.Ordinal))
        {
            var st = IntAfter(m, DiagMarkers.SessionPost);
            if (st / 100 != 2) Fail(m, now);
        }
        else if (m.StartsWith(DiagMarkers.HttpFailPrefix, StringComparison.Ordinal) && m.Contains(DiagMarkers.FailedInfix)) Fail(m, now);
        else if (m.StartsWith(DiagMarkers.GetFailPrefix, StringComparison.Ordinal) && m.Contains(DiagMarkers.FailedInfix))
        {
            Fail(m, now);
            if (m.Contains(DiagMarkers.WorkshopPath)) Ugc(m, now);
        }
        else if (m.StartsWith(DiagMarkers.StallGap, StringComparison.Ordinal)) _openGap = Math.Max(_openGap, IntAfter(m, DiagMarkers.StallGap));
        else if (m.StartsWith(DiagMarkers.StallEnd, StringComparison.Ordinal)) _openGap = 0;
        else if (m.StartsWith(DiagMarkers.UgcPrefix, StringComparison.Ordinal))
        {
            var i = m.LastIndexOf(DiagMarkers.UgcHttpInfix, StringComparison.Ordinal);
            if (m.Contains(DiagMarkers.WorkshopPath))
            {
                if (i >= 0) { var st = IntAfter(m.Substring(i), DiagMarkers.UgcHttpInfix); if (st == 0 || st >= 500 || st == 408 || st == 429) Ugc(m, now); }
                else if (m.Contains(DiagMarkers.FailedInfix)) Ugc(m, now);
            }
            else if (m.StartsWith(DiagMarkers.UgcPrefix + "download ", StringComparison.Ordinal) && m.Contains(DiagMarkers.FailedInfix)) Ugc(m, now);
        }
    }

    private void Fail(string msg, long now)
    {
        _failMs.Add(now); if (_failMs.Count > 200) _failMs.RemoveRange(0, 100);
        _failSamples.Add(DiagUtil.Truncate(msg, 200)); if (_failSamples.Count > 20) _failSamples.RemoveAt(0);
    }

    private void Ugc(string msg, long now)
    {
        _ugcMs.Add(now); if (_ugcMs.Count > 200) _ugcMs.RemoveRange(0, 100);
        _ugcSamples.Add(DiagUtil.Truncate(msg, 200)); if (_ugcSamples.Count > 20) _ugcSamples.RemoveAt(0);
    }

    /// <summary>The integer that follows the first occurrence of <paramref name="tag"/> (-1 negative sign allowed); int.MinValue/0 when there is none.</summary>
    internal static int IntAfter(string s, string tag)
    {
        var i = s.IndexOf(tag, StringComparison.Ordinal);
        if (i < 0) return 0;
        i += tag.Length;
        var j = i;
        if (j < s.Length && s[j] == '-') j++;
        while (j < s.Length && char.IsDigit(s[j])) j++;
        return int.TryParse(s.Substring(i, j - i), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    // ------------------------------------------------------------------ console.log

    private void PollConsole(long now)
    {
        if (!_consoleLooked && now >= _th.ConsoleLookupMs)
        {
            _consoleLooked = true;
            FindConsole();
        }
        if (_console != null)
        {
            try
            {
                var len = new FileInfo(_console).Length;
                if (_consoleLen >= 0 && len != _consoleLen) _lastGrowthMs = now;
                _consoleLen = len;
            }
            catch { }
        }
    }

    private void FindConsole()
    {
        try
        {
            var dir = _game.ExeFolder;
            for (var up = 0; up <= 3 && !string.IsNullOrEmpty(dir); up++, dir = Path.GetDirectoryName(dir))
            {
                var candidates = new List<string> { Path.Combine(dir!, "console.log") };
                try { foreach (var sub in Directory.GetDirectories(dir!)) candidates.Add(Path.Combine(sub, "console.log")); } catch { }
                foreach (var c in candidates)
                {
                    if (!File.Exists(c)) continue;
                    if (File.GetLastWriteTimeUtc(c) < _launchUtc.AddSeconds(-1)) continue;
                    _console = c; _gameRoot = dir; return;
                }
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ verdict

    private RunFacts BuildFacts(long now, bool rootAlive)
    {
        var f = new RunFacts
        {
            NowMs = now, RootAlive = rootAlive, ExitCode = _exitCode, ExitAtMs = _exitAtMs, EndAtMs = _endAtMs, TreeAlive = _treeAlive, WindowSeen = _windowSeen,
            ArmedSeen = _armed, FirstHookLineMs = _firstHookMs, SessionOkSeen = _sessionOk, WarnCount = _warnCount,
            GcSendFirstMs = _gcSendMs, GcRetrieveSeen = _gcRetrieve, OpenStallGapMs = _openGap,
            LogIdleMs = _lastGrowthMs < 0 ? -1 : now - _lastGrowthMs, CpuPercent = CpuPercent(now),
            HitsEverSeen = _hitsEver, HitsStaleMs = _hitsStale, ProtectedExe = _protected,
            HungWindowMs = HungNow(now), HungGhost = _hungGhost, WindowsUnprobeable = _unprobeable,
        };
        f.FatalLines.AddRange(_fatal); f.WarnLines.AddRange(_warnLines);
        f.ServerFailMs.AddRange(_failMs); f.ServerFailSamples.AddRange(_failSamples);
        f.UgcFailMs.AddRange(_ugcMs); f.UgcFailSamples.AddRange(_ugcSamples);
        f.LastLines.AddRange(DiagUtil.Tail(_ring.Select(x => DiagUtil.Truncate(LogFamilyTail.StripStamp(x), 160)), 5));
        return f;
    }

    private void Apply(VerdictResult v, long now)
    {
        var changed = v.State != _current.State;
        _current = v;
        var rank = Array.IndexOf(VerdictState.Priority, v.State);
        if (v.State != VerdictState.Ok && rank >= 0 && rank < _worstRank) { _worstRank = rank; _worst = v; }
        if (changed)
        {
            _timeline.Add(Sec(now) + " " + v.State + ": " + v.Summary);
            _problemSinceMs = v.State == VerdictState.Ok ? -1 : now;
            _problemState = v.State;
            try { VerdictChanged?.Invoke(_game, v); } catch { }
            if (v.State == VerdictState.Hung && DumpEnabled && !_dumpDone)
            {
                _dumpDone = true;
                var pid = _lastHungPid != 0 ? _lastHungPid : _rootPid;
                ThreadPool.QueueUserWorkItem(_ => { try { _dumpNote = DiagDump.Write(pid, _game.Id); } catch (Exception ex) { _dumpNote = "dump failed: " + ex.GetType().Name; } });
            }
        }
    }

    private void MaybeBundle(VerdictResult v, long now, bool final)
    {
        if (v.State == VerdictState.Ok || v.State == VerdictState.Unknown || _bundles >= _th.MaxBundlesPerRun || final) return;
        if (_problemSinceMs < 0 || now - _problemSinceMs < _th.BundleAfterMs || _bundleDirStateWritten == _problemState) return;
        _bundleDirStateWritten = _problemState;
        WriteBundle(v, now);
    }

    private string _bundleDirStateWritten = "";

    private void Finish(VerdictResult fin, long now)
    {
        if (fin.State == VerdictState.Crashed || fin.State == VerdictState.ExitedEarly) fin.Evidence.AddRange(DiagEventLog.Lookup(Path.GetFileName(_game.ExecutablePath)));
        var problem = fin.State != VerdictState.Ok && fin.State != VerdictState.Unknown;
        var anyProblem = problem || _worst.State.Length > 0 && _worst.State != VerdictState.Ok;
        var report = new RunReport { Game = _game, Ticks = Ticks, SteadyTicks = SteadyTicks, SteadyCycles = SteadyCycles, Verdict = problem ? fin : (_worst.State.Length > 0 ? _worst : fin), WorstWasEarlier = !problem && _worst.State.Length > 0 };
        if (anyProblem)
        {
            WriteBundle(report.Verdict, now, finalVerdict: fin);
            report.BundleDir = _bundleDir;
        }
        Release();
        try { Finished?.Invoke(report); } catch { }
    }

    private void WriteBundle(VerdictResult v, long now, VerdictResult? finalVerdict = null)
    {
        try
        {
            _bundles++;
            // built only now: the redactor compiles its patterns, which an ok run never needs
            var roots = new List<string> { _game.ExeFolder }; if (_gameRoot != null) roots.Add(_gameRoot);
            var rd = new DiagRedact(roots);
            var b = new BundleInput
            {
                RunId = _runId, GameId = _game.Id, GameName = _game.Name, AppId = _game.AppId, ExeFile = Path.GetFileName(_game.ExecutablePath),
                Verdict = Redacted(finalVerdict ?? v, rd), Worst = Redacted(_worst, rd), Timeline = _timeline.Select(x => rd.Redact(x)).ToList(), ExitCode = _exitCode,
                AliveMs = _endAtMs >= 0 ? _endAtMs : now, Samples = new List<string>(_samples), Thresholds = _th, WindowChanges = _windowChanges.Select(x => rd.Redact(x)).ToList(),
            };
            if (finalVerdict != null && v != finalVerdict) b.Note = "the report shows " + v.State + " (worst during the run); the final state was " + finalVerdict.State;
            if (_dumpNote.Length > 0) b.Note = (b.Note == null ? "" : b.Note + "; ") + "memory dump: " + _dumpNote;
            if (b.Note != null) b.Note = rd.Redact(b.Note);   // the dump note carries a local path
            b.HookLogTail = rd.RedactLines(DiagUtil.Tail(_ring, 400)).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).ToList();
            b.UgcTraceTail = TailFile(Path.Combine(_skynetDir, "ugc-trace.log"), 64 * 1024, rd, out _);
            if (_console != null) { TailFile(_console, 64 * 1024, rd, out var cl); b.ConsoleTail = DiagUtil.Tail(cl, 200); }
            try { b.ServerNote = ServerProbe?.Invoke() ?? "not asked"; } catch (Exception ex) { b.ServerNote = "probe failed: " + ex.GetType().Name; }
            _bundleDir = DiagBundles.Write(b);
        }
        catch (Exception ex) { App.LogToFile("diagnostics bundle failed: " + ex.GetType().Name + ": " + ex.Message); }
    }

    private static VerdictResult Redacted(VerdictResult v, DiagRedact rd) => new() { State = v.State, Confidence = v.Confidence, Final = v.Final, Summary = rd.Redact(v.Summary), Evidence = v.Evidence.Select(e => rd.Redact(e)).ToList() };

    private static string TailFile(string path, int maxBytes, DiagRedact rd, out List<string> lines)
    {
        lines = new List<string>();
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var take = (int)Math.Min(fs.Length, maxBytes);
            fs.Position = fs.Length - take;
            var buf = new byte[take]; var got = 0;
            while (got < take) { var n = fs.Read(buf, got, take - got); if (n <= 0) break; got += n; }
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, got);
            var all = text.Split('\n').Select(x => x.TrimEnd('\r')).ToList();
            if (take < fs.Length && all.Count > 0) all.RemoveAt(0);   // the first line is cut
            lines = all.Select(x => rd.Redact(x.Length > 2000 ? x.Substring(0, 2000) : x)).ToList();
            return string.Join("\r\n", lines);
        }
        catch { return ""; }
    }

    private void SampleResources(long now, bool rootAlive)
    {
        if (now < _nextSampleMs || _samples.Count >= _th.MaxSamples) return;
        _nextSampleMs = now + _th.SampleEveryMs;
        long ws = 0;
        try { if (rootAlive) ws = _proc!.WorkingSet64; } catch { }
        var cpu = CpuPercent(now);
        _samples.Add(Sec(now) + " cpu=" + (double.IsNaN(cpu) ? "?" : cpu.ToString("0.0", CultureInfo.InvariantCulture)) + "% ws=" + (ws / (1024 * 1024)) + "MB procs=" + (1 + _treeAlive));
    }

    private static string Sec(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "s";
}
