using System.Collections.Concurrent;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Captures;

/// <summary>Shared line indexes of the capture files, one per file, created on first use and kept up to date on every access.</summary>
public sealed class CaptureIndexes
{
    private readonly string _root;
    private readonly ConcurrentDictionary<string, CaptureLineIndex> _indexes = new(StringComparer.OrdinalIgnoreCase);

    public CaptureIndexes(CaptureStore store)
    {
        _root = store.Root;
    }

    public string SessionDirectory(string session) => Path.Combine(_root, session);

    /// <summary>Drops the line indexes of every file of a session.</summary>
    public void Forget(string session)
    {
        var folder = Path.Combine(_root, session) + Path.DirectorySeparatorChar;
        foreach (var path in _indexes.Keys.Where(p => p.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
        {
            _indexes.TryRemove(path, out _);
        }
    }

    /// <summary>The index of session/file.jsonl, extended with whatever was appended since the last access.</summary>
    public CaptureLineIndex Get(string session, string file)
    {
        var path = Path.Combine(_root, session, file);
        var index = _indexes.GetOrAdd(path, p => new CaptureLineIndex(p));
        index.Update();
        return index;
    }
}
