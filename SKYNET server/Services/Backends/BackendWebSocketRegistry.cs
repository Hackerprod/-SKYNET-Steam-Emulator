namespace SKYNET_server.Services.Backends;

/// <summary>
/// The open WebSocket connections of the modules. An entry is reserved before the module's <c>open</c> runs (it counts towards the module's cap),
/// committed under the module lock once the module accepted, and removed when the connection ends. Closing a module only signals; the relay does the closing.
/// </summary>
public sealed class BackendWebSocketRegistry
{
    internal sealed class Entry
    {
        public Entry(int id, string module)
        {
            Id = id;
            Module = module;
            Release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public int Id { get; }

        public string Module { get; }

        public DateTime OpenedUtc { get; } = DateTime.UtcNow;

        /// <summary>Set at commit; the runtime generation the module's <c>open</c> ran in.</summary>
        public int Generation { get; set; }

        public BackendRequest? Request { get; set; }

        public bool Committed { get; set; }

        public TaskCompletionSource<int> Release { get; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<int, Entry> _entries = [];
    private int _next;

    /// <summary>A new entry with a fresh connection id, or null when the module already has <paramref name="limit"/> connections.</summary>
    internal Entry? Reserve(string module, int limit)
    {
        lock (_sync)
        {
            if (_entries.Values.Count(e => e.Module == module) >= limit)
            {
                return null;
            }

            var entry = new Entry(Interlocked.Increment(ref _next), module);
            _entries[entry.Id] = entry;
            return entry;
        }
    }

    internal void Commit(Entry entry, int generation, BackendRequest request)
    {
        lock (_sync)
        {
            entry.Generation = generation;
            entry.Request = request;
            entry.Committed = true;
        }
    }

    internal Entry? Find(int id)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(id, out var entry) && entry.Committed ? entry : null;
        }
    }

    internal Entry? Remove(int id)
    {
        lock (_sync)
        {
            return _entries.Remove(id, out var entry) ? entry : null;
        }
    }

    /// <summary>Tells every open connection of the module to close with <paramref name="code"/>. Signal only: continuations run on the thread pool, never under the caller's lock.</summary>
    public void CloseModule(string module, int code)
    {
        List<Entry> hit;
        lock (_sync)
        {
            hit = _entries.Values.Where(e => e.Module == module && e.Committed).ToList();
        }

        foreach (var entry in hit)
        {
            entry.Release.TrySetResult(code);
        }
    }

    public int ActiveCount(string module)
    {
        lock (_sync)
        {
            return _entries.Values.Count(e => e.Module == module && e.Committed);
        }
    }
}
