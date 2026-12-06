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
        if (Abi.Is32) ScanLoaded();                  // x86: modules that were loaded before the hook (a detour never sees them), by file name, whatever their handle
        Check();
    }

    private static IntPtr Detour(IntPtr name, IntPtr file, uint flags)
    {
        var h = _real!(name, file, flags);
        if (_inside) return h;
        _inside = true;
        var err = GetLastError();
        try
        {
            Check();
            // x86: GetModuleHandle by name returns the first steam_api.dll only, so a second copy loaded by path is armed from the name the caller asked for and the handle it gets back.
            if (Abi.Is32 && h != IntPtr.Zero && IsSteamApiName(name)) ShimImports.Attach(h, "lazy");
        }
        catch { }
        finally { _inside = false; SetLastError(err); }
        return h;
    }

    /// <summary>
    /// Walks every module already loaded in this process (EnumProcessModulesEx, LIST_MODULES_ALL) and arms each steam_api.dll / steam_api64.dll by file name, so a copy loaded before the hook went in
    /// (or a second copy under another folder: GetModuleHandle by name returns only one) is patched too. Returns the IAT slots patched.
    /// </summary>
    internal static int ScanLoaded()
    {
        var armed = 0;
        var mods = ModuleScan.List(IntPtr.Zero, out var err);
        foreach (var m in mods)
        {
            var file = Path.GetFileName(ModuleScan.FileName(IntPtr.Zero, m));
            if (!string.Equals(file, "steam_api.dll", StringComparison.OrdinalIgnoreCase) && !string.Equals(file, "steam_api64.dll", StringComparison.OrdinalIgnoreCase)) continue;
            armed += ShimImports.Attach(m, "scan-loaded");
        }
        if (err != 0) Log.W(DiagMarkers.ShimWarn + " module scan failed, error " + err);
        return armed;
    }

    /// <summary>True when the file-name part of a wide string names steam_api.dll or steam_api64.dll (no allocation; the loader call that produced the handle has read the string already).</summary>
    private static unsafe bool IsSteamApiName(IntPtr p)
    {
        if (p == IntPtr.Zero) return false;
        var s = (char*)p; var n = 0;
        while (n < 520 && s[n] != 0) n++;
        if (n >= 520) return false;
        var start = n; while (start > 0 && s[start - 1] != '\\' && s[start - 1] != '/') start--;
        return Same(s + start, n - start, "steam_api.dll") || Same(s + start, n - start, "steam_api64.dll");
    }

    private static unsafe bool Same(char* a, int len, string b)
    {
        if (len != b.Length) return false;
        for (var i = 0; i < len; i++) if (char.ToLowerInvariant(a[i]) != b[i]) return false;
        return true;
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
