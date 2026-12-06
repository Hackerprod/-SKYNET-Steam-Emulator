using System.Diagnostics;
using System.Runtime.InteropServices;
using SKYNET.Diag;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// `stall`: offline checks of the hook's log writer, stall detector and RemoteStorage write lane (part of `selftest`).
///
/// WHAT A PASS MEANS: the hook's own cost is bounded and its mechanics work (a stalled log device or save-file write does not block the calling thread; the detector names a slow hook call and a frame gap
/// without suspending anything). A PASS does NOT mean the game's freeze is fixed: the freeze has not been explained, and these checks cannot reproduce it.
/// Thresholds are RELATIVE (to a baseline measured in the same run, or to the length of the stall being injected), because a dev PC with a core at 100 % and a log device with a p99 of 13 ms would make absolute limits flake.
/// </summary>
internal static class StallChecks
{
    private static int _bad, _n;
    /// <summary>`stall` on its own lists every check; inside `selftest` only failures and the examples are printed.</summary>
    internal static bool Verbose;
    private static void Check(bool ok, string what) { _n++; if (!ok) { _bad++; Console.WriteLine("stall FAIL: " + what); } else if (Verbose) Console.WriteLine("stall ok: " + what); }

    /// <summary>A log device that can be stalled (Write blocks until the gate opens) and made to fail (the next N writes throw before anything is appended).</summary>
    private sealed class SlowStream : Stream
    {
        public readonly ManualResetEventSlim Gate = new ManualResetEventSlim(true);
        public readonly MemoryStream Data = new MemoryStream();
        public int FailNext;
        public override void Write(byte[] b, int o, int c)
        {
            Gate.Wait();
            if (Interlocked.Decrement(ref FailNext) >= 0) throw new IOException("scripted failure");
            Interlocked.Exchange(ref FailNext, Math.Max(0, FailNext));
            lock (Data) Data.Write(b, o, c);
        }
        public override void Flush() { }
        public string Text() { lock (Data) return System.Text.Encoding.UTF8.GetString(Data.ToArray()); }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override int Read(byte[] b, int o, int c) => 0; public override long Seek(long o, SeekOrigin r) => 0; public override void SetLength(long v) { }
    }

    /// <summary>A seekable log device whose next write can tear (half of the bytes are appended, then it throws) and whose next flushes can fail.</summary>
    private sealed class TearStream : MemoryStream
    {
        public int TearNext, FlushFails;
        public override void Write(byte[] b, int o, int c)
        {
            if (TearNext > 0) { TearNext--; base.Write(b, o, c / 2 + 1); throw new IOException("scripted torn write"); }
            base.Write(b, o, c);
        }
        public override void Flush() { if (FlushFails > 0) { FlushFails--; throw new IOException("scripted flush failure"); } }
        public string Text() => System.Text.Encoding.UTF8.GetString(ToArray());
    }

    private static double Pct(List<double> v, double p) { var s = v.OrderBy(x => x).ToList(); return s[Math.Min(s.Count - 1, (int)(s.Count * p))]; }

    public static int Run()
    {
        _bad = 0; _n = 0;
        Console.WriteLine("stall: PASS here = the hook's cost and mechanics are bounded; it does NOT mean the game's freeze is fixed");
        var main = Path.Combine(Path.GetTempPath(), "skynet-hook-selftest");
        try { LogChecks(); HandlerChecks(); WatchChecks(); RemoteStorageChecks(); MarkerChecks(); }
        finally { Log.Open(main); }
        Console.WriteLine("stall: " + _n + " checks, " + _bad + " problems");
        return _bad == 0 ? 0 : 1;
    }

    /// <summary>The numbers that follow `tag` in the lines that carry it, in file order.</summary>
    private static IEnumerable<int> Seq(string text, string tag) =>
        text.Split(NL).Where(l => l.Contains(tag)).Select(l => int.Parse(new string(l.Substring(l.IndexOf(tag, StringComparison.Ordinal) + tag.Length).TakeWhile(char.IsDigit).ToArray())));
    private static readonly char[] NL = { (char)10 };

