using System.Collections.Concurrent;

namespace SKYNET_server.Services.Backends;

public sealed record BackendTraceEntry(long Seq, DateTime TimestampUtc, string Module, string Kind, string Method, string Host, string Path, int Status, long Ms, string Detail, string Session = "");

public sealed class BackendCounters
{
    public long Requests;
    public long Emulated;
    public long Forwarded;
    public long Errors;
    public long WsOpened;
    public long WsFrames;
    public long LastRequestTicks;
}

/// <summary>In-memory ring of what the modules did (requests, module log lines, errors, reloads) plus per-module counters.</summary>
public sealed class BackendTraceService
{
    private const int Capacity = 2000;

    private readonly object _sync = new();
    private readonly Queue<BackendTraceEntry> _entries = new();
    private readonly ConcurrentDictionary<string, BackendCounters> _counters = new(StringComparer.Ordinal);
    private long _seq;

    /// <param name="kind">respond, forward, error, ws-open, ws-close, log, or reload.</param>
    /// <param name="session">The capture session the request travelled through (empty when unknown).</param>
    public void Record(string module, string kind, string method, string host, string path, int status, long ms, string detail, string session = "")
    {
        lock (_sync)
        {
            _entries.Enqueue(new BackendTraceEntry(++_seq, DateTime.UtcNow, module, kind, method, host, path, status, ms, detail, session));
            while (_entries.Count > Capacity)
            {
                _entries.Dequeue();
            }
        }
    }

    public void Note(string module, string kind, string detail) => Record(module, kind, string.Empty, string.Empty, string.Empty, 0, 0, detail);

    public IReadOnlyList<BackendTraceEntry> GetSince(long seq)
    {
        lock (_sync)
        {
            return _entries.Where(e => e.Seq > seq).ToList();
        }
    }

    public BackendCounters Counters(string module) => _counters.GetOrAdd(module, _ => new BackendCounters());

    /// <summary>Counts an accepted WebSocket connection.</summary>
    public void CountWsOpen(string module) => Interlocked.Increment(ref Counters(module).WsOpened);

    /// <summary>Counts WebSocket frames handled for the module: messages delivered to it and frames it sent.</summary>
    public void CountWsFrames(string module, int frames) => Interlocked.Add(ref Counters(module).WsFrames, frames);

    /// <summary>Counts one answered request: mode is emulated, forward or error.</summary>
    public void Count(string module, string mode)
    {
        var counters = Counters(module);
        Interlocked.Increment(ref counters.Requests);
        Interlocked.Exchange(ref counters.LastRequestTicks, DateTime.UtcNow.Ticks);
        switch (mode)
        {
            case "emulated":
                Interlocked.Increment(ref counters.Emulated);
                break;
            case "forward":
                Interlocked.Increment(ref counters.Forwarded);
                break;
            default:
                Interlocked.Increment(ref counters.Errors);
                break;
        }
    }
}
