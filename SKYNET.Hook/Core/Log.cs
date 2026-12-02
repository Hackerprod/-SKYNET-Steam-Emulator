using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Append-only text log (steam_api[.suffix].log). <see cref="W"/> never touches the disk: it stamps the line, puts it in a queue and wakes ONE writer thread ("skynet-log"),
/// which writes whatever is queued as soon as it wakes (no batching delay: a stalled log device batches by itself, the next write simply carries everything that
/// piled up). A caller therefore never waits for the log device. Line order is the order of the calls; the stamp is taken at the call.
/// The queue holds at most <see cref="MaxQueuedChars"/> characters (diagnostics only: an unbounded queue would turn a dead disk into an out-of-memory game); lines that do not fit are
/// counted, and once the writer recovers it writes one "LOG dropped N lines" line, so a hole is never silent. Capture uploaders have their own unbounded queues and do not use this log.
/// A write that fails (IOException) is retried every 250 ms with the same bytes; nothing queued is lost while the process lives. <see cref="Flush"/> waits until everything queued before
/// the call is on disk; it is called where the process ends in an orderly way (exit, unhandled exception, last Steam pipe released, before a deliberate kill). A hard kill still loses
/// what is queued at that moment.
/// </summary>
internal static class Log
{
    private static readonly long T0 = Stopwatch.GetTimestamp();
    private static readonly object L = new object();   // open / swap of the stream only; W never takes it
    private sealed class Item { public string Text = ""; public long Ts; }
    private static readonly ConcurrentQueue<Item> Q = new ConcurrentQueue<Item>();
    private static readonly ManualResetEventSlim Wake = new ManualResetEventSlim(false);
    private static readonly object Progress = new object();   // writer -> Flush: lines written changed
    private static readonly object WriteLock = new object();  // the writer holds it while it writes; a stream swap waits for it
    private static Stream? _s;
    private static volatile bool _on;
    private static Thread? _thread;
    private static bool _exitHooked;
    private static long _queuedChars, _accepted, _written, _dropped, _dropTotal, _errors, _dropFirst, _dropLast, _lagMaxTicks;

    /// <summary>Queue bound in characters (16 MiB). A test seam lowers it.</summary>
    internal static long MaxQueuedChars = 16L << 20;

    /// <summary>Lines written to the stream so far.</summary>
    public static long Written => Interlocked.Read(ref _written);
    /// <summary>Lines dropped because the queue was full (all time).</summary>
    public static long DroppedTotal => Interlocked.Read(ref _dropTotal);
    /// <summary>Failed writes (each is retried).</summary>
    public static long Errors => Interlocked.Read(ref _errors);
    /// <summary>Longest wait between a call of <see cref="W"/> and its line reaching the stream since the last call of this method, in ms.</summary>
    public static long TakeLagMaxMs() => Interlocked.Exchange(ref _lagMaxTicks, 0) * 1000 / Stopwatch.Frequency;