    private static (List<double> Lat, double Elapsed) WriteLines(string tag, int n)
    {
        var lat = new List<double>(n); var all = Stopwatch.StartNew();
        for (var i = 0; i < n; i++) { var t = Stopwatch.GetTimestamp(); Log.W("chk " + tag + " " + i); lat.Add((Stopwatch.GetTimestamp() - t) * 1000.0 / Stopwatch.Frequency); }
        return (lat, all.Elapsed.TotalMilliseconds);
    }

    private static void LogChecks()
    {
        // baseline: the same loop against a device that answers at once
        var fast = new SlowStream(); Log.OpenStream(fast);
        var (bl, bElapsed) = WriteLines("base", 20000);
        Check(Log.Flush(10000), "baseline: flush completes");
        var bP99 = Pct(bl, 0.99);

        // T1: a stalled device does not delay the caller
        var slow = new SlowStream(); slow.Gate.Reset(); Log.OpenStream(slow);
        var stall = Stopwatch.StartNew();
        // on a worker thread with a guard: a log that waits for the device must FAIL this check, not hang it
        (List<double>, double)? res = null;
        var worker = new Thread(() => res = WriteLines("seq", 20000)) { IsBackground = true };
        worker.Start();
        if (!worker.Join(10000))
        {
            Check(false, "20000 Log.W calls did not return within 10 s while the device is stalled: the caller waits for the log device");
            slow.Gate.Set(); worker.Join(10000);
            return;
        }
        var (sl, sElapsed) = res!.Value;
        var finishedWhileStalled = !slow.Gate.IsSet;
        Check(finishedWhileStalled && sElapsed < 3 * bElapsed + 100, "20000 Log.W return while the device is stalled (" + sElapsed.ToString("F0") + " ms vs " + bElapsed.ToString("F0") + " ms on a fast device)");
        Check(Pct(sl, 0.99) <= 3 * bP99 + 0.2, "stalled p99 " + Pct(sl, 0.99).ToString("F4") + " ms vs baseline p99 " + bP99.ToString("F4") + " ms (max " + sl.Max().ToString("F2") + " ms, not asserted: scheduler noise)");
        Check(sl.Max() < 1000, "no single Log.W waited for the device (max " + sl.Max().ToString("F2") + " ms, the stall lasts until the gate opens)");
        Check(!Log.Flush(300), "Flush(300) on a stalled device returns false and does not hang");
        slow.Gate.Set();
        Check(Log.Flush(10000), "after the device recovers Flush completes");
        var got = Seq(slow.Text(), "chk seq ").ToList();
        Check(got.Count == 20000 && got.SequenceEqual(Enumerable.Range(0, 20000)), "every line arrived once, in order (" + got.Count + " of 20000)");

        // T2: the queue bound and the counted drop line
        var saved = Log.MaxQueuedChars;
        var cap = 200000L;
        Log.MaxQueuedChars = cap;
        var small = new SlowStream(); small.Gate.Reset(); Log.OpenStream(small);
        GC.Collect(); var mem0 = GC.GetTotalMemory(true);
        const int total = 30000;
        for (var i = 0; i < total; i++) Log.W("chk bound " + i + " " + new string('x', 60));
        var grown = GC.GetTotalMemory(true) - mem0;
        Check(grown < cap * 2 * 3 + (1 << 20), "queue bounded: managed memory grew by " + grown / 1024 + " KiB with a cap of " + cap * 2 / 1024 + " KiB of text (" + total * 80L * 2 / 1024 + " KiB offered)");
        small.Gate.Set();
        Check(Log.Flush(10000), "bounded queue drains after recovery");
        Thread.Sleep(100); Log.Flush(10000);
        var txt = small.Text();
        var dropLines = txt.Split('\n').Where(l => l.Contains("LOG dropped ")).ToList();
        var kept = Seq(txt, "chk bound ").Count();
        long dropped = 0;
        foreach (var dl in dropLines) { var i0 = dl.IndexOf("dropped ", StringComparison.Ordinal) + 8; dropped += long.Parse(dl.Substring(i0, dl.IndexOf(' ', i0) - i0)); }
        Check(dropLines.Count >= 1 && kept + dropped == total && dropped > 0, "every drop is counted in a 'LOG dropped N' line (" + dropLines.Count + " line(s)): written " + kept + " + dropped " + dropped + " = " + total);
        Log.MaxQueuedChars = saved;

        // T3: transient write errors lose nothing
        var flaky = new SlowStream(); Log.OpenStream(flaky);
        var e0 = Log.Errors; flaky.FailNext = 3;
        for (var i = 0; i < 500; i++) Log.W("chk flaky " + i);
        Check(Log.Flush(10000), "flaky device: flush completes after retries");
        var fl = Seq(flaky.Text(), "chk flaky ").ToList();
        Check(fl.SequenceEqual(Enumerable.Range(0, 500)) && Log.Errors - e0 == 3, "3 scripted failures: all 500 lines once, in order, errors counted = " + (Log.Errors - e0));

        // T4: Flush is bounded by its timeout
        var dead = new SlowStream(); dead.Gate.Reset(); Log.OpenStream(dead);
        for (var i = 0; i < 10; i++) Log.W("chk dead " + i);
        var sw = Stopwatch.StartNew(); var r = Log.Flush(500); sw.Stop();
        Check(!r && sw.ElapsedMilliseconds < 500 + 500, "Flush(500) on a dead device returned false after " + sw.ElapsedMilliseconds + " ms");
        dead.Gate.Set(); Log.Flush(10000);

        // T5: a write that tears (part of the bytes reach the device, then it fails) and a flush that fails are retried without duplicating or tearing a line
        var tear = new TearStream(); Log.OpenStream(tear); tear.TearNext = 1;
        for (var i = 0; i < 300; i++) Log.W("chk tear " + i + " \u00e9\u00e8\u4e2d");
        Check(Log.Flush(10000), "torn write: flush completes after the retry");
        var tt = Seq(tear.Text(), "chk tear ").ToList();
        Check(tt.SequenceEqual(Enumerable.Range(0, 300)) && tear.Text().IndexOf('\ufffd') < 0, "torn write: every line once, in order, no broken UTF-8 (" + tt.Count + " of 300)");
        tear.FlushFails = 2;
        for (var i = 0; i < 300; i++) Log.W("chk flushfail " + i);
        Check(Log.Flush(10000), "failing flush: flush completes after the retries");
        var ff = Seq(tear.Text(), "chk flushfail ").ToList();
        Check(ff.SequenceEqual(Enumerable.Range(0, 300)), "failing flush: only the flush is retried, every line once (" + ff.Count + " of 300)");
    }

