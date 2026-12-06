using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// The IAT patcher and the kernel32/advapi32/shell32 thunks of the shim. Rules: only the IAT slots of steam_api64.dll change (this class patches no system function;
/// the hook's two system hooks are LibraryWatch and ChildProcessHook); each thunk answers the
/// fake steamclient64 / fake Valve registry cases from memory (no allocation, no lock: blittable arguments, in-place string compares, constants)
/// and forwards everything else to the REAL function, whose address is the one that was in the IAT slot (so detours of other software stay in the chain).
/// </summary>
internal static unsafe partial class ShimImports
{
    // ------------------------------------------------------------------ delegate types (x64 has one calling convention)
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr LoadLibExD(IntPtr name, IntPtr h, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr LoadLibD(IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr GetModD(IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int GetModExD(uint flags, IntPtr name, IntPtr outH);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr GetProcD(IntPtr h, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int FreeLibD(IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GetModFileD(IntPtr h, IntPtr buf, uint size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint GetAttrD(IntPtr path);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int GetAttrExD(IntPtr path, int level, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int RegOpenD(IntPtr hKey, IntPtr sub, uint opts, uint sam, IntPtr outKey);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int RegQueryD(IntPtr hKey, IntPtr name, IntPtr reserved, IntPtr type, IntPtr data, IntPtr cb);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int RegCloseD(IntPtr hKey);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr ShellExecD(IntPtr hwnd, IntPtr op, IntPtr file, IntPtr parms, IntPtr dir, int show);

    private static class K
    {
        [DllImport("kernel32.dll")] public static extern void SetLastError(uint e);
        [DllImport("kernel32.dll")] public static extern uint GetLastError();
        [DllImport("kernel32.dll")] public static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibraryW(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr h, string name);
        [DllImport("kernel32.dll")] public static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint prot, out uint old);
        [DllImport("kernel32.dll")] public static extern UIntPtr VirtualQuery(IntPtr addr, out MemInfo info, UIntPtr size);
        [DllImport("kernel32.dll")] public static extern bool FreeLibrary(IntPtr h);
        [DllImport("kernel32.dll")] public static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemInfo { public IntPtr Base, AllocBase; public uint AllocProt; public uint Pad1; public UIntPtr Size; public uint State, Protect, Type, Pad2; }

    // ------------------------------------------------------------------ state
    private static readonly IntPtr[] Thunk = new IntPtr[(int)ShimFn.Count];      // our function pointer per function
    private static readonly IntPtr[] Orig = new IntPtr[(int)ShimFn.Count];       // the real function the IAT held when first seen (shared by every copy of the DLL)
    private static readonly bool[] OrigSeen = new bool[(int)ShimFn.Count];
    private static readonly List<object> Keep = new List<object>();              // delegates live until process exit: the game calls the thunks until DLL_PROCESS_DETACH
    private static IntPtr Sentinel => SteamClientShim.Sentinel;
    private static volatile bool _loaded;                                         // the fake steamclient counts as loaded once something asked LoadLibrary for it
    private static volatile bool _warming;
    private static int _pid;
    private static readonly object AttachLock = new object();
    private static readonly Dictionary<IntPtr, string> Attached = new Dictionary<IntPtr, string>();

    private static LoadLibExD rLoadLibExW = null!, rLoadLibExA = null!;
    private static LoadLibD rLoadLibW = null!, rLoadLibA = null!;
    private static GetModD rGetModA = null!, rGetModW = null!;
    private static GetModExD rGetModExW = null!, rGetModExA = null!;
    private static GetProcD rGetProc = null!;
    private static FreeLibD rFree = null!;
    private static GetModFileD rFileW = null!, rFileA = null!;
    private static GetAttrD rAttr = null!;
    private static GetAttrExD rAttrEx = null!;
    private static RegOpenD rRegOpen = null!;
    private static RegQueryD rRegQuery = null!;
    private static RegCloseD rRegClose = null!;

    private static readonly IntPtr HKCU = (IntPtr)unchecked((int)0x80000001), HKLM = (IntPtr)unchecked((int)0x80000002);
    private static readonly IntPtr FakeBaseKey = (IntPtr)0x5E510001, FakeApKey = (IntPtr)0x5E510002;   // not multiples of 4: never a real kernel handle

    private const string FakeDir = @"C:\Program Files (x86)\Steam";
    private static readonly string Fake64 = FakeDir + (Abi.Is32 ? @"\steamclient.dll" : @"\steamclient64.dll");   // the name the process sees for the sentinel module

    // fake registry values, prebuilt in unmanaged memory
    private sealed class Val { public string Name = ""; public uint Type; public IntPtr Data; public int Len; }
    private static Val[] ApVals = null!, BaseVals = null!;

    private static Val Sz(string name, string v)
    {
        var b = System.Text.Encoding.Unicode.GetBytes(v + "\0");
        var p = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, p, b.Length);
        return new Val { Name = name, Type = 1, Data = p, Len = b.Length };
    }
    private static Val Dw(string name, uint v)
    {
        var p = Marshal.AllocHGlobal(4); Marshal.WriteInt32(p, (int)v);
        return new Val { Name = name, Type = 4, Data = p, Len = 4 };
    }

    // ------------------------------------------------------------------ in-place string helpers (no allocation)
    private static char Lo(char c) => c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;

    /// <summary>Case-insensitive prefix match of a literal; on success advances p past it.</summary>
    private static bool StartsW(ref char* p, string lit)
    {
        var q = p;
        for (var i = 0; i < lit.Length; i++, q++) { if (*q == 0 || Lo(*q) != Lo(lit[i])) return false; }
        p = q; return true;
    }
    private static bool EqW(char* s, string lit) { var p = s; return StartsW(ref p, lit) && *p == 0; }
    private static char* TailW(char* s) { var t = s; for (var p = s; *p != 0; p++) if (*p == '\\' || *p == '/') t = p + 1; return t; }
    private static bool FakeNameW(char* s)
    {
        if (s == null) return false;
        var t = TailW(s);
        return EqW(t, "steamclient64.dll") || EqW(t, "steamclient.dll") || EqW(t, "steamclient64") || EqW(t, "steamclient");
    }

    private static bool StartsA(ref byte* p, string lit)
    {
        var q = p;
        for (var i = 0; i < lit.Length; i++, q++) { if (*q == 0 || Lo((char)*q) != Lo(lit[i])) return false; }
        p = q; return true;
    }
    private static bool EqA(byte* s, string lit) { var p = s; return StartsA(ref p, lit) && *p == 0; }
    private static bool FakeNameA(byte* s)
    {
        if (s == null) return false;
        var t = s; for (var p = s; *p != 0; p++) if (*p == '\\' || *p == '/') t = p + 1;
        return EqA(t, "steamclient64.dll") || EqA(t, "steamclient.dll") || EqA(t, "steamclient64") || EqA(t, "steamclient");
    }

    /// <summary>1 = Software\Valve\Steam, 2 = Software\Valve\Steam\ActiveProcess (also under Wow6432Node), 0 = anything else.</summary>
    private static int MatchKeyW(char* s)
    {
        if (s == null) return 0;
        var p = s;
        if (!StartsW(ref p, "Software\\")) return 0;
        StartsW(ref p, "Wow6432Node\\");
        if (!StartsW(ref p, "Valve\\Steam")) return 0;
        if (*p == 0) return 1;
        if (*p != '\\') return 0;
        p++;
        if (*p == 0) return 1;
        if (StartsW(ref p, "ActiveProcess") && (*p == 0 || (*p == '\\' && p[1] == 0))) return 2;
        return 0;
    }

    private static void Last(uint e) => K.SetLastError(e);

    /// <summary>A REAL module handle the pass-through returned must never equal the sentinel; a REAL registry handle must never equal a fake key (assertion: logs SHIM-WARN once per kind).</summary>
    private static void RealMod(IntPtr r)
    {
        if (r == IntPtr.Zero) return;
        ShimStats.RealMod = (long)r;
        if (r == Sentinel) Collide("real module handle equals the sentinel 0x" + ((long)r).ToString("X"));
    }
    private static void RealReg(IntPtr h)
    {
        ShimStats.RealReg = (long)h;
        if (h == FakeBaseKey || h == FakeApKey) Collide("real registry handle equals a fake key 0x" + ((long)h).ToString("X"));
    }
    private static void Collide(string what)
    {
        Interlocked.Increment(ref ShimStats.Warn);
        if (Interlocked.Increment(ref ShimStats.Collisions) <= 5) Log.W(DiagMarkers.ShimWarn + " HANDLE COLLISION: " + what);
    }

    private static int _faults;
    /// <summary>An exception inside a thunk would terminate the game through the CLR: log it (first 20) and return the default.</summary>
    private static void Fault(string where, Exception ex)
    {
        Interlocked.Increment(ref ShimStats.Warn); Interlocked.Increment(ref ShimStats.Faults);
        if (Interlocked.Increment(ref _faults) <= 20) { try { Log.W(DiagMarkers.ShimWarn + " thunk fault in " + where + ": " + ex); } catch { } }
    }

    // ------------------------------------------------------------------ the thunks
    private static IntPtr LoadLibraryExW(IntPtr name, IntPtr hf, uint flags)
    {
        try { return LoadLibraryExW_I(name, hf, flags); }
        catch (Exception ex) { Fault("LoadLibraryExW", ex); return default; }
    }
    private static IntPtr LoadLibraryExW_I(IntPtr name, IntPtr hf, uint flags)
    {
        if (FakeNameW((char*)name))
        {
            _loaded = true; Interlocked.Increment(ref ShimStats.LoadFake);
            if (!_warming) Log.W("LoadLibraryExW(\"" + Marshal.PtrToStringUni(name) + "\", 0x" + flags.ToString("X") + ") -> FAKE steamclient64");
            Last(0); return Sentinel;
        }
        Interlocked.Increment(ref ShimStats.LoadPass);
        var r = rLoadLibExW(name, hf, flags); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }
    private static IntPtr LoadLibraryExA(IntPtr name, IntPtr hf, uint flags)
    {
        try { return LoadLibraryExA_I(name, hf, flags); }
        catch (Exception ex) { Fault("LoadLibraryExA", ex); return default; }
    }
    private static IntPtr LoadLibraryExA_I(IntPtr name, IntPtr hf, uint flags)
    {
        if (FakeNameA((byte*)name))
        {
            _loaded = true; Interlocked.Increment(ref ShimStats.LoadFake);
            if (!_warming) Log.W("LoadLibraryExA(\"" + Marshal.PtrToStringAnsi(name) + "\", 0x" + flags.ToString("X") + ") -> FAKE steamclient64");
            Last(0); return Sentinel;
        }
        Interlocked.Increment(ref ShimStats.LoadPass);
        var r = rLoadLibExA(name, hf, flags); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }
    private static IntPtr LoadLibraryW(IntPtr name)
    {
        try { return LoadLibraryW_I(name); }
        catch (Exception ex) { Fault("LoadLibraryW", ex); return default; }
    }
    private static IntPtr LoadLibraryW_I(IntPtr name)
    {
        if (FakeNameW((char*)name)) { _loaded = true; Interlocked.Increment(ref ShimStats.LoadFake); Last(0); return Sentinel; }
        Interlocked.Increment(ref ShimStats.LoadPass);
        var r = rLoadLibW(name); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }
    private static IntPtr LoadLibraryA(IntPtr name)
    {
        try { return LoadLibraryA_I(name); }
        catch (Exception ex) { Fault("LoadLibraryA", ex); return default; }
    }
    private static IntPtr LoadLibraryA_I(IntPtr name)
    {
        if (FakeNameA((byte*)name)) { _loaded = true; Interlocked.Increment(ref ShimStats.LoadFake); Last(0); return Sentinel; }
        Interlocked.Increment(ref ShimStats.LoadPass);
        var r = rLoadLibA(name); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }

    private static IntPtr GetModuleHandleW(IntPtr name)
    {
        try { return GetModuleHandleW_I(name); }
        catch (Exception ex) { Fault("GetModuleHandleW", ex); return default; }
    }
    private static IntPtr GetModuleHandleW_I(IntPtr name)
    {
        if (name != IntPtr.Zero && _loaded && FakeNameW((char*)name)) { Interlocked.Increment(ref ShimStats.ModFake); Last(0); return Sentinel; }
        Interlocked.Increment(ref ShimStats.ModPass);
        var r = rGetModW(name); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }
    private static IntPtr GetModuleHandleA(IntPtr name)
    {
        try { return GetModuleHandleA_I(name); }
        catch (Exception ex) { Fault("GetModuleHandleA", ex); return default; }
    }
    private static IntPtr GetModuleHandleA_I(IntPtr name)
    {
        if (name != IntPtr.Zero && _loaded && FakeNameA((byte*)name)) { Interlocked.Increment(ref ShimStats.ModFake); Last(0); return Sentinel; }
        Interlocked.Increment(ref ShimStats.ModPass);
        var r = rGetModA(name); var e = K.GetLastError(); RealMod(r); Last(e); return r;
    }
    private static int GetModuleHandleExW(uint flags, IntPtr name, IntPtr outH)
    {
        try { return GetModuleHandleExW_I(flags, name, outH); }
        catch (Exception ex) { Fault("GetModuleHandleExW", ex); return default; }
    }
    private static int GetModuleHandleExW_I(uint flags, IntPtr name, IntPtr outH)
    {
        if ((flags & 4) == 0 && name != IntPtr.Zero && _loaded && FakeNameW((char*)name) && outH != IntPtr.Zero) { Interlocked.Increment(ref ShimStats.ModFake); *(IntPtr*)outH = Sentinel; Last(0); return 1; }
        Interlocked.Increment(ref ShimStats.ModPass);
        var r = rGetModExW(flags, name, outH); var e = K.GetLastError(); if (r != 0 && outH != IntPtr.Zero) RealMod(*(IntPtr*)outH); Last(e); return r;
    }
    private static int GetModuleHandleExA(uint flags, IntPtr name, IntPtr outH)
    {
        try { return GetModuleHandleExA_I(flags, name, outH); }
        catch (Exception ex) { Fault("GetModuleHandleExA", ex); return default; }
    }
    private static int GetModuleHandleExA_I(uint flags, IntPtr name, IntPtr outH)
    {
        if ((flags & 4) == 0 && name != IntPtr.Zero && _loaded && FakeNameA((byte*)name) && outH != IntPtr.Zero) { Interlocked.Increment(ref ShimStats.ModFake); *(IntPtr*)outH = Sentinel; Last(0); return 1; }
        Interlocked.Increment(ref ShimStats.ModPass);
        var r = rGetModExA(flags, name, outH); var e = K.GetLastError(); if (r != 0 && outH != IntPtr.Zero) RealMod(*(IntPtr*)outH); Last(e); return r;
    }

    private static IntPtr GetProcAddress(IntPtr h, IntPtr name)
    {
        try { return GetProcAddress_I(h, name); }
        catch (Exception ex) { Fault("GetProcAddress", ex); return default; }
    }
    private static IntPtr GetProcAddress_I(IntPtr h, IntPtr name)
    {
        if (h == Sentinel && h != IntPtr.Zero)
        {
            Interlocked.Increment(ref ShimStats.GpaFake);
            if ((ulong)name < 0x10000) { Interlocked.Increment(ref ShimStats.GpaNull); Last(127); return IntPtr.Zero; }
            var p = SteamClientShim.Resolve((byte*)name);
            if (p == IntPtr.Zero) { Interlocked.Increment(ref ShimStats.GpaNull); Last(127); } else Last(0);
            if (!_warming) Log.W("GetProcAddress(FAKE, \"" + Marshal.PtrToStringAnsi(name) + "\") -> " + (p == IntPtr.Zero ? "NULL" : "thunk 0x" + ((long)p).ToString("X")));
            return p;
        }
        Interlocked.Increment(ref ShimStats.GpaPass);
        var r = rGetProc(h, name); var e = K.GetLastError();
        if ((ulong)name >= 0x10000 && r != IntPtr.Zero && !_warming) CheckRuntimeResolved((byte*)name);
        Last(e); return r;
    }

    /// <summary>A SDK that resolves one of the patched APIs at runtime would bypass the IAT patch: make it visible (rare path, allocation allowed).</summary>
    private static void CheckRuntimeResolved(byte* name)
    {
        for (var i = 0; i < FnNames.Length; i++)
            if (EqA(name, FnNames[i])) { Interlocked.Increment(ref ShimStats.GpaRuntimeResolved); Interlocked.Increment(ref ShimStats.Warn); Log.W(DiagMarkers.ShimWarn + " runtime-resolved " + FnNames[i]); return; }
    }

    private static int FreeLibrary(IntPtr h)
    {
        try { return FreeLibrary_I(h); }
        catch (Exception ex) { Fault("FreeLibrary", ex); return default; }
    }
    private static int FreeLibrary_I(IntPtr h)
    {
        if (h == Sentinel && h != IntPtr.Zero) { Interlocked.Increment(ref ShimStats.FreeFake); if (!_warming) Log.W("FreeLibrary(FAKE steamclient64) -> true"); Last(0); return 1; }
        Interlocked.Increment(ref ShimStats.FreePass);
        var r = rFree(h); Last(K.GetLastError()); return r;
    }

    private static uint GetModuleFileNameW(IntPtr h, IntPtr buf, uint size)
    {
        try { return GetModuleFileNameW_I(h, buf, size); }
        catch (Exception ex) { Fault("GetModuleFileNameW", ex); return default; }
    }
    private static uint GetModuleFileNameW_I(IntPtr h, IntPtr buf, uint size)
    {
        if (h == Sentinel && h != IntPtr.Zero)
        {
            Interlocked.Increment(ref ShimStats.FileFake);
            var n = (uint)Fake64.Length;
            if (size == 0) { Last(122); return 0; }
            var c = (char*)buf; var m = Math.Min(n, size - 1);
            for (var i = 0; i < m; i++) c[i] = Fake64[i];
            c[m] = '\0';
            if (m < n) { Last(122); return size; }   // truncated: the real API returns nSize
            Last(0); return m;
        }
        Interlocked.Increment(ref ShimStats.FilePass);
        var r = rFileW(h, buf, size); Last(K.GetLastError()); return r;
    }
    private static uint GetModuleFileNameA(IntPtr h, IntPtr buf, uint size)
    {
        try { return GetModuleFileNameA_I(h, buf, size); }
        catch (Exception ex) { Fault("GetModuleFileNameA", ex); return default; }
    }
    private static uint GetModuleFileNameA_I(IntPtr h, IntPtr buf, uint size)
    {
        if (h == Sentinel && h != IntPtr.Zero)
        {
            Interlocked.Increment(ref ShimStats.FileFake);
            var n = (uint)Fake64.Length;
            if (size == 0) { Last(122); return 0; }
            var c = (byte*)buf; var m = Math.Min(n, size - 1);
            for (var i = 0; i < m; i++) c[i] = (byte)Fake64[i];
            c[m] = 0;
            if (m < n) { Last(122); return size; }
            Last(0); return m;
        }
        Interlocked.Increment(ref ShimStats.FilePass);
        var r = rFileA(h, buf, size); Last(K.GetLastError()); return r;
    }

    private static uint GetFileAttributesW(IntPtr path)
    {
        try { return GetFileAttributesW_I(path); }
        catch (Exception ex) { Fault("GetFileAttributesW", ex); return default; }
    }
    private static uint GetFileAttributesW_I(IntPtr path)
    {
        if (path != IntPtr.Zero)
        {
            var t = TailW((char*)path);
            if (EqW(t, "steamclient64.dll") || EqW(t, "steamclient.dll")) { Interlocked.Increment(ref ShimStats.FileFake); Last(0); return 0x80; }
        }
        Interlocked.Increment(ref ShimStats.FilePass);
        var r = rAttr(path); Last(K.GetLastError()); return r;
    }
    private static int GetFileAttributesExW(IntPtr path, int level, IntPtr info)
    {
        try { return GetFileAttributesExW_I(path, level, info); }
        catch (Exception ex) { Fault("GetFileAttributesExW", ex); return default; }
    }
    private static int GetFileAttributesExW_I(IntPtr path, int level, IntPtr info)
    {
        if (path != IntPtr.Zero && level == 0 && info != IntPtr.Zero)
        {
            var t = TailW((char*)path);
            if (EqW(t, "steamclient64.dll") || EqW(t, "steamclient.dll"))
            {
                Interlocked.Increment(ref ShimStats.FileFake);
                var b = (byte*)info; for (var i = 0; i < 36; i++) b[i] = 0;   // WIN32_FILE_ATTRIBUTE_DATA
                *(uint*)b = 0x80;
                Last(0); return 1;
            }
        }
        Interlocked.Increment(ref ShimStats.FilePass);
        var r = rAttrEx(path, level, info); Last(K.GetLastError()); return r;
    }

    // ------------------------------------------------------------------ the fake registry (Software\Valve\Steam[\ActiveProcess])
    private static int RegOpenKeyExW(IntPtr hKey, IntPtr sub, uint opts, uint sam, IntPtr outKey)
    {
        try { return RegOpenKeyExW_I(hKey, sub, opts, sam, outKey); }
        catch (Exception ex) { Fault("RegOpenKeyExW", ex); return default; }
    }
    private static int RegOpenKeyExW_I(IntPtr hKey, IntPtr sub, uint opts, uint sam, IntPtr outKey)
    {
        if (outKey != IntPtr.Zero && sub != IntPtr.Zero)
        {
            var k = 0;
            if (hKey == HKCU || hKey == HKLM) k = MatchKeyW((char*)sub);
            else if (hKey == FakeBaseKey && EqW((char*)sub, "ActiveProcess")) k = 2;
            if (k != 0)
            {
                *(IntPtr*)outKey = k == 2 ? FakeApKey : FakeBaseKey;
                Interlocked.Increment(ref ShimStats.RegOpenFake);
                if (!_warming) Log.W("RegOpenKeyExW(\"" + Marshal.PtrToStringUni(sub) + "\") -> FAKE " + (k == 2 ? "ActiveProcess" : "Valve\\Steam") + " 0x" + (k == 2 ? "5E510002" : "5E510001"));
                return 0;
            }
        }
        var n = Interlocked.Increment(ref ShimStats.RegOpenPass);
        var r = rRegOpen(hKey, sub, opts, sam, outKey); var e = K.GetLastError();
        if (r == 0 && outKey != IntPtr.Zero) RealReg(*(IntPtr*)outKey);
        if (n <= 20 && !_warming) Log.W(DiagMarkers.ShimWarn + " real-registry RegOpenKeyExW(\"" + (sub == IntPtr.Zero ? "" : Marshal.PtrToStringUni(sub)) + "\") -> " + r);
        Last(e); return r;
    }

    private static int RegQueryValueExW(IntPtr hKey, IntPtr name, IntPtr reserved, IntPtr type, IntPtr data, IntPtr cb)
    {
        try { return RegQueryValueExW_I(hKey, name, reserved, type, data, cb); }
        catch (Exception ex) { Fault("RegQueryValueExW", ex); return default; }
    }
    private static int RegQueryValueExW_I(IntPtr hKey, IntPtr name, IntPtr reserved, IntPtr type, IntPtr data, IntPtr cb)
    {
        if (hKey == FakeApKey || hKey == FakeBaseKey)
        {
            var vals = hKey == FakeApKey ? ApVals : BaseVals;
            Val? v = null;
            if (name != IntPtr.Zero) for (var i = 0; i < vals.Length; i++) if (EqW((char*)name, vals[i].Name)) { v = vals[i]; break; }
            if (v == null)
            {
                var n = Interlocked.Increment(ref ShimStats.RegQueryMiss);
                if (n <= 10 && !_warming) { Interlocked.Increment(ref ShimStats.Warn); Log.W(DiagMarkers.ShimWarn + " registry value not faked: " + (name == IntPtr.Zero ? "(default)" : Marshal.PtrToStringUni(name)) + " -> ERROR_FILE_NOT_FOUND"); }
                return 2;
            }
            Interlocked.Increment(ref ShimStats.RegQueryFake);
            if (type != IntPtr.Zero) *(uint*)type = v.Type;
            if (cb == IntPtr.Zero) return data == IntPtr.Zero ? 0 : 87;
            var cap = *(uint*)cb;
            if (data == IntPtr.Zero) { *(uint*)cb = (uint)v.Len; return 0; }
            if (cap < v.Len) { *(uint*)cb = (uint)v.Len; return 234; }
            var d = (byte*)data; var s = (byte*)v.Data;
            for (var i = 0; i < v.Len; i++) d[i] = s[i];
            *(uint*)cb = (uint)v.Len;
            if (!_warming) Log.W("RegQueryValueExW(" + (hKey == FakeApKey ? "ActiveProcess" : "Valve\\Steam") + ", \"" + v.Name + "\") -> FAKE " + (v.Type == 1 ? "SZ \"" + Marshal.PtrToStringUni(v.Data) + "\"" : "DWORD " + (uint)Marshal.ReadInt32(v.Data)));
            return 0;
        }
        var np = Interlocked.Increment(ref ShimStats.RegQueryPass);
        var r = rRegQuery(hKey, name, reserved, type, data, cb); var e = K.GetLastError();
        if (np <= 20 && !_warming) Log.W(DiagMarkers.ShimWarn + " real-registry RegQueryValueExW(\"" + (name == IntPtr.Zero ? "" : Marshal.PtrToStringUni(name)) + "\") -> " + r);
        Last(e); return r;
    }

    private static int RegCloseKey(IntPtr hKey)
    {
        try { return RegCloseKey_I(hKey); }
        catch (Exception ex) { Fault("RegCloseKey", ex); return default; }
    }
    private static int RegCloseKey_I(IntPtr hKey)
    {
        if (hKey == FakeApKey || hKey == FakeBaseKey) { Interlocked.Increment(ref ShimStats.RegCloseFake); return 0; }
        Interlocked.Increment(ref ShimStats.RegClosePass);
        var r = rRegClose(hKey); Last(K.GetLastError()); return r;
    }

    /// <summary>SteamAPI_RestartAppIfNecessary: when the env SteamAppId is not the game's own id the original runs `steam://run/&lt;id&gt;` here and the game quits. Never launch Steam.</summary>
    private static IntPtr ShellExecuteW(IntPtr hwnd, IntPtr op, IntPtr file, IntPtr parms, IntPtr dir, int show)
    {
        try { return ShellExecuteW_I(hwnd, op, file, parms, dir, show); }
        catch (Exception ex) { Fault("ShellExecuteW", ex); return default; }
    }
    private static IntPtr ShellExecuteW_I(IntPtr hwnd, IntPtr op, IntPtr file, IntPtr parms, IntPtr dir, int show)
    {
        Interlocked.Increment(ref ShimStats.ShellBlocked); Interlocked.Increment(ref ShimStats.Warn);
        if (!_warming) Log.W(DiagMarkers.ShimWarn + " RESTART-APP-BLOCKED ShellExecuteW(" + (file == IntPtr.Zero ? "" : Marshal.PtrToStringUni(file)) + ") -> 0 (the game's SteamAppId environment must be its own app id)");
        Last(2); return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ install: thunks, real delegates, warm-up (nothing is hooked yet)
    private static IntPtr RealExport(string module, string fn)
    {
        var m = K.GetModuleHandleW(module); if (m == IntPtr.Zero) m = K.LoadLibraryW(module);
        return m == IntPtr.Zero ? IntPtr.Zero : K.GetProcAddress(m, fn);
    }

    private static void Reg(ShimFn f, Delegate thunk)
    {
        RuntimeHelpers.PrepareDelegate(thunk);
        Keep.Add(thunk);
        Thunk[(int)f] = Marshal.GetFunctionPointerForDelegate(thunk);
    }

    private static T Real<T>(ShimFn f, string module) where T : class
    {
        var p = RealExport(module, FnNames[(int)f]);
        Orig[(int)f] = p;
        var d = (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
        Keep.Add(d);
        return d;
    }

    private static T Rebind<T>(IntPtr p) where T : class { var d = (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T)); Keep.Add(d); return d; }

    private static bool _installed;

    /// <summary>Builds the sentinel, the thunks and the pre-bound real delegates, and warms every one of them up (IL stubs and JIT happen now, never inside a loader lock). Hooks nothing (the system hooks are LibraryWatch and ChildProcessHook).</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        _pid = (int)K.GetCurrentProcessId();
        ApVals = new[] { Dw("pid", (uint)_pid), Sz("SteamClientDll64", FakeDir + @"\steamclient64.dll"), Sz("SteamClientDll", FakeDir + @"\steamclient.dll") };
        BaseVals = new[] { Sz("InstallPath", FakeDir), Sz("SteamPath", FakeDir.Replace('\\', '/')) };
        SteamClientShim.Build();

        rLoadLibExW = Real<LoadLibExD>(ShimFn.LoadLibraryExW, "kernel32.dll"); rLoadLibExA = Real<LoadLibExD>(ShimFn.LoadLibraryExA, "kernel32.dll");
        rLoadLibW = Real<LoadLibD>(ShimFn.LoadLibraryW, "kernel32.dll"); rLoadLibA = Real<LoadLibD>(ShimFn.LoadLibraryA, "kernel32.dll");
        rGetModA = Real<GetModD>(ShimFn.GetModuleHandleA, "kernel32.dll"); rGetModW = Real<GetModD>(ShimFn.GetModuleHandleW, "kernel32.dll");
        rGetModExW = Real<GetModExD>(ShimFn.GetModuleHandleExW, "kernel32.dll"); rGetModExA = Real<GetModExD>(ShimFn.GetModuleHandleExA, "kernel32.dll");
        rGetProc = Real<GetProcD>(ShimFn.GetProcAddress, "kernel32.dll"); rFree = Real<FreeLibD>(ShimFn.FreeLibrary, "kernel32.dll");
        rFileW = Real<GetModFileD>(ShimFn.GetModuleFileNameW, "kernel32.dll"); rFileA = Real<GetModFileD>(ShimFn.GetModuleFileNameA, "kernel32.dll");
        rAttr = Real<GetAttrD>(ShimFn.GetFileAttributesW, "kernel32.dll"); rAttrEx = Real<GetAttrExD>(ShimFn.GetFileAttributesExW, "kernel32.dll");
        rRegOpen = Real<RegOpenD>(ShimFn.RegOpenKeyExW, "advapi32.dll"); rRegQuery = Real<RegQueryD>(ShimFn.RegQueryValueExW, "advapi32.dll"); rRegClose = Real<RegCloseD>(ShimFn.RegCloseKey, "advapi32.dll");

        Reg(ShimFn.LoadLibraryExW, new LoadLibExD(LoadLibraryExW)); Reg(ShimFn.LoadLibraryExA, new LoadLibExD(LoadLibraryExA));
        Reg(ShimFn.LoadLibraryW, new LoadLibD(LoadLibraryW)); Reg(ShimFn.LoadLibraryA, new LoadLibD(LoadLibraryA));
        Reg(ShimFn.GetModuleHandleA, new GetModD(GetModuleHandleA)); Reg(ShimFn.GetModuleHandleW, new GetModD(GetModuleHandleW));
        Reg(ShimFn.GetModuleHandleExW, new GetModExD(GetModuleHandleExW)); Reg(ShimFn.GetModuleHandleExA, new GetModExD(GetModuleHandleExA));
        Reg(ShimFn.GetProcAddress, new GetProcD(GetProcAddress)); Reg(ShimFn.FreeLibrary, new FreeLibD(FreeLibrary));
        Reg(ShimFn.GetModuleFileNameW, new GetModFileD(GetModuleFileNameW)); Reg(ShimFn.GetModuleFileNameA, new GetModFileD(GetModuleFileNameA));
        Reg(ShimFn.GetFileAttributesW, new GetAttrD(GetFileAttributesW)); Reg(ShimFn.GetFileAttributesExW, new GetAttrExD(GetFileAttributesExW));
        Reg(ShimFn.RegOpenKeyExW, new RegOpenD(RegOpenKeyExW)); Reg(ShimFn.RegQueryValueExW, new RegQueryD(RegQueryValueExW)); Reg(ShimFn.RegCloseKey, new RegCloseD(RegCloseKey));
        Reg(ShimFn.ShellExecuteW, new ShellExecD(ShellExecuteW));

        WarmUp();
    }

    /// <summary>Calls every thunk once through its native function pointer (reverse P/Invoke stub, JIT of the managed target, real delegate stub) with harmless arguments.</summary>
    private static void WarmUp()
    {
        _warming = true;
        try
        {
            T F<T>(ShimFn f) where T : class => (T)(object)Marshal.GetDelegateForFunctionPointer(Thunk[(int)f], typeof(T));
            var k32w = Marshal.StringToHGlobalUni("kernel32.dll"); var k32a = Marshal.StringToHGlobalAnsi("kernel32.dll");
            var fakeW = Marshal.StringToHGlobalUni("steamclient64.dll"); var fakeA = Marshal.StringToHGlobalAnsi("steamclient64.dll");
            var gtc = Marshal.StringToHGlobalAnsi("GetTickCount"); var exp = Marshal.StringToHGlobalAnsi("Steam_IsKnownInterface");
            var windir = Marshal.StringToHGlobalUni(@"C:\Windows"); var buf = Marshal.AllocHGlobal(1024);
            var h = Marshal.AllocHGlobal(8); var cb = Marshal.AllocHGlobal(8); var ty = Marshal.AllocHGlobal(8);
            var apKey = Marshal.StringToHGlobalUni(@"Software\Valve\Steam\ActiveProcess"); var baseKey = Marshal.StringToHGlobalUni(@"Software\Valve\Steam");
            var realKey = Marshal.StringToHGlobalUni(@"Software\Classes\.skynet-warmup"); var vName = Marshal.StringToHGlobalUni("pid");

            var lle = F<LoadLibExD>(ShimFn.LoadLibraryExW); lle(k32w, IntPtr.Zero, 0); lle(fakeW, IntPtr.Zero, 8);
            F<LoadLibExD>(ShimFn.LoadLibraryExA)(k32a, IntPtr.Zero, 0); F<LoadLibExD>(ShimFn.LoadLibraryExA)(fakeA, IntPtr.Zero, 8);
            F<LoadLibD>(ShimFn.LoadLibraryW)(k32w); F<LoadLibD>(ShimFn.LoadLibraryA)(k32a);
            F<GetModD>(ShimFn.GetModuleHandleW)(k32w); F<GetModD>(ShimFn.GetModuleHandleW)(fakeW); F<GetModD>(ShimFn.GetModuleHandleA)(k32a); F<GetModD>(ShimFn.GetModuleHandleA)(fakeA);
            F<GetModExD>(ShimFn.GetModuleHandleExW)(2, k32w, h); F<GetModExD>(ShimFn.GetModuleHandleExW)(2, fakeW, h);
            F<GetModExD>(ShimFn.GetModuleHandleExA)(2, k32a, h); F<GetModExD>(ShimFn.GetModuleHandleExA)(2, fakeA, h);
            var kmod = K.GetModuleHandleW("kernel32.dll");
            var gp = F<GetProcD>(ShimFn.GetProcAddress); gp(kmod, gtc); gp(Sentinel, exp); gp(Sentinel, Marshal.StringToHGlobalAnsi("Breakpad_Nothing")); gp(Sentinel, (IntPtr)5);
            var fl = F<FreeLibD>(ShimFn.FreeLibrary); fl(Sentinel); fl(IntPtr.Zero);
            F<GetModFileD>(ShimFn.GetModuleFileNameW)(Sentinel, buf, 260); F<GetModFileD>(ShimFn.GetModuleFileNameW)(kmod, buf, 260);
            F<GetModFileD>(ShimFn.GetModuleFileNameA)(Sentinel, buf, 260); F<GetModFileD>(ShimFn.GetModuleFileNameA)(kmod, buf, 260);
            F<GetAttrD>(ShimFn.GetFileAttributesW)(windir); F<GetAttrD>(ShimFn.GetFileAttributesW)(fakeW);
            F<GetAttrExD>(ShimFn.GetFileAttributesExW)(windir, 0, buf); F<GetAttrExD>(ShimFn.GetFileAttributesExW)(fakeW, 0, buf);
            var ro = F<RegOpenD>(ShimFn.RegOpenKeyExW); var rq = F<RegQueryD>(ShimFn.RegQueryValueExW); var rc = F<RegCloseD>(ShimFn.RegCloseKey);
            Marshal.WriteInt32(cb, 8);
            ro(HKCU, apKey, 0, 0x20019, h); rq(Marshal.ReadIntPtr(h), vName, IntPtr.Zero, ty, buf, cb); rq(Marshal.ReadIntPtr(h), vName, IntPtr.Zero, ty, IntPtr.Zero, cb); rq(Marshal.ReadIntPtr(h), realKey, IntPtr.Zero, ty, buf, cb); rc(Marshal.ReadIntPtr(h));
            ro(HKLM, baseKey, 0, 0x20019, h); rc(Marshal.ReadIntPtr(h));
            ro(HKCU, realKey, 0, 0x20019, h); rq(IntPtr.Zero, vName, IntPtr.Zero, ty, buf, cb); rc(IntPtr.Zero);
            F<ShellExecD>(ShimFn.ShellExecuteW)(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0);
        }
        catch (Exception ex) { Log.W("shim warm-up: " + ex.Message); }
        finally { _warming = false; _loaded = false; ShimStats.Reset(); }
    }

    // ------------------------------------------------------------------ Attach: the one process modification
    private static bool IsValveSteamApi(IntPtr module, List<ImportEntry> imports, out string why)
    {
        why = "";
        bool has(string n) => imports.Any(e => e.Name == n);
        if (!has("GetProcAddress") || !(has("LoadLibraryExW") || has("LoadLibraryExA"))) { why = "no GetProcAddress/LoadLibraryEx import"; return false; }
        if (!has("RegOpenKeyExW") || !has("ShellExecuteW")) { why = "no RegOpenKeyExW/ShellExecuteW import (not the Valve steam_api64.dll)"; return false; }
        if (!HasExport(module, "SteamInternal_ContextInit")) { why = "no SteamInternal_ContextInit export"; return false; }
        return true;
    }

    /// <summary>
    /// Patches the IAT slots of one loaded steam_api64.dll that point to the 14 functions above. Serialized, idempotent (a slot already holding our thunk is skipped,
    /// the saved original is per function and never overwritten), ONE VirtualProtect over the whole IAT range of the module.
    /// </summary>
    public static int Attach(IntPtr module, string via, bool requireValve = true)
    {
        if (module == IntPtr.Zero) return 0;
        var path = ModulePath(module);          // outside AttachLock: this also runs from the LoadLibraryExW detour, possibly under the loader lock
        lock (AttachLock)
        {
            if (Attached.ContainsKey(module)) return 0;
            Log.Activate();
            var warn = new List<string>();
            var list = Parse(module, out var err, warn);
            if (list == null) { Log.W("SHIM-SKIP " + path + ": " + err); Attached[module] = "skipped"; return 0; }
            if (requireValve && !IsValveSteamApi(module, list, out var why)) { Log.W("SHIM-SKIP " + path + ": " + why); Attached[module] = "skipped"; return 0; }
            var todo = list.Where(e => e.Fn != ShimFn.None).ToList();
            foreach (var w in warn) { Interlocked.Increment(ref ShimStats.Warn); Log.W(w); }
            if (todo.Count == 0) { Log.W("SHIM-SKIP " + path + ": no patchable import"); Attached[module] = "skipped"; return 0; }

            // the IAT range of exactly these slots; remember the protection of every region it covers
            var slotW = Abi.SlotSize;
            var lo = todo.Min(e => Abi.Addr(e.Slot)); var hi = todo.Max(e => Abi.Addr(e.Slot)) + slotW;
            var regions = new List<(long Base, long Size, uint Protect)>();
            for (var a = lo; a < hi;)
            {
                if (!QueryRegion(Abi.Ptr(a), out var rb, out var rs, out var rp)) { Log.W("SHIM-SKIP " + path + ": VirtualQuery failed " + Marshal.GetLastWin32Error()); return 0; }
                regions.Add((rb, rs, rp));
                var next = rb + rs;
                if (next <= a) break;
                a = next;
            }
            if (!K.VirtualProtect(Abi.Ptr(lo), (UIntPtr)(ulong)(hi - lo), 0x04, out _)) { Log.W("SHIM-SKIP " + path + ": VirtualProtect failed " + Marshal.GetLastWin32Error()); return 0; }
            var lines = new List<string>(); var n = 0;
            try
            {
                foreach (var e in todo)
                {
                    var f = (int)e.Fn; var cur = Abi.ReadSlot(e.Slot); var thunk = Abi.Addr(Thunk[f]);
                    if (cur == thunk) continue;                                 // already ours
                    if (!OrigSeen[f])
                    {
                        OrigSeen[f] = true;
                        if (Orig[f] != IntPtr.Zero && cur != Abi.Addr(Orig[f])) { Orig[f] = Abi.Ptr(cur); RebindReal(e.Fn, Abi.Ptr(cur)); lines.Add("  " + e.Name + ": original differs from the export (detour of another module in the chain)"); }
                    }
                    else if (cur != Abi.Addr(Orig[f])) lines.Add("  " + e.Name + ": slot holds 0x" + cur.ToString("X") + " but the saved original is 0x" + Abi.Addr(Orig[f]).ToString("X") + " (kept)");
                    Abi.WriteSlot(e.Slot, thunk);
                    lines.Add("  " + e.Dll + "!" + e.Name + " slot 0x" + Abi.Addr(e.Slot).ToString("X") + " was 0x" + cur.ToString("X"));
                    n++;
                }
            }
            finally
            {
                foreach (var r in regions) K.VirtualProtect(Abi.Ptr(r.Base), (UIntPtr)(ulong)r.Size, r.Protect, out _);
                K.FlushInstructionCache(K.GetCurrentProcess(), Abi.Ptr(lo), (UIntPtr)(ulong)(hi - lo));
            }
            Attached[module] = via;
            Interlocked.Add(ref ShimStats.Iat, n);
            Log.W(DiagMarkers.ShimArmed + " iat-slots=" + n + " via=" + via + " module=0x" + ((long)module).ToString("X") + " " + path);
            foreach (var l in lines) Log.W(l);
            return n;
        }
    }

    private static void RebindReal(ShimFn f, IntPtr p)
    {
        switch (f)
        {
            case ShimFn.LoadLibraryExW: rLoadLibExW = Rebind<LoadLibExD>(p); break;
            case ShimFn.LoadLibraryExA: rLoadLibExA = Rebind<LoadLibExD>(p); break;
            case ShimFn.LoadLibraryW: rLoadLibW = Rebind<LoadLibD>(p); break;
            case ShimFn.LoadLibraryA: rLoadLibA = Rebind<LoadLibD>(p); break;
            case ShimFn.GetModuleHandleA: rGetModA = Rebind<GetModD>(p); break;
            case ShimFn.GetModuleHandleW: rGetModW = Rebind<GetModD>(p); break;
            case ShimFn.GetModuleHandleExW: rGetModExW = Rebind<GetModExD>(p); break;
            case ShimFn.GetModuleHandleExA: rGetModExA = Rebind<GetModExD>(p); break;
            case ShimFn.GetProcAddress: rGetProc = Rebind<GetProcD>(p); break;
            case ShimFn.FreeLibrary: rFree = Rebind<FreeLibD>(p); break;
            case ShimFn.GetModuleFileNameW: rFileW = Rebind<GetModFileD>(p); break;
            case ShimFn.GetModuleFileNameA: rFileA = Rebind<GetModFileD>(p); break;
            case ShimFn.GetFileAttributesW: rAttr = Rebind<GetAttrD>(p); break;
            case ShimFn.GetFileAttributesExW: rAttrEx = Rebind<GetAttrExD>(p); break;
            case ShimFn.RegOpenKeyExW: rRegOpen = Rebind<RegOpenD>(p); break;
            case ShimFn.RegQueryValueExW: rRegQuery = Rebind<RegQueryD>(p); break;
            case ShimFn.RegCloseKey: rRegClose = Rebind<RegCloseD>(p); break;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileName(IntPtr h, System.Text.StringBuilder sb, uint n);
    private static string ModulePath(IntPtr m) { var sb = new System.Text.StringBuilder(520); GetModuleFileName(m, sb, 520); return sb.ToString(); }

    // ------------------------------------------------------------------ arm: patch every steam_api copy BEFORE the game runs
    private static IEnumerable<string> FindCopies(string root, int maxDepth)
    {
        var found = new List<string>(); var visited = 0;
        var level = new List<string> { root };
        for (var depth = 0; depth <= maxDepth && level.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var dir in level)
            {
                if (++visited > 3000) return found;
                try
                {
                    foreach (var f in new[] { "steam_api64.dll", "steam_api.dll" })
                    {
                        var p = System.IO.Path.Combine(dir, f);
                        if (File.Exists(p)) found.Add(p);
                    }
                    if (depth < maxDepth) next.AddRange(Directory.GetDirectories(dir));
                }
                catch { }
            }
            level = next;
        }
        return found;
    }

    /// <summary>
    /// Pre-wake, in the still-suspended game process: attach every steam_api64.dll already loaded, then (<paramref name="scan"/>: the process the launcher started, not a child)
    /// LOAD (by full path) and attach every copy under the game folder (exe dir, three levels deep: Unity's Plugins\x86_64 and Mono copies, the engine's bin\win64 ...).
    /// The game's later LoadLibrary of any of them, by full path or by bare name, reuses a patched module; a copy loaded later from anywhere else is armed by LibraryWatch.
    /// Returns the IAT slots patched.
    /// </summary>
    public static int Arm(string exeDir, uint ownAppId, bool scan)
    {
        // RestartAppIfNecessary compares the env SteamAppId with the id the game passes: it must be the game's own id (the launcher sets it; this is the fallback)
        try
        {
            foreach (var v in new[] { "SteamAppId", "SteamGameId" })
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v)) && ownAppId != 0) { Environment.SetEnvironmentVariable(v, ownAppId.ToString()); Log.W("env " + v + "=" + ownAppId + " (was unset)"); }
        }
        catch (Exception ex) { Log.W("env: " + ex.Message); }

        var total = 0;
        foreach (var name in new[] { "steam_api64.dll", "steam_api.dll" })
        {
            var h = K.GetModuleHandleW(name);
            if (h != IntPtr.Zero) total += Attach(h, "scan");
        }
        if (!scan) return total;
        var copies = FindCopies(exeDir, 3).ToList();
        Log.W("shim: steam_api copies under the game folder: " + (copies.Count == 0 ? "none" : string.Join(" | ", copies)));
        foreach (var f in copies)
        {
            try
            {
                var h = K.LoadLibraryW(f);
                Log.W("pre-wake LoadLibrary(" + f + ") = 0x" + ((long)h).ToString("X"));
                if (h == IntPtr.Zero) continue;
                total += Attach(h, "preload");
            }
            catch (Exception ex) { Log.W("pre-wake patch of " + f + " failed: " + ex.Message); }
        }
        Log.W(DiagMarkers.ShimArmed + " " + total + " IAT slots in " + Attached.Count(a => a.Value != "skipped") + " module(s)");
        return total;
    }

    // ------------------------------------------------------------------ stats (one line per minute, from the hits thread)
    private static readonly Stopwatch StatsClock = Stopwatch.StartNew();
    private static long _nextStats = 20000;
    private static int _probes;

    public static void MaybeLogStats()
    {
        var t = StatsClock.ElapsedMilliseconds;
        if (t < _nextStats) return;
        _nextStats = t + 60000;
        // a copy that was loaded after Arm (by a path outside the game folder) is attached now and reported loudly
        foreach (var name in new[] { "steam_api64.dll", "steam_api.dll" })
        {
            var h = K.GetModuleHandleW(name);
            lock (AttachLock) { if (h != IntPtr.Zero && !Attached.ContainsKey(h)) { Interlocked.Increment(ref ShimStats.Warn); Log.W(DiagMarkers.ShimWarn + " late-load steam_api module 0x" + ((long)h).ToString("X") + " was not armed before the game ran"); } }
            if (h != IntPtr.Zero) Attach(h, "late");
        }
        if (_probes < 2 && t > (_probes == 0 ? 15000 : 90000)) { _probes++; SteamClientShim.ProbeDue = true; }
        Log.W("shim stats: " + ShimStats.Line() + " " + StallWatch.Summary());
    }
}

internal static unsafe partial class ShimImports
{
    /// <summary>
    /// CI self-test of the patcher, without any game file: copies a system DLL that imports the patched functions to a temp folder, loads the COPY, attaches (guard off),
    /// checks every patched slot holds our thunk, the saved originals are the real functions, the page protection is back, a second Attach changes nothing, the thunks answer
    /// (fake registry, fake steamclient, real pass-through), then puts the original slots back. Returns the problems found (empty = ok) and a one-line description.
    /// </summary>
    public static List<string> SelfTestAttach(out string what)
    {
        var bad = new List<string>(); what = "SKIPPED: no system DLL with patchable imports on this machine";
        Install();
        foreach (var name in new[] { "version.dll", "winmm.dll", "shlwapi.dll", "dbghelp.dll", "wintrust.dll", "setupapi.dll", "wldap32.dll", "msimg32.dll", "oleacc.dll", "netapi32.dll", "winspool.drv", "mpr.dll" })
        {
            var src = System.IO.Path.Combine(Environment.SystemDirectory, name);
            if (!File.Exists(src) || K.GetModuleHandleW(name) != IntPtr.Zero) continue;
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skynet-shim-selftest"); Directory.CreateDirectory(dir);
            var dst = System.IO.Path.Combine(dir, name); File.Copy(src, dst, true);
            var h = K.LoadLibraryW(dst);
            if (h == IntPtr.Zero) continue;
            var before = Parse(h, out var err, null);
            if (before == null || !before.Any(e => e.Fn == ShimFn.GetProcAddress)) { K.FreeLibrary(h); continue; }
            var todo = before.Where(e => e.Fn != ShimFn.None).ToList();
            QueryRegion(todo[0].Slot, out _, out _, out var prot0);
            var n = Attach(h, "selftest", false);
            if (n != todo.Count) bad.Add("attached " + n + " slots, expected " + todo.Count);
            foreach (var e in todo)
            {
                var cur = Abi.ReadSlot(e.Slot);
                if (cur != Abi.Addr(Thunk[(int)e.Fn])) bad.Add(e.Name + ": slot does not hold the thunk");
                if (!OrigSeen[(int)e.Fn] || Abi.Addr(Orig[(int)e.Fn]) == 0) bad.Add(e.Name + ": original not saved");
            }
            QueryRegion(todo[0].Slot, out _, out _, out var prot1);
            if (prot1 != prot0) bad.Add("page protection not restored: 0x" + prot1.ToString("X") + " vs 0x" + prot0.ToString("X"));
            if (Attach(h, "selftest", false) != 0) bad.Add("second Attach changed slots");
            // the patched slot of GetProcAddress now answers for the sentinel and passes the rest to the real function
            var gp = (GetProcD)Marshal.GetDelegateForFunctionPointer(*(IntPtr*)todo.First(e => e.Fn == ShimFn.GetProcAddress).Slot, typeof(GetProcD));
            var nm = Marshal.StringToHGlobalAnsi("Steam_BGetCallback"); var tick = Marshal.StringToHGlobalAnsi("GetTickCount");
            if (gp(Sentinel, nm) == IntPtr.Zero) bad.Add("GetProcAddress(sentinel, Steam_BGetCallback) returned NULL");
            if (gp(K.GetModuleHandleW("kernel32.dll"), tick) == IntPtr.Zero) bad.Add("GetProcAddress pass-through returned NULL");
            if (gp(Sentinel, Marshal.StringToHGlobalAnsi("Breakpad_Whatever")) != IntPtr.Zero) bad.Add("Breakpad_* is not NULL");
            var ro = before.FirstOrDefault(e => e.Fn == ShimFn.RegOpenKeyExW);
            if (ro != null)
            {
                var open = (RegOpenD)Marshal.GetDelegateForFunctionPointer(*(IntPtr*)ro.Slot, typeof(RegOpenD));
                var q = (RegQueryD)Marshal.GetDelegateForFunctionPointer(Thunk[(int)ShimFn.RegQueryValueExW], typeof(RegQueryD));
                var hk = Marshal.AllocHGlobal(8); var buf = Marshal.AllocHGlobal(64); var cb = Marshal.AllocHGlobal(8); Marshal.WriteInt32(cb, 64);
                var rc = open(HKCU, Marshal.StringToHGlobalUni(@"Software\Valve\Steam\ActiveProcess"), 0, 0x20019, hk);
                var rq = q(Marshal.ReadIntPtr(hk), Marshal.StringToHGlobalUni("pid"), IntPtr.Zero, IntPtr.Zero, buf, cb);
                if (rc != 0 || rq != 0 || (uint)Marshal.ReadInt32(buf) != (uint)K.GetCurrentProcessId()) bad.Add("fake registry pid not served (" + rc + "/" + rq + ")");
            }
            if (ShimStats.RegPass != 0) bad.Add("real registry was consulted for a Valve key");
            foreach (var e in todo) { K.VirtualProtect(e.Slot, (UIntPtr)Abi.SlotSize, 0x04, out var old); Abi.WriteSlot(e.Slot, e.Value); K.VirtualProtect(e.Slot, (UIntPtr)Abi.SlotSize, old, out _); }   // put the slots back (the copy is freed right after)
            K.FreeLibrary(h);
            what = name + " copy: " + todo.Count + " slots patched and restored";
            return bad;
        }
        return bad;   // no candidate DLL: the caller prints `what` (a skip, not a failure)
    }
}
