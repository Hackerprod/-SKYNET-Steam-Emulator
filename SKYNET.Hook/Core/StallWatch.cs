using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// Always-on stall detector: it MEASURES and NAMES, it fixes nothing. Two parts, both cheap and neither of them suspends or interrupts a thread.
///
/// 1. Handler timer. Every hook call that comes from the game (interface slots through Factory.Dispatch, the fake steamclient exports, the game callbacks the pump runs) is bracketed by
///    <see cref="Enter"/>/<see cref="Leave"/>: two clock reads and a few stores into a per-thread record. A call that took <see cref="HandlerMs"/> or more is logged as
///    `STALL &lt;ms&gt; ms in &lt;call&gt; thread=&lt;id&gt;`. The time is inclusive: the call's own work, a wait on a lock or on the disk, or a GC that started while it ran.
///
/// 2. Watchdog thread "skynet-watch", waking every <see cref="TickMs"/>. The game thread is the thread that made the LATEST Steam_BGetCallback call (<see cref="Frame"/>, one per frame); the frame
///    counter (ShimStats.BGetPoll) not moving for <see cref="GapMs"/> opens an episode and logs `STALL-GAP`, repeated every <see cref="RepeatMs"/> (at most <see cref="MaxSamples"/> times), then
///    `STALL-END`. Each STALL-GAP line is a sample taken WITHOUT stopping the game thread: its scheduler state and wait reason, context switches, user/kernel time and pending-I/O flag, the process I/O
///    counters, the GC collection counts, and the name of the hook call it is inside right now (if any).
///
/// How to read it, and what it does NOT say:
///  - `inflight=&lt;call&gt;` names a hook call that has been running since Enter. Together with a state of Waiting and no CPU it means the thread is waiting INSIDE that call (our code or something it waits on).
///  - `inflight=none` does NOT mean "the engine did it". Enter runs after the managed transition, so a thread blocked at the transition into managed code, waiting for a GC suspension or for the loader lock,
///    looks exactly the same. Use `gc=` (a collection counted during the gap), `wait=` and `io_pending` to tell, and an ETW trace of the freeze for the real native stack.
///  - A frame gap is not always a fault: the game makes no Steam calls for long stretches of a level load, and a synchronous load step may exceed <see cref="GapMs"/>. Read the lines around it (a connect or
///    a RemoteStorage level-load write just before) before blaming anything.
///  - `STALL-PROCESS` (the watchdog itself woke more than <see cref="LateMs"/> late) means managed threads or the whole CLR were frozen, or the machine was starved. It is NOT proof of an OS-level freeze:
///    a GC suspension stops the watchdog too.
///  - The hook's worker threads only log after a call or an event, so "every hook thread was silent" proves nothing.
/// </summary>
internal static unsafe class StallWatch
{
    // ---- thresholds in ms (fields so the self-test can scale them down) ----
    internal static int HandlerMs = 50, GapMs = 2000, TickMs = 250, LateMs = 1000, RepeatMs = 5000, MaxSamples = 6;

    /// <summary>Where the lines go (the log); a test seam.</summary>
    internal static Action<string> Emit = Log.W;
    /// <summary>The watchdog's sleep; a test seam that can make it wake late.</summary>
    internal static Action<int> Sleeper = Thread.Sleep;

    /// <summary>True while no Steam pipe is open (shutdown): the watchdog judges nothing.</summary>
    public static volatile bool Paused;

    internal sealed class Flight
    {
        public int OsTid, ManagedId;
        public volatile string? Label;
        public long Start;
        public long Calls;
        ~Flight() { Interlocked.Add(ref _deadCalls, Calls); }   // the thread is gone: its call count moves into the total
    }

    internal struct Tok { internal Flight F; internal string? PrevLabel; internal long PrevStart; internal long Start; }

    [ThreadStatic] private static Flight? _t;
    private static readonly List<WeakReference<Flight>> _all = new List<WeakReference<Flight>>();   // weak: a record lives as long as its thread; dead ones are pruned
    private static int _pruneAt = 64;
    private static long _deadCalls;
    private static readonly object RegLock = new object();
    private static volatile Flight? _game;

    [DllImport("kernel32.dll")] private static extern int GetCurrentThreadId();