    // ---- the handler timer ----
    private delegate long N4(IntPtr fn, long a, long b, long c, long d);
#if SKYNET_X86
    // x86: a vtable entry is a thiscall stub that pops exactly N bytes, so the call is built from the slot's own plan (the x86 check's native caller)
    private static long Call4(IntPtr fn, long a, long b, long c, long d) => X86Slots.Call(fn, a, new[] { b, c, d });
#else
    private static readonly N4 Call4 = Plumbing.Calli<N4>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(long));
#endif

    private static List<string> Capture(Action body)
    {
        var lines = new List<string>(); var old = StallWatch.Emit;
        StallWatch.Emit = l => { lock (lines) lines.Add(l); };
        try { body(); } finally { StallWatch.Emit = old; }
        lock (lines) return lines.ToList();
    }

    private static void HandlerChecks()
    {
        var o = Factory.ByPtr(Factory.Get("SteamFriends017", false))!;
        var slot = o.Slots.First(x => x != null && x.Impl == null && x.Plan.Arity <= 4);
        var fn = Marshal.ReadIntPtr(o.Vtable, slot.Row.Index * Abi.SlotSize);
        var saved = slot.Impl; var hm = StallWatch.HandlerMs;
        try
        {
            // cost: the same call with the timer in the path (reported; a sanity bound only)
            slot.Impl = (obj, r) => 0;
            for (var i = 0; i < 2000; i++) Call4(fn, (long)o.Ptr, 0, 0, 0);
            var sw = Stopwatch.StartNew();
            const int N = 200000;
            var quiet = Capture(() => { for (var i = 0; i < N; i++) Call4(fn, (long)o.Ptr, 0, 0, 0); });
            var ns = sw.Elapsed.TotalMilliseconds * 1e6 / N;
            Check(ns < 50000, "dispatch through the vtable with the handler timer: " + ns.ToString("F0") + " ns per call");
            Check(quiet.Count <= N / 1000, N + " fast calls wrote " + quiet.Count + " STALL lines (allowed: scheduler noise <= " + N / 1000 + ")");

            // one slow call: one line that names the slot and the thread
            var slow = StallWatch.HandlerMs * 3;
            slot.Impl = (obj, r) => { Thread.Sleep(slow); return 0; };
            var lines = Capture(() => Call4(fn, (long)o.Ptr, 0, 0, 0));
            var m = lines.Count == 1 ? System.Text.RegularExpressions.Regex.Match(lines[0], @"^STALL (\d+) ms in (\S+) thread=(\d+)") : null;
            Check(m != null && m.Success && int.Parse(m.Groups[1].Value) >= slow && m.Groups[2].Value == slot.Name && int.Parse(m.Groups[3].Value) == Environment.CurrentManagedThreadId,
                "a call of " + slow + " ms writes one line naming the slot and the thread: " + (lines.Count > 0 ? lines[0] : "(none)"));

            if (lines.Count > 0) Console.WriteLine("stall example: " + lines[0]);

            // many slow calls: at most 20 lines per second, the rest counted
            StallWatch.HandlerMs = 1;
            slot.Impl = (obj, r) => { Thread.Sleep(3); return 0; };
            var sup0 = StallWatch.Suppressed; var t = Stopwatch.StartNew();
            lines = Capture(() => { for (var i = 0; i < 200; i++) Call4(fn, (long)o.Ptr, 0, 0, 0); });
            var secs = (int)Math.Ceiling(t.Elapsed.TotalSeconds) + 1;
            Check(lines.Count >= 1 && lines.Count <= 20 * secs && lines.Count + (StallWatch.Suppressed - sup0) == 200, "200 slow calls in " + t.Elapsed.TotalSeconds.ToString("F1") + " s: " + lines.Count + " lines (limit 20 per second), " + (StallWatch.Suppressed - sup0) + " counted as suppressed");
        }
        finally { slot.Impl = saved; StallWatch.HandlerMs = hm; }
    }

    // ---- the watchdog ----
    private sealed class FakeGame
    {
        public volatile bool Run = true;
        public volatile int Script;     // 0 = poll, 1 = stall inside a hook call, 2 = stall outside any hook, 3 = poll slowly (below the gap threshold)
        public int StallMs;
        public readonly ManualResetEventSlim Idle = new ManualResetEventSlim(true), Done = new ManualResetEventSlim(false);
        public Thread T = null!;
        public void Start() { T = new Thread(Loop) { IsBackground = true, Name = "fake-game" }; T.Start(); }
        private void Loop()
        {
            while (Run)
            {
                var sc = Script;
                if (sc == 0) { StallWatch.Frame(); Thread.Sleep(5); continue; }
                Idle.Reset(); Script = 0;
                if (sc == 1) { var tok = StallWatch.Enter("Test.HookCall"); Thread.Sleep(StallMs); StallWatch.Leave(tok); }
                else Thread.Sleep(StallMs);
                StallWatch.Frame(); Idle.Set();
            }
        }
        public void Stall(int mode, int ms) { StallMs = ms; Idle.Reset(); Script = mode; }
    }

    private static void WatchChecks()
    {
        var g = StallWatch.GapMs; var tk = StallWatch.TickMs; var late = StallWatch.LateMs; var rep = StallWatch.RepeatMs; var ms = StallWatch.MaxSamples; var sl = StallWatch.Sleeper; var em = StallWatch.Emit;
        var lines = new List<string>();
        StallWatch.GapMs = 300; StallWatch.TickMs = 50; StallWatch.LateMs = 200; StallWatch.RepeatMs = 400; StallWatch.MaxSamples = 3;
        StallWatch.Emit = l => { lock (lines) lines.Add(l); };
        var game = new FakeGame(); game.Start();
        try
        {
            StallWatch.Start();
            Thread.Sleep(400);
            List<string> Take() { lock (lines) { var c = lines.ToList(); lines.Clear(); return c; } }
            Take();

            // (a) a stall inside a hook call, with a GC counted during the gap
            game.Stall(1, 3 * StallWatch.GapMs);
            Thread.Sleep(StallWatch.GapMs + 150); GC.Collect(0); game.Idle.Wait(5000); Thread.Sleep(3 * StallWatch.TickMs);
            var a = Take();
            var gaps = a.Where(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallGap)).ToList();
            Check(gaps.Count >= 1 && gaps.All(l => l.Contains("inflight=Test.HookCall")), "(a) stall inside a hook call: STALL-GAP names the call (" + gaps.Count + " sample(s))");
            if (gaps.Count > 0)
            {
                Console.WriteLine("stall example: " + gaps[0]);
                Check(gaps[0].Contains(" state=Waiting") && gaps[0].Contains("wait=") && gaps[0].Contains(" start=") && System.Text.RegularExpressions.Regex.IsMatch(gaps[0], @"start=\S+\+0x[0-9A-F]+"), "(a) the sample carries scheduler state, wait reason and the thread start resolved to module+offset");
                var cpu = System.Text.RegularExpressions.Regex.Match(gaps[0], @"cpu_ms=(\d+)");
                Check(cpu.Success && long.Parse(cpu.Groups[1].Value) <= StallWatch.GapMs / 5, "(a) a sleeping thread used almost no cpu (" + cpu.Value + ")");
                Check(gaps[0].Contains(" io_pending=") && gaps[0].Contains(" proc_io_read_kb=+") && gaps.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"gc=[1-9]\d*/")), "(a) io flag, process io deltas and a GC counted during the gap are on the line");
            }
            foreach (var l in a.Where(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallEnd))) Console.WriteLine("stall example: " + l);
            Check(a.Any(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallEnd)), "(a) the episode ends with STALL-END: " + a.FirstOrDefault(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallEnd)));
            Check(gaps.Count <= StallWatch.MaxSamples, "(a) at most " + StallWatch.MaxSamples + " samples per episode");

            // (b) a stall outside any hook call
            game.Stall(2, 2 * StallWatch.GapMs);
            game.Idle.Wait(5000); Thread.Sleep(3 * StallWatch.TickMs);
            var b = Take().Where(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallGap)).ToList();
            if (b.Count > 0) Console.WriteLine("stall example: " + b[0]);
            Check(b.Count >= 1 && b.All(l => l.Contains("inflight=none")), "(b) stall outside any hook call: inflight=none (" + b.Count + " sample(s)); this does not say the engine did it");

            // (c) a short pause stays below the threshold
            game.Stall(2, StallWatch.GapMs / 3);
            game.Idle.Wait(5000); Thread.Sleep(3 * StallWatch.TickMs);
            var c = Take();
            Check(!c.Any(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallGap)), "(c) a pause of " + StallWatch.GapMs / 3 + " ms (threshold " + StallWatch.GapMs + " ms) writes no STALL-GAP");

            // (d) the watchdog itself woke late
            var slept = 0;
            StallWatch.Sleeper = n => { if (Interlocked.Increment(ref slept) == 3) Thread.Sleep(n + 3 * StallWatch.LateMs); else Thread.Sleep(n); };
            Thread.Sleep(5 * StallWatch.TickMs + 3 * StallWatch.LateMs);
            var d = Take();
            foreach (var l in d.Where(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallProcess))) Console.WriteLine("stall example: " + l);
            Check(d.Any(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallProcess) && l.Contains("gc=")), "(d) a late-waking watchdog writes STALL-PROCESS: " + d.FirstOrDefault(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallProcess)));
            Check(!d.Any(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallGap)), "(d) and does not turn its own lateness into a frame gap");
            StallWatch.Sleeper = sl;

            // (e) shutdown: no pipe open, no judgement
            StallWatch.Paused = true;
            game.Stall(2, 2 * StallWatch.GapMs);
            game.Idle.Wait(5000); Thread.Sleep(3 * StallWatch.TickMs);
            StallWatch.Paused = false;
            Check(!Take().Any(l => l.StartsWith(SKYNET.Diag.DiagMarkers.StallGap)), "(e) while paused (last pipe released) a gap writes nothing");
        }
        finally
        {
            game.Run = false; game.T.Join(2000);
            StallWatch.Stop();
            StallWatch.GapMs = g; StallWatch.TickMs = tk; StallWatch.LateMs = late; StallWatch.RepeatMs = rep; StallWatch.MaxSamples = ms; StallWatch.Sleeper = sl; StallWatch.Emit = em; StallWatch.Paused = false;
        }
    }

    // ---- the log-line prefixes the launcher's diagnosis matches (Shared/DiagMarkers.cs): the REAL hook code must write them ----
    private static void MarkerChecks()
    {
        var s = new SlowStream(); Log.OpenStream(s);
        var oldC = Srv.C; var oldTok = Srv.Token; var oldHas = Srv.HasSession;
        try
        {
            Srv.C = new Cfg { AppId = 570, ReportedAppId = 570, AccountId = 1000, Language = "english", Server = "http://127.0.0.1:9" };
            Srv.Token = ""; Srv.HasSession = false;
            Srv.Send("GET", "api/workshop/items/1?q=secret", null, 1500, out _);   // an unreachable server: the failure line
            Srv.EnsureSession(1500);                                              // session POST status=0
            Srv.GcExchange(1234, new byte[0], 0, false, 0);                       // GC exchange msg=.. status=0 bytes=-1
            Log.Flush(3000);
            var t = s.Text();
            var lines = t.Split(NL).Select(l => { var i = l.IndexOf("] ", StringComparison.Ordinal); return i < 0 ? l : l.Substring(i + 2).TrimEnd('\r'); }).ToList();
            Check(lines.Any(l => l.StartsWith(DiagMarkers.HttpFailPrefix + "GET " + DiagMarkers.WorkshopPath + "items/1" + DiagMarkers.FailedInfix) && !l.Contains("secret")), "markers: an unreachable server writes `HTTP <m> <endpoint> failed: <Exception>` (endpoint only)");
            Check(lines.Any(l => l.StartsWith(DiagMarkers.SessionPost + "0")), "markers: the session POST line carries its status");
            Check(lines.Any(l => l.StartsWith(DiagMarkers.GcExchange + "1234" + DiagMarkers.GcExchangeStatus + "0" + DiagMarkers.GcExchangeBytes + "-1")), "markers: the GC exchange line carries message, status and bytes");
        }
        finally { Srv.C = oldC; Srv.Token = oldTok; Srv.HasSession = oldHas; }
    }

    // ---- RemoteStorage: staged writes while the disk step is stalled ----
    private static IfaceObj? _rs;
    private static long Rs(string method, long a = 0, long b = 0, long c = 0) =>
        Call4(Marshal.ReadIntPtr(_rs!.Vtable, _rs.Slots.First(x => x != null && x.Row.Name == method).Row.Index * Abi.SlotSize), (long)_rs.Ptr, a, b, c);

    private static IntPtr Bytes(byte[] b) { var p = Marshal.AllocHGlobal(Math.Max(1, b.Length)); Marshal.Copy(b, 0, p, b.Length); return p; }
    private static int CallResult(ulong call) { var p = Marshal.AllocHGlobal(8); try { return Hub.GetCallResult(call, p, 4, 1331, out _) ? Marshal.ReadInt32(p) : -1; } finally { Marshal.FreeHGlobal(p); } }

    private static void RemoteStorageChecks()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "skynet-stall-rs");
        try { if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true); } catch { }
        Directory.CreateDirectory(dataDir);
        var oldDir = N.DataDir; var oldPersist = RemoteStorage.DiskPersist; var oldServer = RemoteStorage.Server;
        N.DataDir = dataDir; RemoteStorage.Init(9);
        var remote = Path.Combine(dataDir, "userdata", "9", "remote");
        Directory.CreateDirectory(remote);
        _rs = Factory.ByPtr(Factory.Get("STEAMREMOTESTORAGE_INTERFACE_VERSION016", false));
        var gate = new ManualResetEventSlim(false);
        var persisted = new List<string>();
        var fail = false;
        RemoteStorage.DiskPersist = (path, bytes) => { gate.Wait(); lock (persisted) persisted.Add(Path.GetFileName(path)); return !fail && oldPersist(path, bytes); };
        try
        {
            File.WriteAllBytes(Path.Combine(remote, "old.dat"), new byte[] { 9, 9, 9 });
            var name = N.Str("save1.dat");
            var one = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
            var two = Enumerable.Range(0, 700).Select(i => (byte)(i % 13)).ToArray();

            // baseline: the same call while the disk step answers at once
            gate.Set();
            var basel = new List<double>();
            for (var i = 0; i < 30; i++) { var t0 = Stopwatch.GetTimestamp(); Rs("FileWriteAsync", (long)N.Str("base" + i), (long)Bytes(one), one.Length); basel.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency); }
            RemoteStorage.Flush(10000); gate.Reset();
            var bmed = Pct(basel, 0.5);

            // a write while the disk step is blocked: returns at once, completes only after the persist
            var sw = Stopwatch.StartNew();
            var call = (ulong)Rs("FileWriteAsync", (long)name, (long)Bytes(one), one.Length);
            var took = sw.Elapsed.TotalMilliseconds;
            Check(call != 0 && took < 10 * bmed + 20, "FileWriteAsync returned in " + took.ToString("F2") + " ms with the disk step blocked (median " + bmed.ToString("F2") + " ms when it answers at once)");
            Check(CallResult(call) == -1 && !File.Exists(Path.Combine(remote, "save1.dat")), "the call result is NOT complete and the file is not on disk yet");

            // every read answers from the staged entry
            var buf = Marshal.AllocHGlobal(2048);
            var rd = Rs("FileRead", (long)name, (long)buf, 2048);
            var got = new byte[rd]; Marshal.Copy(buf, got, 0, (int)rd);
            var cnt = Rs("GetFileCount");
            var q = Marshal.AllocHGlobal(16); Rs("GetQuota", (long)q, (long)q + 8);
            var sz = Marshal.AllocHGlobal(8); var nm = Marshal.PtrToStringAnsi((IntPtr)Enumerable.Range(0, (int)cnt).Select(i => Rs("GetFileNameAndSize", i, (long)sz)).Where(x => x != 0 && Marshal.PtrToStringAnsi((IntPtr)x) == "save1.dat").FirstOrDefault());
            Check(Rs("FileExists", (long)name) == 1 && Rs("GetFileSize", (long)name) == 1000 && Rs("GetFileTimestamp", (long)name) > 0 && got.SequenceEqual(one), "exists, size, timestamp and read answer from the staged bytes");
            Check(cnt == 32 && nm == "save1.dat" && Marshal.ReadInt32(sz) == 1000 && Marshal.ReadInt64(q, 8) == (1L << 30) - 1003 - 30000, "enumeration lists the staged file with its size and the quota counts it (" + cnt + " files)");
            var ar = (ulong)Rs("FileReadAsync", (long)name, 10, 20);
            var abuf = Marshal.AllocHGlobal(32);
            Check(ar != 0 && Rs("FileReadAsyncComplete", (long)ar, (long)abuf, 20) == 1 && Enumerable.Range(0, 20).All(i => Marshal.ReadByte(abuf, i) == one[10 + i]), "FileReadAsync reads the staged range");

            // a second write of the same name replaces the first; a delete is a tombstone; a share uploads the staged bytes
            var call2 = (ulong)Rs("FileWriteAsync", (long)name, (long)Bytes(two), two.Length);
            rd = Rs("FileRead", (long)name, (long)buf, 2048); got = new byte[rd]; Marshal.Copy(buf, got, 0, (int)rd);
            Check(Rs("GetFileSize", (long)name) == 700 && got.SequenceEqual(two), "a second write of the name is what reads see at once");
            Check(Rs("FileDelete", (long)N.Str("old.dat")) == 1 && Rs("FileExists", (long)N.Str("old.dat")) == 0 && Rs("GetFileCount") == 31 && File.Exists(Path.Combine(remote, "old.dat")), "a delete is a tombstone: gone for every read while the file is still on disk");
            Check(Rs("FileDelete", (long)N.Str("old.dat")) == 0, "deleting it again answers false");
            Marshal.WriteInt32(sz, 0);
            string? shared = null;
            RemoteStorage.Server = (method, path, body) => { shared = J.S(body, "FileName") + ":" + J.S(body, "ContentBase64"); return (0, null); };
            Rs("FileShare", (long)name); RemoteStorage.Drain();
            Check(shared == "save1.dat:" + Convert.ToBase64String(two), "FileShare uploads the staged bytes");
            RemoteStorage.Server = oldServer;

            // an outside edit of a file with no staged entry stays visible (reads keep hitting the disk)
            File.WriteAllBytes(Path.Combine(remote, "ext.dat"), new byte[] { 1, 2, 3 });
            var e1 = Rs("FileRead", (long)N.Str("ext.dat"), (long)buf, 16);
            File.WriteAllBytes(Path.Combine(remote, "ext.dat"), new byte[] { 4, 5, 6, 7 });
            var e2 = Rs("FileRead", (long)N.Str("ext.dat"), (long)buf, 16);
            Check(e1 == 3 && e2 == 4 && Marshal.ReadByte(buf) == 4, "an external edit of an unstaged file is read from disk, not from a cache");

            // release the disk step: order, content, completion
            gate.Set();
            Check(RemoteStorage.Flush(10000), "the write lane flushes after the disk step recovers");
            Check(CallResult(call) == 1 && CallResult(call2) == 1, "both calls complete with OK after their persist");
            Check(File.ReadAllBytes(Path.Combine(remote, "save1.dat")).SequenceEqual(two) && !File.Exists(Path.Combine(remote, "old.dat")), "the file on disk is byte-identical to the latest write and the delete went through");
            int n1; lock (persisted) n1 = persisted.Count(x => x == "save1.dat");
            Check(n1 <= 2, "persists of save1.dat: " + n1 + " (the first was already in flight when the second was staged; the latest content won)");

            // a failing persist completes with a failure and retires the staged entry
            fail = true;
            var cf = (ulong)Rs("FileWriteAsync", (long)N.Str("bad.dat"), (long)Bytes(one), one.Length);
            RemoteStorage.Flush(10000);
            Check(CallResult(cf) == 2 && Rs("FileExists", (long)N.Str("bad.dat")) == 0, "a persist that fails completes the call with a failure and the file does not exist");
            fail = false;

            // a write replaced by a newer one while the lane is busy finishes with the result of the newer one (never OK for data that did not reach the disk)
            gate.Reset(); fail = true;
            var blk = (ulong)Rs("FileWriteAsync", (long)N.Str("blk.dat"), (long)Bytes(one), one.Length);
            Thread.Sleep(100);
            var c1 = (ulong)Rs("FileWriteAsync", (long)N.Str("chain.dat"), (long)Bytes(one), one.Length);
            var c2 = (ulong)Rs("FileWriteAsync", (long)N.Str("chain.dat"), (long)Bytes(two), two.Length);
            gate.Set(); RemoteStorage.Flush(10000);
            Check(CallResult(c1) == 2 && CallResult(c2) == 2 && CallResult(blk) == 2, "a replaced write reports the failure of the write that replaced it (results " + CallResult(c1) + "," + CallResult(c2) + ")");
            fail = false;

            // a delete whose persist fails stays staged (reads keep seeing it deleted), is retried, and the disk file is untouched
            File.WriteAllBytes(Path.Combine(remote, "keep.dat"), one);
            fail = true; int k0; lock (persisted) k0 = persisted.Count(x => x == "keep.dat");
            Check(Rs("FileDelete", (long)N.Str("keep.dat")) == 1, "delete of a file on disk answers true");
            RemoteStorage.Flush(10000); Thread.Sleep(1200);
            int k1; lock (persisted) k1 = persisted.Count(x => x == "keep.dat") - k0;
            Check(Rs("FileExists", (long)N.Str("keep.dat")) == 0 && File.Exists(Path.Combine(remote, "keep.dat")) && k1 == 3, "a failed delete stays deleted for reads, the file is still on disk, " + k1 + " attempts were made");
            fail = false;
            Check(Rs("FileWrite", (long)N.Str("keep.dat"), (long)Bytes(two), two.Length) == 1 && Rs("GetFileSize", (long)N.Str("keep.dat")) == 700, "a later write replaces the stuck tombstone");

            // the synchronous write stays synchronous
            var sync = Rs("FileWrite", (long)N.Str("sync.dat"), (long)Bytes(one), one.Length);
            Check(sync == 1 && File.ReadAllBytes(Path.Combine(remote, "sync.dat")).SequenceEqual(one), "FileWrite is still synchronous: the file is on disk when it returns");
        }
        finally
        {
            gate.Set(); RemoteStorage.Flush(10000);
            RemoteStorage.DiskPersist = oldPersist; RemoteStorage.Server = oldServer; N.DataDir = oldDir;
        }
    }
}
