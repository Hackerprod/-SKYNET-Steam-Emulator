using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>Counters of the shim, written as one `shim stats:` line per minute (see ShimImports.LogStats). Plain static longs, Interlocked.Increment from the thunks.</summary>
internal static class ShimStats
{
    public static long Iat;                                   // IAT slots patched
    public static long LoadFake, LoadPass, ModFake, ModPass, GpaFake, GpaPass, GpaNull, GpaUnknown, GpaRuntimeResolved, BpNull;
    public static long RegOpenFake, RegOpenPass, RegQueryFake, RegQueryPass, RegQueryMiss, RegCloseFake, RegClosePass;
    public static long FileFake, FilePass, FreeFake, FreePass, ShellBlocked;
    public static long BGetPoll, BGetDeliver, GetRes, Warn;

    public static void Reset()
    {
        LoadFake = LoadPass = ModFake = ModPass = GpaFake = GpaPass = GpaNull = GpaUnknown = GpaRuntimeResolved = BpNull = 0;
        RegOpenFake = RegOpenPass = RegQueryFake = RegQueryPass = RegQueryMiss = RegCloseFake = RegClosePass = 0;
        FileFake = FilePass = FreeFake = FreePass = ShellBlocked = 0;
        BGetPoll = BGetDeliver = GetRes = Warn = 0;
    }

    public static long RegPass => RegOpenPass + RegQueryPass + RegClosePass;

    public static string Line() =>
        "iat=" + Iat + " reg_pass=" + RegPass + " (open=" + RegOpenPass + " query=" + RegQueryPass + " close=" + RegClosePass + ")"
        + " reg_fake=" + RegOpenFake + "/" + RegQueryFake + "/" + RegCloseFake + " reg_query_miss=" + RegQueryMiss
        + " loadlib=" + LoadFake + "f/" + LoadPass + "p getmod=" + ModFake + "f/" + ModPass + "p free=" + FreeFake + "f/" + FreePass + "p file=" + FileFake + "f/" + FilePass + "p"
        + " gpa=" + GpaFake + "f/" + GpaPass + "p null=" + GpaNull + " unknown=" + GpaUnknown + " runtime_resolved=" + GpaRuntimeResolved + " bp_null=" + BpNull
        + " shellexec_blocked=" + ShellBlocked
        + " bgetcb_poll=" + BGetPoll + " deliver=" + BGetDeliver + " getres=" + GetRes
        + " q_max=" + Hub.QMax + " q_drop=" + Hub.QDrop + " q_noreader=" + Hub.QNoReader + " SHIM-WARN=" + Warn;
}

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
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);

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
        Marshal.WriteInt16(Sentinel, 0, 0x5A4D);
        Exp("CreateInterface", new CreateIfaceD(CreateInterface));
        Exp("Steam_BGetCallback", new BGetCbD(BGetCallback));
        Exp("Steam_FreeLastCallback", new FreeCbD(pipe => 1));
        Exp("Steam_GetAPICallResult", new GetResD(GetAPICallResult));
        Exp("Steam_ReleaseThreadLocalMemory", new RelTlsD(b => { }));
        Exp("Steam_IsKnownInterface", new KnownD(p => 1));
        Exp("Steam_NotifyMissingInterface", new MissingD((pipe, p) => { try { Log.W("export Steam_NotifyMissingInterface(pipe=" + pipe + ", \"" + N.ReadStr((long)p) + "\")"); } catch { } }));
        Exp("Steam_GetHSteamUserCurrent", new IntD(() => Hub.ClientUser));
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
        Log.W("SHIM-WARN UNKNOWN-STEAMCLIENT-EXPORT " + Marshal.PtrToStringAnsi((IntPtr)name));
        return IntPtr.Zero;
    }

    // ---------------------------------------------------------------- exports

    private static int _faults;
    private static void Fault(string where, Exception ex)
    {
        Interlocked.Increment(ref ShimStats.Warn);
        if (Interlocked.Increment(ref _faults) <= 20) { try { Log.W("SHIM-WARN export fault in " + where + ": " + ex); } catch { } }
    }

    private static IntPtr CreateInterface(IntPtr name, IntPtr rc)
    {
        try { return CreateInterface_I(name, rc); }
        catch (Exception ex) { Fault("CreateInterface", ex); try { if (rc != IntPtr.Zero) Marshal.WriteInt32(rc, 1); } catch { } return IntPtr.Zero; }
    }
    private static IntPtr CreateInterface_I(IntPtr name, IntPtr rc)
    {
        var v = N.ReadStr((long)name);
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
        ~Ring() { foreach (var b in Bufs) Pool.Add(b); }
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
        Interlocked.Increment(ref ShimStats.BGetPoll);
        var gs = pipe == GsHandle;
        while (true)
        {
            if (!Hub.TryDequeue(gs, out var p)) { if (ProbeDue) ProbeRegistered(); return 0; }
            var n = p.Data.Length;
            if (n > BufSize - Tail) { Log.W("SHIM-WARN callback id=" + p.Id + " too large (" + n + " bytes): dropped"); Interlocked.Increment(ref ShimStats.Warn); continue; }
            var ring = _ring ??= new Ring();
            var buf = ring.Bufs[ring.Next]; ring.Next = (ring.Next + 1) & 3;
            if (n > 0) Marshal.Copy(p.Data, 0, buf, n);
            var bb = (byte*)buf;
            for (var i = n; i < n + Tail; i++) bb[i] = 0;                       // a game struct larger than what was posted reads zeros
            var m = (byte*)msg;
            *(int*)m = gs ? GsHandle : Hub.ClientUser;                           // m_hSteamUser
            *(int*)(m + 4) = p.Id;                                               // m_iCallback
            *(IntPtr*)(m + 8) = buf;                                             // m_pubParam
            *(int*)(m + 16) = n;                                                 // m_cubParam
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
        var ok = Hub.GetCallResult(call, buf, cub, expected, out var f);
        if (failed != IntPtr.Zero) Marshal.WriteByte(failed, (byte)(f ? 1 : 0));
        var n = Interlocked.Increment(ref ShimStats.GetRes);
        if (n <= 100) Log.W("Steam_GetAPICallResult(pipe=" + pipe + ", call=" + call + ", cub=" + cub + ", expected=" + expected + ") -> " + ok);
        return ok ? 1 : 0;
    }
}