    private static Flight Cur() => _t ?? Register();

    private static Flight Register()
    {
        var f = new Flight { OsTid = GetCurrentThreadId(), ManagedId = Environment.CurrentManagedThreadId };
        lock (RegLock)
        {
            if (_all.Count >= _pruneAt) { _all.RemoveAll(w => !w.TryGetTarget(out _)); _pruneAt = Math.Max(64, _all.Count * 2); }
            _all.Add(new WeakReference<Flight>(f));
        }
        _t = f;
        return f;
    }

    // ---- handler timer ----
    private static long _n10, _n50, _n250, _maxTicks, _suppressed;

    /// <summary>STALL lines not written because of the 20 lines/s limit.</summary>
    internal static long Suppressed => Interlocked.Read(ref _suppressed);

    public static Tok Enter(string label)
    {
        var f = Cur();
        var t = new Tok { F = f, PrevLabel = f.Label, PrevStart = f.Start, Start = Stopwatch.GetTimestamp() };
        f.Calls++;
        f.Start = t.Start; f.Label = label;
        return t;
    }

    public static void Leave(in Tok t)
    {
        var took = Stopwatch.GetTimestamp() - t.Start;
        var f = t.F;
        var label = f.Label;
        f.Label = t.PrevLabel; f.Start = t.PrevStart;
        var ms = took * 1000 / Stopwatch.Frequency;
        if (ms < Math.Min(10, HandlerMs)) return;
        if (ms >= 10) Interlocked.Increment(ref _n10);
        if (ms >= 50) Interlocked.Increment(ref _n50);
        if (ms >= 250) Interlocked.Increment(ref _n250);
        long cur;
        while (took > (cur = Interlocked.Read(ref _maxTicks)) && Interlocked.CompareExchange(ref _maxTicks, took, cur) != cur) { }
        if (ms >= HandlerMs) Report(ms, label ?? "?", f);
    }

    private static long _second; private static int _inSecond;
    private static readonly object RateLock = new object();

    private static void Report(long ms, string label, Flight f)
    {
        lock (RateLock)
        {
            var s = Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            if (s != _second) { _second = s; _inSecond = 0; }
            if (++_inSecond > 20) { Interlocked.Increment(ref _suppressed); return; }
        }
        Emit("STALL " + ms + " ms in " + label + " thread=" + f.ManagedId + (ReferenceEquals(f, _game) ? " game" : ""));
    }

    // ---- frame heartbeat ----
    private static int _adopts;

    /// <summary>Called once per Steam_BGetCallback (a game frame): counts the frame and records the calling thread as the game thread (the latest caller, not the first).</summary>
    public static void Frame()
    {
        Interlocked.Increment(ref ShimStats.BGetPoll);
        var f = Cur();
        if (ReferenceEquals(_game, f)) return;
        _game = f;
        if (Interlocked.Increment(ref _adopts) <= 5) Emit(DiagMarkers.StallGameThread + f.OsTid + " managed=" + f.ManagedId);
    }

    // ---- per-minute summary ----
    private static long _gapMaxMs;

    /// <summary>The counters for the `shim stats:` line; the maxima restart with every call.</summary>
    public static string Summary()
    {
        long calls;
        lock (RegLock)
        {
            _all.RemoveAll(w => !w.TryGetTarget(out _));
            calls = Interlocked.Read(ref _deadCalls);
            foreach (var w in _all) if (w.TryGetTarget(out var f)) calls += f.Calls;
        }
        var maxMs = Interlocked.Exchange(ref _maxTicks, 0) * 1000 / Stopwatch.Frequency;
        return "hook_calls=" + calls + " hook_max_ms=" + maxMs + " hook_n10=" + Interlocked.Read(ref _n10) + " hook_n50=" + Interlocked.Read(ref _n50) + " hook_n250=" + Interlocked.Read(ref _n250)
            + " stall_suppressed=" + Interlocked.Read(ref _suppressed) + " gap_max_ms=" + Interlocked.Exchange(ref _gapMaxMs, 0)
            + " log_written=" + Log.Written + " log_dropped=" + Log.DroppedTotal + " log_errors=" + Log.Errors + " log_lag_max_ms=" + Log.TakeLagMaxMs();
    }

