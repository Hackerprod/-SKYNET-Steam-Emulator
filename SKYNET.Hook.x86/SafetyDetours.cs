using System.Runtime.InteropServices;
using EasyHook;

namespace SKYNET.Hook;

/// <summary>
/// Launch guards of the 32-bit hook: a game that calls SteamAPI_RestartAppIfNecessary (or any code that tries to open steam:// or steam.exe) must never start the real Steam client.
/// Inline detours on shell32!ShellExecuteW/A, ShellExecuteExW/A and kernelbase!CreateProcessInternalW refuse such a call (return code 5 / FALSE, last error 5) and log it.
/// Fail closed: a guard that cannot read its arguments refuses the call, and Install returns false when any detour could not be installed (the caller aborts the launch).
/// </summary>
internal static unsafe class SafetyDetours
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr ShellExecD(IntPtr hwnd, IntPtr verb, IntPtr file, IntPtr args, IntPtr dir, int show);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ShellExecExD(IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateProcD(IntPtr token, IntPtr app, IntPtr cmd, IntPtr pa, IntPtr ta, int inherit, uint flags, IntPtr env, IntPtr dir, IntPtr si, IntPtr pi, IntPtr newToken);
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);

    private static readonly List<object> Keep = new List<object>();
    private static Action<string> _log = _ => { };
    public static long Blocked;
    /// <summary>Test seam: pretend this function cannot be found, so Install must fail closed.</summary>
    internal static string? ForceMissing;

    /// <summary>The policy: any text that names the steam: URL scheme or steam.exe.</summary>
    internal static bool IsForbidden(string? s) => s != null && (s.IndexOf("steam://", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("steam.exe", StringComparison.OrdinalIgnoreCase) >= 0);

    /// <summary>True (refuse) when any text is forbidden or <paramref name="read"/> throws: an argument the guard cannot read is refused, never waved through.</summary>
    internal static bool Refuse(Func<string?[]> read)
    {
        try { foreach (var t in read()) if (IsForbidden(t)) return true; return false; }
        catch { return true; }
    }

    private static string? W(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p);
    private static string? A(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p);

    private static void Say(string what, string detail)
    {
        Interlocked.Increment(ref Blocked);
        try { _log("SAFETY-BLOCKED " + what + " " + detail); } catch { }
    }

    private static void One<T>(string module, string fn, T detour, Func<IntPtr, T> real) where T : class
    {
        var addr = ForceMissing == fn ? IntPtr.Zero : LocalHook.GetProcAddress(module, fn);
        if (addr == IntPtr.Zero) throw new InvalidOperationException(module + "!" + fn + " not found");
        _real[fn] = (Delegate)(object)real(addr);          // before the hook is live: a detour never finds its original missing
        var h = LocalHook.Create(addr, (Delegate)(object)detour, null);
        h.ThreadACL.SetExclusiveACL(new[] { 0 });
        Keep.Add(h); Keep.Add(detour);
    }

    private static readonly Dictionary<string, Delegate> _real = new Dictionary<string, Delegate>();

    /// <summary>Installs the guards. Returns false (after logging) when any of them could not be installed; the caller must then not let the game run.</summary>
    public static bool Install(Action<string> log)
    {
        _log = log;
        try
        {
            var shellW = new ShellExecD((hwnd, verb, file, args, dir, show) =>
            {
                if (Refuse(() => new[] { W(verb), W(file), W(args), W(dir) })) { Say("ShellExecuteW", "file='" + Safe(() => W(file)) + "'"); SetLastError(5); return (IntPtr)5; }
                return ((ShellExecD)_real["ShellExecuteW"])(hwnd, verb, file, args, dir, show);
            });
            One("shell32.dll", "ShellExecuteW", shellW, a => (ShellExecD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecD)));
            var shellA = new ShellExecD((hwnd, verb, file, args, dir, show) =>
            {
                if (Refuse(() => new[] { A(verb), A(file), A(args), A(dir) })) { Say("ShellExecuteA", "file='" + Safe(() => A(file)) + "'"); SetLastError(5); return (IntPtr)5; }
                return ((ShellExecD)_real["ShellExecuteA"])(hwnd, verb, file, args, dir, show);
            });
            One("shell32.dll", "ShellExecuteA", shellA, a => (ShellExecD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecD)));
            // SHELLEXECUTEINFO on x86: cbSize@0 fMask@4 hwnd@8 lpVerb@12 lpFile@16 lpParameters@20 lpDirectory@24
            var exW = new ShellExecExD(info =>
            {
                if (Refuse(() => info == IntPtr.Zero ? new string?[0] : new[] { W(Marshal.ReadIntPtr(info, 12)), W(Marshal.ReadIntPtr(info, 16)), W(Marshal.ReadIntPtr(info, 20)), W(Marshal.ReadIntPtr(info, 24)) })) { Say("ShellExecuteExW", ""); SetLastError(5); return 0; }
                return ((ShellExecExD)_real["ShellExecuteExW"])(info);
            });
            One("shell32.dll", "ShellExecuteExW", exW, a => (ShellExecExD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecExD)));
            var exA = new ShellExecExD(info =>
            {
                if (Refuse(() => info == IntPtr.Zero ? new string?[0] : new[] { A(Marshal.ReadIntPtr(info, 12)), A(Marshal.ReadIntPtr(info, 16)), A(Marshal.ReadIntPtr(info, 20)), A(Marshal.ReadIntPtr(info, 24)) })) { Say("ShellExecuteExA", ""); SetLastError(5); return 0; }
                return ((ShellExecExD)_real["ShellExecuteExA"])(info);
            });
            One("shell32.dll", "ShellExecuteExA", exA, a => (ShellExecExD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecExD)));
            var cp = new CreateProcD((token, app, cmd, pa, ta, inherit, flags, env, dir, si, pi, newToken) =>
            {
                if (Refuse(() => new[] { W(app), W(cmd) })) { Say("CreateProcessInternalW", "app='" + Safe(() => W(app)) + "'"); SetLastError(5); return 0; }
                return ((CreateProcD)_real["CreateProcessInternalW"])(token, app, cmd, pa, ta, inherit, flags, env, dir, si, pi, newToken);
            });
            One("kernelbase.dll", "CreateProcessInternalW", cp, a => (CreateProcD)Marshal.GetDelegateForFunctionPointer(a, typeof(CreateProcD)));
            log("launch guards installed: ShellExecuteW/A, ShellExecuteExW/A, CreateProcessInternalW (refuse steam:// and steam.exe)");
            return true;
        }
        catch (Exception ex)
        {
            try { log("launch guards NOT installed: " + ex.Message); } catch { }
            return false;
        }
    }

    private static string Safe(Func<string?> f) { try { return f() ?? ""; } catch { return "?"; } }
}
