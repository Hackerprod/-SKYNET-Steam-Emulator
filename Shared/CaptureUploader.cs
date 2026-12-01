using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading;

namespace SKYNET.Capture;

/// <summary>
/// Sends capture records (JSON lines, one string per record) from a hooked game process to the SKYNET server: POST of application/x-ndjson to one ingest URL.
/// Enqueue is O(1) and never blocks the calling (game) thread; one dedicated background thread sends. The queue is unbounded and a record is only forgotten once the
/// server answered 2xx: while the server is unreachable or refuses, the same batch is retried with a growing pause (0.25 s doubling up to 5 s). Several waiting records
/// go into one request, split at 4 MiB; a single record larger than that is sent alone.
/// Compiled into every assembly that records (the injected hook, the developer CLI's hook exe does not use it). Plain HttpWebRequest, no proxy.
/// </summary>
internal sealed class CaptureUploader
{
    private const int BatchBytes = 4 * 1024 * 1024;

    private readonly string _url;
    private readonly ConcurrentQueue<string> _queue = new ConcurrentQueue<string>();
    private readonly ManualResetEventSlim _signal = new ManualResetEventSlim(false);
    private long _enqueued, _acked, _requests, _failures;
    private string _lastError = "";

    /// <param name="url">Full ingest URL, e.g. http://host:27080/api/captures/&lt;session&gt;/net.</param>
    /// <param name="onThreadStart">Runs first on the sender thread (a hook uses it to exclude that thread from its own detours).</param>
    public CaptureUploader(string url, Action? onThreadStart = null)
    {
        _url = url;
        new Thread(() => Loop(onThreadStart)) { IsBackground = true, Name = "skynet-capture-upload" }.Start();
    }

    /// <summary>Records handed over / acknowledged by the server / requests that failed so far.</summary>
    public long Enqueued => Interlocked.Read(ref _enqueued);
    public long Acked => Interlocked.Read(ref _acked);
    public long Failures => Interlocked.Read(ref _failures);
    public string LastError => _lastError;

    /// <summary>Queues one record (a complete JSON object; the line break is added when missing).</summary>
    public void Enqueue(string line)
    {
        if (line.Length == 0 || line[line.Length - 1] != '\n') line += "\n";
        Interlocked.Increment(ref _enqueued);
        _queue.Enqueue(line);
        if (!_signal.IsSet) _signal.Set();
    }

    /// <summary>Waits until every record queued so far is acknowledged by the server (tests, shutdown); false on timeout.</summary>
    public bool Flush(int timeoutMs)
    {
        var until = Environment.TickCount + timeoutMs;
        while (Interlocked.Read(ref _acked) < Interlocked.Read(ref _enqueued))
        {
            if (Environment.TickCount - until >= 0) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    private void Loop(Action? onThreadStart)
    {
        try { onThreadStart?.Invoke(); } catch { }
        string? carry = null;
        var ms = new MemoryStream();
        while (true)
        {
            if (carry == null && _queue.IsEmpty)
            {
                _signal.Reset();
                if (_queue.IsEmpty) _signal.Wait();
                continue;
            }
            ms.SetLength(0);
            var count = 0;
            while (true)
            {
                string? line = carry;
                carry = null;
                if (line == null && !_queue.TryDequeue(out line)) break;
                var bytes = Encoding.UTF8.GetBytes(line);
                if (ms.Length > 0 && ms.Length + bytes.Length > BatchBytes) { carry = line; break; }
                ms.Write(bytes, 0, bytes.Length);
                count++;
                if (ms.Length >= BatchBytes) break;
            }
            if (count == 0) continue;
            var body = ms.ToArray();
            var pause = 250;
            while (!Post(body))
            {
                Interlocked.Increment(ref _failures);
                Thread.Sleep(pause);
                pause = Math.Min(pause * 2, 5000);
            }
            Interlocked.Add(ref _acked, count);
        }
    }

    private bool Post(byte[] body)
    {
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(_url);
            req.Method = "POST";
            req.ContentType = "application/x-ndjson";
            req.Proxy = null;
            req.KeepAlive = true;
            req.ServicePoint.Expect100Continue = false;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            req.ContentLength = body.Length;
            using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                var code = (int)resp.StatusCode;
                if (code >= 200 && code < 300) { Interlocked.Increment(ref _requests); return true; }
                _lastError = "HTTP " + code;
                return false;
            }
        }
        catch (WebException ex)
        {
            _lastError = ex.Status == WebExceptionStatus.ProtocolError && ex.Response is HttpWebResponse r ? "HTTP " + (int)r.StatusCode : ex.Message;
            try { ex.Response?.Close(); } catch { }
            return false;
        }
        catch (Exception ex) { _lastError = ex.Message; return false; }
    }
}
