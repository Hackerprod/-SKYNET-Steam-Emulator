using System.Runtime.InteropServices;
using EasyHook;

namespace SKYNET.Hook;

/// <summary>
/// Arms a steam_api64.dll that loads after hook-up (a helper process loads it as the dependency of an addon, a game loads it by an absolute path outside the game folder).
/// One hook, on KernelBase!LoadLibraryExW (kernel32 LoadLibraryW/ExW jump into it, the A variants convert and call it): when the real call has returned, steam_api64.dll / steam_api.dll
/// are looked up by name, so a dependency pulled in by the module just loaded is found too, and ShimImports.Attach patches the IAT before the caller gets its handle back.
/// The fast path takes no lock and allocates nothing (the detour can run under the loader lock, from a DllMain): two GetModuleHandleW calls and a compare with the handle handled last.
/// </summary>
internal static class LibraryWatch
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr LoadLibExD(IntPtr name, IntPtr file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);
    [DllImport("kernel32.dll")] private static extern uint GetLastError();
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);

    private static LocalHook? _hook;                 // kept for the process lifetime
    private static LoadLibExD? _detour, _real;
    [ThreadStatic] private static bool _inside;      // our own loads (Attach, the CLR resolving a P/Invoke) go straight to the real function
    private static long _done64, _done32;            // the module handle each name was last armed for

    public static void Install()
    {
        var addr = LocalHook.GetProcAddress("kernelbase.dll", "LoadLibraryExW");
        _real = (LoadLibExD)Marshal.GetDelegateForFunctionPointer(addr, typeof(LoadLibExD));
        _detour = Detour;
        _hook = LocalHook.Create(addr, _detour, null);
        _hook.ThreadACL.SetExclusiveACL(new[] { 0 });
        LoadLibraryW("kernel32.dll");                // JIT and IL stubs of the detour now, not inside somebody's loader lock
        Check();
    }

    private static IntPtr Detour(IntPtr name, IntPtr file, uint flags)
    {
        var h = _real!(name, file, flags);
        if (_inside) return h;
        _inside = true;
        var err = GetLastError();
        try { Check(); } catch { }
        finally { _inside = false; SetLastError(err); }
        return h;
    }

    /// <summary>Arms steam_api64.dll / steam_api.dll when loaded under a handle not handled yet.</summary>
    internal static void Check()
    {
        One("steam_api64.dll", ref _done64);
        One("steam_api.dll", ref _done32);
    }

    private static void One(string name, ref long done)
    {
        var h = GetModuleHandleW(name);
        if (h == IntPtr.Zero || (long)h == Interlocked.Read(ref done)) return;
        ShimImports.Attach(h, "lazy");               // serialised and idempotent: a module the pre-wake scan armed is a no-op
        Interlocked.Exchange(ref done, (long)h);
    }
}
