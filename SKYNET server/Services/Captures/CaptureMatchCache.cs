namespace SKYNET_server.Services.Captures;

/// <summary>
/// Remembers the ids matching a filter, so paging through a filtered list of a huge file scans it once.
/// An entry is tied to the number of records it was built for, so a growing file simply builds a new one.
/// </summary>
public sealed class CaptureMatchCache
{
    public const char KeySeparator = '\u0002';
    private const int MaxEntries = 8;
    private readonly object _gate = new();
    private readonly List<(string Key, int[] Ids)> _entries = new();

    /// <summary>Drops the entries of one session (keys start with the session name followed by the key separator).</summary>
    public void RemoveSession(string session)
    {
        var prefix = session + KeySeparator;
        lock (_gate)
        {
            _entries.RemoveAll(e => e.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int[] GetOrBuild(string key, Func<int[]> build)
    {
        lock (_gate)
        {
            var hit = _entries.FindIndex(e => e.Key == key);
            if (hit >= 0)
            {
                var entry = _entries[hit];
                _entries.RemoveAt(hit);
                _entries.Add(entry);
                return entry.Ids;
            }
        }

        var ids = build();
        lock (_gate)
        {
            _entries.Add((key, ids));
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveAt(0);
            }
        }

        return ids;
    }
}