    // ---- watchdog ----
    private static Thread? _thread;
    private static volatile bool _stop;
    private static int _faults;

    public static void Start()
    {
        lock (RegLock)
        {
            if (_thread != null) return;
            _stop = false;
            _thread = new Thread(Watch) { IsBackground = true, Name = "skynet-watch" };
            _thread.Start();
        }
    }

    /// <summary>Stops the watchdog and waits for it (a self-test seam; the real one runs for the process lifetime).</summary>
    internal static void Stop()
    {
        Thread? t;
        lock (RegLock) { t = _thread; _thread = null; _stop = true; }
        t?.Join(5000);
    }

    private struct Snap { public long Cpu, User, Kernel, ReadB, WriteB; public int G0, G1, G2; }

    private static Snap Take(IntPtr h)
    {
        var s = new Snap { G0 = GC.CollectionCount(0), G1 = GC.CollectionCount(1), G2 = GC.CollectionCount(2) };
        if (h != IntPtr.Zero && GetThreadTimes(h, out _, out _, out var k, out var u)) { s.Kernel = k; s.User = u; s.Cpu = k + u; }
        if (GetProcessIoCounters(GetCurrentProcess(), out var io)) { s.ReadB = (long)io.ReadTransferCount; s.WriteB = (long)io.WriteTransferCount; }
        return s;
    }

    private static void Watch()
    {
        var clock = Stopwatch.StartNew();
        Flight? game = null; IntPtr h = IntPtr.Zero;
        long lastPoll = Interlocked.Read(ref ShimStats.BGetPoll), lastChange = 0, prevWake = 0, nextSample = 0;
        var samples = 0; var stalled = false;
        var good = Take(IntPtr.Zero); long prevCtx = -1;
        while (!_stop)
        {
            try
            {
                Sleeper(TickMs);
                if (_stop) break;
                var now = clock.ElapsedMilliseconds;
                var slept = now - prevWake; prevWake = now;
                var g = _game;
                if (g != null && (g != game || h == IntPtr.Zero)) { game = g; if (h != IntPtr.Zero) CloseHandle(h); h = OpenThread(0x840, false, (uint)g.OsTid); good = Take(h); }
                if (Paused || game == null) { lastChange = now; lastPoll = Interlocked.Read(ref ShimStats.BGetPoll); stalled = false; continue; }
                if (slept - TickMs >= LateMs)
                {
                    var c = Take(h);
                    Emit(DiagMarkers.StallProcess + slept + " ms: the watchdog slept " + TickMs + " ms but woke after " + slept + " ms (managed threads or the CLR frozen, or the machine starved) gc=" + Gc(good, c));
                    lastChange = now;
                    if (!stalled) good = c;
                    continue;
                }
                var poll = Interlocked.Read(ref ShimStats.BGetPoll);
                if (poll != lastPoll)
                {
                    if (stalled)
                    {
                        var total = now - lastChange;
                        Interlocked.Exchange(ref _gapMaxMs, Math.Max(Interlocked.Read(ref _gapMaxMs), total));
                        Emit(DiagMarkers.StallEnd + total + " ms samples=" + samples);
                    }
                    stalled = false; lastPoll = poll; lastChange = now; good = Take(h); prevCtx = -1;
                    continue;
                }
                var gap = now - lastChange;
                if (gap < GapMs || (stalled && (now < nextSample || samples >= MaxSamples))) continue;
                if (!stalled) { stalled = true; samples = 0; prevCtx = -1; }
                samples++; nextSample = now + RepeatMs;
                Interlocked.Exchange(ref _gapMaxMs, Math.Max(Interlocked.Read(ref _gapMaxMs), gap));
                Emit(Sample(game, h, gap, good, ref prevCtx, samples));
        
            }
            catch (Exception ex)
            {
                // An exception (an out-of-memory, say) must not end the watchdog or the process: count it, say so a few times, carry on.
                if (Interlocked.Increment(ref _faults) <= 5) { try { Emit("STALL-WATCH fault: " + ex.GetType().Name + ": " + ex.Message); } catch { } }
                try { Thread.Sleep(TickMs); } catch { }
            }
        }
        if (h != IntPtr.Zero) CloseHandle(h);
    }

