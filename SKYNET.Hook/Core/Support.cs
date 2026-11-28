using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace SKYNET.Hook;

/// <summary>Append-only text log (steam_api[.suffix].log, same name rule as the emulator), flushed per line. Safe to call from any thread, never throws.</summary>
internal static class Log
{
    private static readonly object L = new object();
    private static StreamWriter? _w;
    private static readonly long T0 = Stopwatch.GetTimestamp();
    public static string Dir = "";

    public static void Open(string dir, string fileName = "steam_api.log")
    {
        Dir = dir;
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

    /// <summary>Append a line to another file of the out dir (jsonl evidence files).</summary>
    public static void File2(string name, string line)
    {
        try { lock (L) File.AppendAllText(Path.Combine(Dir, name), line + "\n"); } catch { }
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

/// <summary>Diagnostics: who ends the process? (EasyHook LocalHook on kernelbase!ExitProcess, original still called.)</summary>
internal static class Diag
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ExitD(uint code);
    [DllImport("ntdll.dll", EntryPoint = "RtlExitUserProcess")] private static extern void ExitProcess(uint code);
    [DllImport("ntdll.dll")] private static extern ushort RtlCaptureStackBackTrace(uint skip, uint count, IntPtr[] frames, out uint hash);
    [DllImport("ntdll.dll")] private static extern IntPtr RtlPcToFileHeader(IntPtr pc, out IntPtr baseOfImage);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileName(IntPtr module, StringBuilder name, uint size);
    private static EasyHook.LocalHook? _h, _h2;
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int TermD(IntPtr h, int code);
    [DllImport("ntdll.dll")] private static extern int NtTerminateProcess(IntPtr h, int code);

    public static void HookExit()
    {
        try
        {
            var addr = N.GetProcAddress(N.GetModuleHandle("ntdll.dll"), "RtlExitUserProcess");
            _h = EasyHook.LocalHook.Create(addr, new ExitD(code =>
            {
                try { Log.W("ExitProcess(" + code + ") called from: " + Stack()); } catch { }
                ExitProcess(code);
            }), null);
            _h2 = EasyHook.LocalHook.Create(N.GetProcAddress(N.GetModuleHandle("ntdll.dll"), "NtTerminateProcess"), new TermD((h, code) =>
            {
                try { Log.W("NtTerminateProcess(handle=" + h + ", code=" + code + ") from: " + Stack()); } catch { }
                return NtTerminateProcess(h, code);
            }), null);
            _h2.ThreadACL.SetExclusiveACL(new int[] { 0 });
            _h.ThreadACL.SetExclusiveACL(new int[] { 0 });
            Log.W("ExitProcess diagnostic hook installed");
        }
        catch (Exception ex) { Log.W("ExitProcess hook failed: " + ex.Message); }
    }

    public static string Stack()
    {
        var f = new IntPtr[24]; var n = RtlCaptureStackBackTrace(1, 24, f, out _);
        var sb = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            if (RtlPcToFileHeader(f[i], out var img) == IntPtr.Zero) { sb.Append("jit "); continue; }
            var nm = new StringBuilder(260); GetModuleFileName(img, nm, 260);
            sb.Append(Path.GetFileName(nm.ToString())).Append("+0x").Append(((long)f[i] - (long)img).ToString("X")).Append(' ');
        }
        return sb.ToString();
    }
}
