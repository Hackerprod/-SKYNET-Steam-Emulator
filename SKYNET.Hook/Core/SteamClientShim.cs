using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// The in-memory fake steamclient64.dll: a sentinel HMODULE (a committed page that starts with "MZ", no file) whose GetProcAddress answers the
/// handful of exports steam_api64.dll resolves. The ORIGINAL steam_api64.dll then does init, callback registration, RunCallbacks, call results
/// and the flat SteamAPI_ISteamXxx wrappers itself, over the interface objects the Factory builds from the specs.
/// </summary>
internal static unsafe class SteamClientShim
{
    /// <summary>What CreateLocalUser(type game server) hands out as user and pipe; client calls carrying it belong to the local game server.</summary>
    public const int GsHandle = 2;

    public static IntPtr Sentinel;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateIfaceD(IntPtr name, IntPtr retCode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int BGetCbD(int pipe, IntPtr msg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FreeCbD(int pipe);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetResD(int pipe, ulong call, IntPtr buf, int cub, int expected, IntPtr failed);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RelTlsD(byte b);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int KnownD(IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void MissingD(int pipe, IntPtr name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte CheckRegD(int callbackId);

    private sealed class Export { public string Name = ""; public IntPtr Ansi; public int Len; public IntPtr Fn; }
    private static readonly List<Export> Table = new List<Export>();
    private static readonly List<object> Keep = new List<object>();
    private static readonly byte[] BreakpadPrefix = { (byte)'B', (byte)'r', (byte)'e', (byte)'a', (byte)'k', (byte)'p', (byte)'a', (byte)'d', (byte)'_' };

    [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr s, uint t, uint p);

    private static void Exp(string name, Delegate d)
    {
        RuntimeHelpers.PrepareDelegate(d);
        Keep.Add(d);
        var b = System.Text.Encoding.ASCII.GetBytes(name);
        var p = Marshal.AllocHGlobal(b.Length + 1); Marshal.Copy(b, 0, p, b.Length); Marshal.WriteByte(p, b.Length, 0);
        Table.Add(new Export { Name = name, Ansi = p, Len = b.Length, Fn = Marshal.GetFunctionPointerForDelegate(d) });
    }

    /// <summary>Builds the sentinel and the export table (called once from ShimImports.Install, before any steam_api64.dll is patched).</summary>
    public static void Build()
    {
        Sentinel = VirtualAlloc(IntPtr.Zero, (UIntPtr)0x1000, 0x3000, 0x04);
        if (Sentinel == IntPtr.Zero) throw new InvalidOperationException("sentinel module allocation failed");
        Marshal.WriteInt16(Sentinel, 0, 0x5A4D);
        if (Sentinel == IntPtr.Zero || ((long)Sentinel & 0xFFFF) != 0) { Interlocked.Increment(ref ShimStats.Warn); Log.W(DiagMarkers.ShimWarn + " sentinel module handle 0x" + ((long)Sentinel).ToString("X") + " is not a 64 KiB aligned allocation"); }
        Exp("CreateInterface", new CreateIfaceD(CreateInterface));
        Exp("Steam_BGetCallback", new BGetCbD(BGetCallback));
        Exp("Steam_FreeLastCallback", new FreeCbD(pipe => { Interlocked.Increment(ref ShimStats.ExpFreeCb); return 1; }));
        Exp("Steam_GetAPICallResult", new GetResD(GetAPICallResult));
        Exp("Steam_ReleaseThreadLocalMemory", new RelTlsD(b => { Interlocked.Increment(ref ShimStats.ExpRelTls); }));
        Exp("Steam_IsKnownInterface", new KnownD(p => { Interlocked.Increment(ref ShimStats.ExpKnown); return 1; }));
        Exp("Steam_NotifyMissingInterface", new MissingD((pipe, p) => { Interlocked.Increment(ref ShimStats.ExpMissing); try { Log.W("export Steam_NotifyMissingInterface(pipe=" + pipe + ", \"" + N.ReadStr((long)p) + "\")"); } catch { } }));
        Exp("Steam_GetHSteamUserCurrent", new IntD(() => { Interlocked.Increment(ref ShimStats.ExpHsUser); return Hub.ClientUser; }));
        Log.W("fake steamclient64 module = 0x" + ((long)Sentinel).ToString("X") + ", " + Table.Count + " exports");
    }

    /// <summary>GetProcAddress(Sentinel, name): the pinned-name lookup. NULL for Breakpad_* and for anything unknown (logged once).</summary>
    public static IntPtr Resolve(byte* name)
    {
        var n = 0; while (n < 64 && name[n] != 0) n++;
        for (var i = 0; i < Table.Count; i++)
        {
            var e = Table[i];
            if (e.Len != n) continue;
            var a = (byte*)e.Ansi; var j = 0;
            while (j < n && a[j] == name[j]) j++;
            if (j == n) return e.Fn;
        }
        var bp = n >= BreakpadPrefix.Length;
        for (var i = 0; bp && i < BreakpadPrefix.Length; i++) if (name[i] != BreakpadPrefix[i]) bp = false;
        if (bp) { Interlocked.Increment(ref ShimStats.BpNull); return IntPtr.Zero; }
        Interlocked.Increment(ref ShimStats.GpaUnknown); Interlocked.Increment(ref ShimStats.Warn);
        Log.W(DiagMarkers.ShimWarn + " UNKNOWN-STEAMCLIENT-EXPORT " + Marshal.PtrToStringAnsi((IntPtr)name));
        return IntPtr.Zero;
    }

    // ---------------------------------------------------------------- exports

    private static int _faults;
    private static void Fault(string where, Exception ex)
    {
        Interlocked.Increment(ref ShimStats.Warn); Interlocked.Increment(ref ShimStats.Faults);
        if (Interlocked.Increment(ref _faults) <= 20) { try { Log.W(DiagMarkers.ShimWarn + " export fault in " + where + ": " + ex); } catch { } }
    }

    private static IntPtr CreateInterface(IntPtr name, IntPtr rc)
    {
        try { return CreateInterface_I(name, rc); }
        catch (Exception ex) { Fault("CreateInterface", ex); try { if (rc != IntPtr.Zero) Marshal.WriteInt32(rc, 1); } catch { } return IntPtr.Zero; }
    }
    private static IntPtr CreateInterface_I(IntPtr name, IntPtr rc)
    {
        var tok = StallWatch.Enter("CreateInterface");
        try { return CreateInterface_T(name, rc); }
        finally { StallWatch.Leave(tok); }
    }
    private static IntPtr CreateInterface_T(IntPtr name, IntPtr rc)
    {
        Interlocked.Increment(ref ShimStats.ExpCreate);
        var v = N.ReadStr(Abi.Addr(name));
        var p = Factory.Get(v, false);
        if (rc != IntPtr.Zero) Marshal.WriteInt32(rc, p == IntPtr.Zero ? 1 : 0);
        Log.W("export CreateInterface(\"" + v + "\") -> 0x" + ((long)p).ToString("X"));
        if (p != IntPtr.Zero && v.StartsWith("SteamClient", StringComparison.Ordinal)) { try { Session.Start(); } catch (Exception ex) { Log.W("session: " + ex.Message); } }
        return p;
    }

    private const int BufSize = 32768, Tail = 512;
    private static readonly ConcurrentBag<IntPtr> Pool = new ConcurrentBag<IntPtr>();

    /// <summary>The thread's four native callback buffers: pubParam stays valid until the same thread has fetched four more callbacks (Valve frees it with FreeLastCallback right after dispatch).</summary>
    private sealed class Ring
    {
        public readonly IntPtr[] Bufs = new IntPtr[4];
        public int Next;
        public Ring() { for (var i = 0; i < Bufs.Length; i++) if (!Pool.TryTake(out Bufs[i])) Bufs[i] = Marshal.AllocHGlobal(BufSize); }
        ~Ring() { try { foreach (var b in Bufs) Pool.Add(b); } catch { } }   // at managed shutdown the bag's thread-local lists are already disposed
    }
    [ThreadStatic] private static Ring? _ring;

    private static readonly HashSet<int> Checked = new HashSet<int>();
    /// <summary>ISteamClient::Set_SteamAPI_CCheckCallbackRegisteredInProcess: asks the original dispatcher whether the game registered a callback id.</summary>
    private static CheckRegD? _check;
    public static volatile bool ProbeDue;

    public static void SetCheckFn(IntPtr fn)
    {
        _check = fn == IntPtr.Zero ? null : (CheckRegD)Marshal.GetDelegateForFunctionPointer(fn, typeof(CheckRegD));
        Log.W("ISteamClient.Set_SteamAPI_CCheckCallbackRegisteredInProcess captured 0x" + ((long)fn).ToString("X"));
    }

    private static bool IsRegistered(int id) { try { return _check != null && _check(id) != 0; } catch { return false; } }

    private static void ProbeRegistered()
    {
        ProbeDue = false;
        if (_check == null) return;
        var sb = new System.Text.StringBuilder();
        for (var id = 1; id <= 6000; id++) if (IsRegistered(id)) sb.Append(id).Append(' ');
        Log.W("registered callback ids: " + sb.ToString().Trim());
    }

    private static int BGetCallback(int pipe, IntPtr msg)
    {
        try { return BGetCallback_I(pipe, msg); }
        catch (Exception ex) { Fault("Steam_BGetCallback", ex); return 0; }
    }
    private static int BGetCallback_I(int pipe, IntPtr msg)
    {
        StallWatch.Frame();   // one per game frame: the frame counter and the identity of the game thread (the latest caller)
        var gs = pipe == GsHandle;
        if (GamePump.HasWork) GamePump.Run();   // server-browser responses and the registered global function pointers run on the game thread
        var tok = StallWatch.Enter("Steam_BGetCallback");
        try { return Deliver(msg, gs); }
        finally { StallWatch.Leave(tok); }
    }

    private static int Deliver(IntPtr msg, bool gs)
    {
        while (true)
        {
            if (!Hub.TryDequeue(gs, out var p)) { if (ProbeDue) ProbeRegistered(); return 0; }
            var n = p.Data.Length;
            if (n > BufSize - Tail) { Log.W(DiagMarkers.ShimWarn + " callback id=" + p.Id + " too large (" + n + " bytes): dropped"); Interlocked.Increment(ref ShimStats.Warn); continue; }
            var ring = _ring ??= new Ring();
            var buf = ring.Bufs[ring.Next]; ring.Next = (ring.Next + 1) & 3;
            if (n > 0) Marshal.Copy(p.Data, 0, buf, n);
            var bb = (byte*)buf;
            for (var i = n; i < n + Tail; i++) bb[i] = 0;                       // a game struct larger than what was posted reads zeros
            var m = (byte*)msg;
            *(int*)m = gs ? GsHandle : Hub.ClientUser;                           // m_hSteamUser
            *(int*)(m + 4) = p.Id;                                               // m_iCallback
            *(IntPtr*)(m + 8) = buf;                                             // m_pubParam
            if (Abi.Is32) *(int*)(m + 12) = n;                                   // m_cubParam (x86: hUser@0 iCallback@4 pubParam@8 cubParam@12)
            else *(int*)(m + 16) = n;                                            // m_cubParam
            Interlocked.Increment(ref ShimStats.BGetDeliver);
            if (p.Id != 703)
            {
                bool first; lock (Checked) first = Checked.Add(p.Id);
                if (first)
                {
                    var reg = _check == null ? "?" : IsRegistered(p.Id) ? "yes" : "no (UNCLAIMED: no CCallback of the game listens)";
                    Log.W("callback id=" + p.Id + " first delivery" + (gs ? " [GS]" : "") + " cub=" + n + " registered=" + reg);
                }
            }
            return 1;
        }
    }

    private static int GetAPICallResult(int pipe, ulong call, IntPtr buf, int cub, int expected, IntPtr failed)
    {
        try { return GetAPICallResult_I(pipe, call, buf, cub, expected, failed); }
        catch (Exception ex) { Fault("Steam_GetAPICallResult", ex); return 0; }
    }
    private static int GetAPICallResult_I(int pipe, ulong call, IntPtr buf, int cub, int expected, IntPtr failed)
    {
        var tok = StallWatch.Enter("Steam_GetAPICallResult");
        try
        {
            var ok = Hub.GetCallResult(call, buf, cub, expected, out var f);
            if (failed != IntPtr.Zero) Marshal.WriteByte(failed, (byte)(f ? 1 : 0));
            var n = Interlocked.Increment(ref ShimStats.GetRes);
            if (n <= 100) Log.W("Steam_GetAPICallResult(pipe=" + pipe + ", call=" + call + ", cub=" + cub + ", expected=" + expected + ") -> " + ok);
            return ok ? 1 : 0;
        }
        finally { StallWatch.Leave(tok); }
    }
}