    private static string Gc(Snap a, Snap b) => (b.G0 - a.G0) + "/" + (b.G1 - a.G1) + "/" + (b.G2 - a.G2);

    private static string Sample(Flight game, IntPtr h, long gap, Snap good, ref long prevCtx, int n)
    {
        var now = Take(h);
        var label = game.Label; var start = game.Start;
        if (label != null && game.Label != label) { label = game.Label; start = game.Start; }
        var sb = new System.Text.StringBuilder(DiagMarkers.StallGap + gap + " ms inflight=" + (label ?? "none"));
        if (label != null) sb.Append(" inflight_ms=" + (Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency);
        sb.Append(" thread=" + game.ManagedId + " os=" + game.OsTid);
        if (TryThread((uint)game.OsTid, out var ti))
        {
            sb.Append(" state=" + (ti.State < States.Length ? States[ti.State] : ti.State.ToString()) + " wait=" + (ti.State == 5 ? (ti.Wait < Waits.Length ? Waits[ti.Wait] : ti.Wait.ToString()) : "-"));
            sb.Append(" ctxsw=" + ti.Ctx + (prevCtx >= 0 ? "(+" + (ti.Ctx - prevCtx) + ")" : ""));
            sb.Append(" start=" + Where(ti.Start));
            prevCtx = ti.Ctx;
        }
        else sb.Append(" state=unknown");
        if (h != IntPtr.Zero)
        {
            sb.Append(" cpu_ms=" + (now.Cpu - good.Cpu) / 10000 + " user_ms=" + (now.User - good.User) / 10000 + " kernel_ms=" + (now.Kernel - good.Kernel) / 10000);
            sb.Append(" io_pending=" + (GetThreadIOPendingFlag(h, out var pend) ? (pend ? "1" : "0") : "?"));
        }
        sb.Append(" proc_io_read_kb=+" + (now.ReadB - good.ReadB) / 1024 + " proc_io_write_kb=+" + (now.WriteB - good.WriteB) / 1024 + " gc=" + Gc(good, now) + " (since the last frame; sample " + n + ")");
        return sb.ToString();
    }

    // ---- thread state without stopping the thread: NtQuerySystemInformation(SystemProcessInformation) ----
    private struct ThreadInfo { public int State, Wait; public long Ctx, Start; }
    private static readonly string[] States = { "Initialized", "Ready", "Running", "Standby", "Terminated", "Waiting", "Transition", "DeferredReady", "GateWait", "WaitingForProcessInQueue" };
    private static readonly string[] Waits =
    {
        "Executive", "FreePage", "PageIn", "PoolAllocation", "DelayExecution", "Suspended", "UserRequest", "WrExecutive", "WrFreePage", "WrPageIn", "WrPoolAllocation", "WrDelayExecution", "WrSuspended",
        "WrUserRequest", "WrEventPair", "WrQueue", "WrLpcReceive", "WrLpcReply", "WrVirtualMemory", "WrPageOut", "WrRendezvous", "WrKeyedEvent", "WrTerminated", "WrProcessInSwap", "WrCpuRateControl",
        "WrCalloutStack", "WrKernel", "WrResource", "WrPushLock", "WrMutex", "WrQuantumEnd", "WrDispatchInt", "WrPreempted", "WrYieldExecution", "WrFastMutex", "WrGuardedMutex", "WrRundown", "WrAlertByThreadId", "WrDeferredPreempt",
    };

    private static IntPtr _buf; private static int _bufSize = 1 << 20;

    private struct InfoLayout { public int Pid, Threads, Entry, Tid, Start, Ctx, State, Wait; public bool PidWide; }
    // x64: UniqueProcessId@80 (8 bytes), threads@256, 0x50 per thread (Start@32 ClientId.UniqueThread@48 ContextSwitches@64 State@68 WaitReason@72).
    private static readonly InfoLayout Layout64 = new InfoLayout { Pid = 80, Threads = 256, Entry = 0x50, Tid = 48, Start = 32, Ctx = 64, State = 68, Wait = 72, PidWide = true };
    // x86: UniqueProcessId@68 (4 bytes), threads@184, 0x40 per thread (Start@28 ClientId.UniqueThread@36 ContextSwitches@48 State@52 WaitReason@56). Proven by StallChecks, which finds the check's own pid and thread ids.
    private static readonly InfoLayout Layout86 = new InfoLayout { Pid = 68, Threads = 184, Entry = 0x40, Tid = 36, Start = 28, Ctx = 48, State = 52, Wait = 56, PidWide = false };

    private static bool TryThread(uint tid, out ThreadInfo ti)
    {
        ti = default;
        try
        {
            if (_buf == IntPtr.Zero) _buf = Marshal.AllocHGlobal(_bufSize);   // _buf is zeroed before every free, so a failed allocation leaves nothing dangling
            int need;
            var st = NtQuerySystemInformation(5, _buf, _bufSize, out need);
            for (var i = 0; i < 4 && (st == unchecked((int)0xC0000004) || st == unchecked((int)0xC0000023)); i++)
            {
                var old = _buf; _buf = IntPtr.Zero; Marshal.FreeHGlobal(old); _bufSize = Math.Max(need + (256 << 10), _bufSize * 2); _buf = Marshal.AllocHGlobal(_bufSize);
                st = NtQuerySystemInformation(5, _buf, _bufSize, out need);
            }
            if (st < 0) return false;
            var pid = (long)GetCurrentProcessId();
            var p = (byte*)_buf;
            // SYSTEM_PROCESS_INFORMATION / SYSTEM_THREAD_INFORMATION as the process sees them (a 32-bit process gets the x86-shaped records, also under WOW64)
            var l = Abi.Is32 ? Layout86 : Layout64;
            while (true)
            {
                if ((l.PidWide ? *(long*)(p + l.Pid) : *(uint*)(p + l.Pid)) == pid)
                {
                    var n = *(uint*)(p + 4);
                    var t = p + l.Threads;
                    for (var i = 0; i < n; i++, t += l.Entry)
                        if ((l.PidWide ? *(long*)(t + l.Tid) : *(uint*)(t + l.Tid)) == tid)
                        {
                            ti = new ThreadInfo { Start = l.PidWide ? *(long*)(t + l.Start) : *(uint*)(t + l.Start), Ctx = *(uint*)(t + l.Ctx), State = *(int*)(t + l.State), Wait = *(int*)(t + l.Wait) };
                            if (Abi.Is32) { var w = Win32Start(tid); if (w != 0) ti.Start = w; }   // under WOW64 the table's StartAddress is a truncated 64-bit address: the thread's own Win32 start routine names the module
                            return true;
                        }
                    return false;
                }
                var next = *(uint*)p;
                if (next == 0) return false;
                p += next;
            }
        }
        catch { return false; }
    }

    /// <summary>ThreadQuerySetWin32StartAddress of a thread of this process (0 when it cannot be read).</summary>
    private static long Win32Start(uint tid)
    {
        var h = OpenThread(0x40, false, tid);
        if (h == IntPtr.Zero) return 0;
        try { var buf = Marshal.AllocHGlobal(8); try { Marshal.WriteInt64(buf, 0); return NtQueryInformationThread(h, 9, buf, IntPtr.Size, out _) >= 0 ? Abi.ReadSlot(buf) : 0; } finally { Marshal.FreeHGlobal(buf); } }
        finally { CloseHandle(h); }
    }

    /// <summary>module+offset of an address (the thread's start routine).</summary>
    private static string Where(long pc)
    {
        try
        {
            var b = RtlPcToFileHeader(Abi.Ptr(pc), out var img);
            if (b == IntPtr.Zero) return "0x" + pc.ToString("X");
            var sb = new System.Text.StringBuilder(260);
            GetModuleFileNameW(img, sb, 260);
            return System.IO.Path.GetFileName(sb.ToString()) + "+0x" + (pc - Abi.Addr(img)).ToString("X");
        }
        catch { return "0x" + pc.ToString("X"); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int needed);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationThread(IntPtr h, int cls, IntPtr buf, int len, out int returned);
    [DllImport("ntdll.dll")] private static extern IntPtr RtlPcToFileHeader(IntPtr pc, out IntPtr baseOfImage);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GetThreadTimes(IntPtr h, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GetThreadIOPendingFlag(IntPtr h, out bool pending);
    [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr h, out IoCounters c);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern int GetCurrentProcessId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameW(IntPtr m, System.Text.StringBuilder sb, int n);
}
