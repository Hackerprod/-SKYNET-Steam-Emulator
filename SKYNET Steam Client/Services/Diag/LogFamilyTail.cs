using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET.Client.Diag;

/// <summary>One complete line of a hook log, as received.</summary>
public sealed class LogLine
{
    public string File = "";
    /// <summary>The pid in the file name (`steam_api.pid4312.log`), 0 for the root's own log.</summary>
    public int Pid;
    /// <summary>The line without its `seconds [tid] ` stamp.</summary>
    public string Msg = "";
    public string Raw = "";
}

/// <summary>
/// Reads, read-only, only what the hook appended to the whole log family of one run: `steam_api[.suffix].log` and the child logs `steam_api[.suffix].pid&lt;N&gt;.log`.
/// The start offset of every file is its length before the launch (a file that does not exist yet starts at 0), so lines of earlier runs never count. Files are opened with FileShare.ReadWrite|Delete
/// and never renamed, deleted or truncated. A partial last line waits for its newline; a file that became shorter than the saved offset is clamped to its new length.
/// </summary>
public sealed class LogFamilyTail : IDisposable
{
    private sealed class State { public long Offset; public byte[] Partial = Array.Empty<byte>(); public FileStream? Fs; }

    private readonly string _dir;
    private readonly Regex _log, _hits;
    private readonly int _maxRead;
    private readonly Dictionary<string, State> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test seams: bytes read and directory listings made since the object was created.</summary>
    public long BytesRead, Listings;
    /// <summary>Self-check seams: instances created and bytes read / listings made by all of them (all 0 when no game was diagnosed).</summary>
    public static int Created;
    public static long TotalBytesRead, TotalListings, TotalOpens;

    public LogFamilyTail(string dir, string suffix, int maxReadPerFile = 256 * 1024)
    {
        _dir = dir; _maxRead = maxReadPerFile; Interlocked.Increment(ref Created);
        var s = string.IsNullOrEmpty(suffix) ? "" : @"\." + Regex.Escape(suffix);
        _log = new Regex(@"^steam_api" + s + @"(?:\.pid(\d+))?\.log$", RegexOptions.IgnoreCase);
        _hits = new Regex(@"^steam_api" + s + @"(?:\.pid(\d+))?\.hits\.tsv$", RegexOptions.IgnoreCase);
    }

    private static FileStream Open(string path) { Interlocked.Increment(ref TotalOpens); return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1); }

    public void Dispose() { foreach (var s in _files.Values) { try { s.Fs?.Dispose(); } catch { } s.Fs = null; } }

    /// <summary>Records the length of every family file that exists now. Called before the game starts.</summary>
    public void Snapshot()
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            foreach (var f in Directory.GetFiles(_dir, "steam_api*.log"))
            {
                var name = Path.GetFileName(f);
                if (!_log.IsMatch(name)) continue;
                try { _files[name] = new State { Offset = new FileInfo(f).Length }; } catch { }
            }
        }
        catch { }
    }

    /// <summary>Everything appended since the last call, oldest first (per file in file order). <paramref name="grew"/> is true when any file had new bytes.</summary>
    public List<LogLine> Poll(out bool grew)
    {
        grew = false;
        var lines = new List<LogLine>();
        string[] names;
        try
        {
            if (!Directory.Exists(_dir)) return lines;
            Listings++; Interlocked.Increment(ref TotalListings);
            names = Directory.GetFiles(_dir, "steam_api*.log");
        }
        catch { return lines; }
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);
        foreach (var path in names)
        {
            var name = Path.GetFileName(path);
            var m = _log.Match(name);
            if (!m.Success) continue;
            if (!_files.TryGetValue(name, out var st)) _files[name] = st = new State();
            try
            {
                // The handle stays open between polls: opening a file costs far more than asking an open handle for its length (and real-time scanners look at every open).
                var fs = st.Fs ?? (st.Fs = Open(path));
                var len = fs.Length;
                if (len < st.Offset) { st.Offset = len; st.Partial = Array.Empty<byte>(); continue; }
                if (len == st.Offset) continue;
                var want = (int)Math.Min(len - st.Offset, _maxRead);
                var buf = new byte[want];
                fs.Position = st.Offset;
                var got = 0;
                while (got < want) { var n = fs.Read(buf, got, want - got); if (n <= 0) break; got += n; }
                st.Offset += got; BytesRead += got; Interlocked.Add(ref TotalBytesRead, got);
                if (got > 0) grew = true;
                var pid = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0;
                Split(st, buf, got, name, pid, lines);
            }
            catch { try { st.Fs?.Dispose(); } catch { } st.Fs = null; /* try again next tick */ }
        }
        return lines;
    }

    private static void Split(State st, byte[] buf, int count, string file, int pid, List<LogLine> lines)
    {
        var all = new byte[st.Partial.Length + count];
        Buffer.BlockCopy(st.Partial, 0, all, 0, st.Partial.Length);
        Buffer.BlockCopy(buf, 0, all, st.Partial.Length, count);
        var start = 0;
        for (var i = 0; i < all.Length; i++)
        {
            if (all[i] != (byte)'\n') continue;
            lines.Add(Make(all, start, i - start, file, pid));
            start = i + 1;
        }
        var rest = all.Length - start;
        if (rest > 64 * 1024) { lines.Add(Make(all, start, rest, file, pid)); rest = 0; }   // a line without a newline for 64 KiB is not going to finish
        var keep = new byte[rest];
        Buffer.BlockCopy(all, all.Length - rest, keep, 0, rest);
        st.Partial = keep;
    }

    private static LogLine Make(byte[] b, int off, int len, string file, int pid)
    {
        if (len > 0 && b[off + len - 1] == (byte)'\r') len--;
        var raw = Encoding.UTF8.GetString(b, off, len);
        return new LogLine { File = file, Pid = pid, Raw = raw, Msg = StripStamp(raw) };
    }

    /// <summary>`12.345 [7] message` -> `message`.</summary>
    public static string StripStamp(string raw)
    {
        var i = raw.IndexOf("] ", StringComparison.Ordinal);
        return i > 0 && i < 40 && raw.Length > 0 && char.IsDigit(raw[0]) ? raw.Substring(i + 2) : raw;
    }

    public sealed class HitsFile { public string Name = ""; public int Pid; public DateTime LastWriteUtc; }

    /// <summary>The hits files of the family with their last write time.</summary>
    public List<HitsFile> Hits()
    {
        var r = new List<HitsFile>();
        try
        {
            if (!Directory.Exists(_dir)) return r;
            foreach (var f in Directory.GetFiles(_dir, "steam_api*.hits.tsv"))
            {
                var name = Path.GetFileName(f); var m = _hits.Match(name);
                if (!m.Success) continue;
                r.Add(new HitsFile { Name = name, Pid = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0, LastWriteUtc = File.GetLastWriteTimeUtc(f) });
            }
        }
        catch { }
        return r;
    }

    /// <summary>The family's log files that exist now (for the bundle tail).</summary>
    public List<string> LogFiles()
    {
        var r = new List<string>();
        try { if (Directory.Exists(_dir)) foreach (var f in Directory.GetFiles(_dir, "steam_api*.log")) if (_log.IsMatch(Path.GetFileName(f))) r.Add(f); } catch { }
        r.Sort(StringComparer.OrdinalIgnoreCase);
        return r;
    }
}
