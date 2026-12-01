using System.Collections.Concurrent;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// Server-side storage of captures: <c>&lt;root&gt;\&lt;session&gt;\{gc,net,flows}.jsonl</c> plus <c>bodies\</c>.
/// Appends are serialised per file; record counts are tracked in memory and recomputed from disk when unknown.
/// Nothing is ever dropped: every append goes straight to disk.
/// </summary>
public sealed class CaptureStore
{
    /// <summary>Largest accepted ingest request body. A single record may be large, so the cap is generous.</summary>
    public const int MaxIngestBytes = 64 * 1024 * 1024;

    private static readonly string[] InfoFiles = ["gc", "net", "flows"];

    private sealed class FileState
    {
        public readonly object Gate = new();
        public bool Loaded;
        public long Records;
        public long Bytes;
        public DateTime LastUtc;
    }

    private readonly string _root;
    private readonly ConcurrentDictionary<string, FileState> _states = new(StringComparer.OrdinalIgnoreCase);

    public CaptureStore(string root)
    {
        _root = root;
    }

    public string Root => _root;

    internal static bool IsName(string value, int maxLength)
    {
        if (value.Length == 0 || value.Length > maxLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            var ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Session folder names: the name grammar, and never only dots (that would address a parent folder).</summary>
    public static bool IsValidSession(string session)
    {
        return IsFileName(session, 64) && session.Any(c => c != '.');
    }

    /// <summary>A name that is one plain file or folder name on Windows too: the name grammar, no trailing dot (it would alias the name without it) and no device name (CON, NUL, COM1, ...).</summary>
    public static bool IsFileName(string value, int maxLength)
    {
        if (!IsName(value, maxLength) || value.EndsWith('.'))
        {
            return false;
        }

        var stem = value.Split('.')[0].ToUpperInvariant();
        return !(stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9'));
    }

    /// <summary>Handles one ingest request. Returns the HTTP status: 204 appended, 400 bad session or empty body, 404 unknown file, 413 too large.</summary>
    public int Ingest(string session, string file, ReadOnlySpan<byte> body)
    {
        if (!IsValidSession(session))
        {
            return 400;
        }

        if (file != "gc" && file != "net")
        {
            return 404;
        }

        if (body.Length == 0)
        {
            return 400;
        }

        if (body.Length > MaxIngestBytes)
        {
            return 413;
        }

        Append(session, file, body);
        return 204;
    }

    /// <summary>Appends complete UTF-8 JSON lines to <c>&lt;session&gt;\&lt;file&gt;.jsonl</c>; a missing final newline is added.</summary>
    public void Append(string session, string file, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return;
        }

        var state = _states.GetOrAdd(session + "/" + file, _ => new FileState());
        var dir = Path.Combine(_root, session);
        var path = Path.Combine(dir, file + ".jsonl");
        lock (state.Gate)
        {
            Directory.CreateDirectory(dir);
            if (!state.Loaded)
            {
                Load(state, path);
            }

            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Write(data);
                var endsWithNewline = data[^1] == (byte)'\n';
                if (!endsWithNewline)
                {
                    fs.WriteByte((byte)'\n');
                }

                state.Records += data.Count((byte)'\n') + (endsWithNewline ? 0 : 1);
                state.Bytes += data.Length + (endsWithNewline ? 0 : 1);
            }

            state.LastUtc = DateTime.UtcNow;
        }
    }

    /// <summary>Writes a complete body sidecar to <c>&lt;session&gt;\bodies\&lt;name&gt;</c>.</summary>
    public void WriteBody(string session, string name, ReadOnlySpan<byte> data)
    {
        var dir = Path.Combine(_root, session, "bodies");
        Directory.CreateDirectory(dir);
        using var fs = new FileStream(Path.Combine(dir, name), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Write(data);
    }

    private static void Load(FileState state, string path)
    {
        state.Loaded = true;
        if (!File.Exists(path))
        {
            return;
        }

        long records = 0;
        var buffer = new byte[64 * 1024];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            records += buffer.AsSpan(0, read).Count((byte)'\n');
        }

        state.Records = records;
        state.Bytes = fs.Length;
        state.LastUtc = File.GetLastWriteTimeUtc(path);
    }

    /// <summary>
    /// Deletes the whole session folder and forgets its in-memory state. False when the session is invalid or does not exist.
    /// Open readers and a recorder that is still appending are tolerated: the removal is retried while handles are closing.
    /// </summary>
    public bool Delete(string session)
    {
        if (!IsValidSession(session))
        {
            return false;
        }

        var dir = Path.GetFullPath(Path.Combine(_root, session));
        var rootFull = Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!dir.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir))
        {
            return false;
        }

        var prefix = session + "/";
        for (var attempt = 0; ; attempt++)
        {
            var gates = _states.Where(s => s.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            try
            {
                // Appends of this session wait on these gates, so none lands in the middle of the removal.
                return RemoveFolder(dir, gates);
            }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && attempt < 20)
            {
                if (!Directory.Exists(dir))
                {
                    return true;
                }

                Thread.Sleep(50);
            }
        }
    }

    private bool RemoveFolder(string dir, List<KeyValuePair<string, FileState>> gates)
    {
        var held = new List<object>();
        try
        {
            foreach (var gate in gates)
            {
                Monitor.Enter(gate.Value.Gate);
                held.Add(gate.Value.Gate);
            }

            Directory.Delete(dir, true);
            foreach (var gate in gates)
            {
                _states.TryRemove(gate.Key, out _);
            }

            return true;
        }
        finally
        {
            foreach (var gate in held)
            {
                Monitor.Exit(gate);
            }
        }
    }

    /// <summary>Info for one session (zeros for files that do not exist yet).</summary>
    public Dictionary<string, object?> Info(string session)
    {
        var files = new Dictionary<string, object?>();
        foreach (var file in InfoFiles)
        {
            long records = 0;
            long bytes = 0;
            string? last = null;
            var path = Path.Combine(_root, session, file + ".jsonl");
            if (File.Exists(path))
            {
                var state = _states.GetOrAdd(session + "/" + file, _ => new FileState());
                lock (state.Gate)
                {
                    if (!state.Loaded)
                    {
                        Load(state, path);
                    }

                    records = state.Records;
                    bytes = state.Bytes;
                    last = state.LastUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
                }
            }

            files[file] = new Dictionary<string, object?> { ["records"] = records, ["bytes"] = bytes, ["lastUtc"] = last };
        }

        return new Dictionary<string, object?> { ["session"] = session, ["files"] = files };
    }

    /// <summary>All sessions, newest first.</summary>
    public List<Dictionary<string, object?>> List()
    {
        var result = new List<Dictionary<string, object?>>();
        if (!Directory.Exists(_root))
        {
            return result;
        }

        foreach (var dir in new DirectoryInfo(_root).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc))
        {
            if (IsValidSession(dir.Name))
            {
                result.Add(Info(dir.Name));
            }
        }

        return result;
    }
}