    public static void Open(string dir, string fileName = "steam_api.log")
    {
        Directory.CreateDirectory(dir);
        OpenStream(new FileStream(Path.Combine(dir, fileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1));
    }

    /// <summary>Test seam of <see cref="Open"/>: the log goes to any stream. An earlier stream is flushed (best effort) and replaced.</summary>
    internal static void OpenStream(Stream stream)
    {
        lock (L)
        {
            if (_on) Flush(2000);
            Stream? old;
            lock (WriteLock) { old = _s; _s = stream; _pos0 = -1; }
            try { old?.Dispose(); } catch { }
            _on = true;
            if (_thread == null)
            {
                _thread = new Thread(Pump) { IsBackground = true, Name = "skynet-log" };
                _thread.Start();
            }
            if (!_exitHooked) { _exitHooked = true; try { AppDomain.CurrentDomain.ProcessExit += (s, e) => Flush(1000); } catch { } }
        }
    }

    // A child process that never runs Steamworks must leave no file behind: its log is only created at Activate (see OpenLazy).
    private static string? _lazyDir, _lazyFile, _lazyFirst;

    /// <summary>Like <see cref="Open"/>, but the file is created at the first <see cref="Activate"/>; lines written before that are dropped.</summary>
    public static void OpenLazy(string dir, string fileName, string firstLine) { _lazyDir = dir; _lazyFile = fileName; _lazyFirst = firstLine; }

    /// <summary>Creates the log of a lazily opened process (no-op when it is open already or was opened with <see cref="Open"/>).</summary>
    public static void Activate()
    {
        try
        {
            lock (L)
            {
                if (_lazyDir == null) return;
                var dir = _lazyDir; var first = _lazyFirst; _lazyDir = null;
                Open(dir, _lazyFile!);
                W(first!);
            }
        }
        catch { }
    }

    public static void W(string msg)
    {
        try
        {
            if (!_on) return;
            var ts = Stopwatch.GetTimestamp();
            var t = (ts - T0) / (double)Stopwatch.Frequency;
            var text = t.ToString("F3") + " [" + Environment.CurrentManagedThreadId + "] " + msg + "\r\n";
            if (Interlocked.Add(ref _queuedChars, text.Length) > MaxQueuedChars)
            {
                Interlocked.Add(ref _queuedChars, -text.Length);
                Interlocked.Increment(ref _dropped); Interlocked.Increment(ref _dropTotal);
                Interlocked.CompareExchange(ref _dropFirst, ts, 0);
                Interlocked.Exchange(ref _dropLast, ts);
                Wake.Set();
                return;
            }
            Interlocked.Increment(ref _accepted);
            Q.Enqueue(new Item { Text = text, Ts = ts });
            Wake.Set();
        }
        catch { }
    }

    /// <summary>Waits until every line accepted before this call is written (true) or the timeout passes (false: the device is stalled).</summary>
    public static bool Flush(int timeoutMs)
    {
        if (!_on) return true;
        var target = Interlocked.Read(ref _accepted);
        var end = Stopwatch.StartNew();
        Wake.Set();
        lock (Progress)
        {
            while (Interlocked.Read(ref _written) < target)
            {
                var left = timeoutMs - (int)end.ElapsedMilliseconds;
                if (left <= 0 || !Monitor.Wait(Progress, left)) return Interlocked.Read(ref _written) >= target;
            }
        }
        return true;
    }

    private const int BatchChars = 1 << 20;

    // The batch being written lives in fields so that an unexpected exception in the loop (an out-of-memory while building a batch, say) restarts the loop without losing or repeating it.
    private static byte[]? _pending; private static long _pendingLines, _pendingChars, _oldest, _pos0 = -1;
    private static bool _wrote;   // the pending bytes were handed to the stream; only the flush is left to retry
    private static int _pumpFaults;

    private static void Pump()
    {
        while (true)
        {
            try { PumpLoop(); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                if (Interlocked.Increment(ref _pumpFaults) <= 5) W("LOG writer fault: " + ex.GetType().Name + ": " + ex.Message);
                Thread.Sleep(250);
            }
        }
    }

    private static void PumpLoop()
    {
        var enc = new UTF8Encoding(false);
        while (true)
        {
            Wake.Wait(); Wake.Reset();
            while (true)
            {
                if (_pending == null)
                {
                    var sb = new StringBuilder();
                    long lines = 0, chars = 0, oldest = 0;
                    while (sb.Length < BatchChars && Q.TryDequeue(out var it))
                    {
                        if (oldest == 0) oldest = it.Ts;
                        sb.Append(it.Text); lines++; chars += it.Text.Length;
                    }
                    var d = Q.IsEmpty ? Interlocked.Exchange(ref _dropped, 0) : 0;
                    if (d > 0)
                    {
                        var a = (Interlocked.Exchange(ref _dropFirst, 0) - T0) / (double)Stopwatch.Frequency; var b = (Interlocked.Read(ref _dropLast) - T0) / (double)Stopwatch.Frequency;
                        var now = (Stopwatch.GetTimestamp() - T0) / (double)Stopwatch.Frequency;
                        sb.Append(now.ToString("F3") + " [" + Environment.CurrentManagedThreadId + "] LOG dropped " + d + " lines (queue full while the log device was stalled) t=" + a.ToString("F3") + ".." + b.ToString("F3") + "\r\n");
                    }
                    if (sb.Length == 0) break;
                    _pendingLines = lines; _pendingChars = chars; _oldest = oldest; _wrote = false; _pos0 = -1;
                    _pending = enc.GetBytes(sb.ToString());
                }
                try
                {
                    lock (WriteLock)
                    {
                        var s = _s!;
                        if (!_wrote)
                        {
                            // A failed write may have left a torn tail (disk full): cut back to where this batch started before writing it again.
                            if (_pos0 >= 0 && s.CanSeek && s.Length != _pos0) s.SetLength(_pos0);
                            else if (_pos0 < 0 && s.CanSeek) _pos0 = s.Length;
                            s.Write(_pending, 0, _pending.Length);
                            _wrote = true;
                        }
                        s.Flush();   // a failure here retries the flush only: the bytes are already in the stream
                    }
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _errors);
                    Thread.Sleep(250);
                    continue;
                }
                _pending = null;
                if (_oldest != 0)
                {
                    var lag = Stopwatch.GetTimestamp() - _oldest;
                    long cur;
                    while (lag > (cur = Interlocked.Read(ref _lagMaxTicks)) && Interlocked.CompareExchange(ref _lagMaxTicks, lag, cur) != cur) { }
                }
                Interlocked.Add(ref _queuedChars, -_pendingChars);
                lock (Progress) { Interlocked.Add(ref _written, _pendingLines); Monitor.PulseAll(Progress); }
            }
        }
    }
}
