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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] public static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);
    [DllImport("kernel32.dll")] public static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibrary(string path);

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
