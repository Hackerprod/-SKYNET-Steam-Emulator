using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace SKYNET.Hook;

/// <summary>Append-only text log (steam_api[.suffix].log), flushed per line. Safe to call from any thread, never throws.</summary>
internal static class Log
{
    private static readonly object L = new object();
    private static StreamWriter? _w;
    private static readonly long T0 = Stopwatch.GetTimestamp();

    public static void Open(string dir, string fileName = "steam_api.log")
    {
        Directory.CreateDirectory(dir);
        _w = new StreamWriter(new FileStream(Path.Combine(dir, fileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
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
            var t = (Stopwatch.GetTimestamp() - T0) / (double)Stopwatch.Frequency;
            lock (L) _w?.WriteLine(t.ToString("F3") + " [" + Environment.CurrentManagedThreadId + "] " + msg);
        }
        catch { }
    }
}

internal static class N
{
    private static readonly Dictionary<string, IntPtr> Strs = new Dictionary<string, IntPtr>();

    /// <summary>Process-lifetime NUL-terminated UTF-8 copy of a string (const char* returns must stay valid).</summary>
    public static IntPtr Str(string s)
    {
        lock (Strs)
        {
            if (Strs.TryGetValue(s, out var p)) return p;
            var b = Encoding.UTF8.GetBytes(s);
            p = Marshal.AllocHGlobal(b.Length + 1);
            Marshal.Copy(b, 0, p, b.Length);
            Marshal.WriteByte(p, b.Length, 0);
            Strs[s] = p;
            return p;
        }
    }

    public static string ReadStr(long p) => p == 0 ? "" : SKYNET.Iface.Mem.ReadString((IntPtr)p);

    [DllImport("kernel32.dll")] private static extern void GetCurrentThreadStackLimits(out UIntPtr low, out UIntPtr high);

    /// <summary>True when the pointer lies inside this thread's stack: a small struct returned through a hidden pointer is a caller local, while a plain x64 caller keeps the first argument (a handle) in the same register and expects the struct in RAX.</summary>
    public static bool OnCallerStack(long p)
    {
        GetCurrentThreadStackLimits(out var low, out var high);
        return (ulong)p >= (ulong)low && (ulong)p < (ulong)high;
    }

    /// <summary>Zero size bytes at the hidden return pointer and hand it back (an RAX-returned struct has no pointer here: answer 0 = zeroed).</summary>
    public static long Zeroed(long p, int size)
    {
        if (p < 0x10000) return 0;
        for (var i = 0; i < size; i++) Marshal.WriteByte((IntPtr)p, i, 0);
        return p;
    }

    /// <summary>Folder the hook keeps its files in (log, hit table, per-account storage, persisted state); set once at startup.</summary>
    public static string DataDir { get; set; } = "";

    /// <summary>Path of a file or folder under <see cref="DataDir"/>.</summary>
    public static string DataPath(params string[] parts) => Path.Combine(new[] { DataDir }.Concat(parts).ToArray());

    /// <summary>A zero-filled callback/result structure of <paramref name="size"/> bytes, filled by <paramref name="fill"/>.</summary>
    public static byte[] Struct(int size, Action<byte[]> fill) { var b = new byte[size]; fill(b); return b; }

    public static void W32(byte[] b, int at, int v) => BitConverter.GetBytes(v).CopyTo(b, at);
    public static void W64(byte[] b, int at, ulong v) => BitConverter.GetBytes(v).CopyTo(b, at);
}

/// <summary>Tiny JSON helpers over JavaScriptSerializer (case-insensitive lookups; ids may arrive as numbers or strings).</summary>
internal static class J
{
    private static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    public static object? Parse(string s) { try { return Ser.DeserializeObject(s); } catch { return null; } }
    public static string Dump(object o) => Ser.Serialize(o);

    public static object? Get(object? o, string key)
    {
        if (o is IDictionary<string, object> d)
            foreach (var kv in d) if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }

    public static string S(object? o, string key) => Get(o, key)?.ToString() ?? "";
    public static ulong U64(object? o, string key) { var v = Get(o, key); try { return v == null ? 0 : v is string s ? ulong.Parse(s) : Convert.ToUInt64(v); } catch { return 0; } }
    public static int I(object? o, string key) { var v = Get(o, key); try { return v == null ? 0 : Convert.ToInt32(v); } catch { return 0; } }
    public static bool B(object? o, string key) { var v = Get(o, key); return v is bool b && b; }
    public static List<object> L(object? o, string key) => Get(o, key) is System.Collections.IEnumerable e && !(Get(o, key) is string) ? e.Cast<object>().ToList() : new List<object>();
}
