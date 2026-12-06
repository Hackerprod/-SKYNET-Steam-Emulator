using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook.Check;

/// <summary>
/// Valve's own x86 steam_api.dll (a copy of the Steamworks.NET distribution's, in the temp folder, never modified) as the third-party caller: the shim is armed, SteamAPI_InitFlat runs against the in-memory steamclient,
/// and the flat-API wrappers (MSVC call sites) call our stubs: hidden returns, float and double pushes, int64 results, a 20-byte by-value struct, tail jumps, the ManualDispatch exports, ulong arguments.
/// No server is needed for the ABI facts; --server URL gives the hook a real server (the throw-away one the other checks use).
/// </summary>
internal static unsafe class ValveCaller
{
    private static int _bad;
    private static void Chk(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("selftest valve: FAIL " + what); } }

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr h, string n);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitFlatD(IntPtr err);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AccessorD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong U64SelfD(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long I64SelfD(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint U32SelfD(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong FriendD(IntPtr self, int index, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte AvgD(IntPtr self, [MarshalAs(UnmanagedType.LPStr)] string name, float count, double length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte GetFloatD(IntPtr self, [MarshalAs(UnmanagedType.LPStr)] string name, out float v);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ushort DigitalD(IntPtr self, ulong input, ulong action);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr AnalogD(IntPtr hidden, IntPtr self, ulong input, ulong action);
    [StructLayout(LayoutKind.Sequential)] private struct Ip20 { public uint A, B, C, D, E; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ConnD(IntPtr self, Ip20 ip, ushort port, int timeout);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PipeD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ManualInitD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RunFrameD(int pipe);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte NextD(int pipe, IntPtr msg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeD(int pipe);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte ResultD(int pipe, ulong call, IntPtr buf, int cub, int expected, IntPtr failed);

    private static T Fn<T>(IntPtr dll, string name) where T : class
    {
        var p = GetProcAddress(dll, name);
        if (p == IntPtr.Zero) { Chk(false, "export " + name + " missing"); return null!; }
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }

    private static ObjSlot Slot(IntPtr iface, string method)
    {
        var o = Factory.ByPtr(iface); Chk(o != null, "the pointer the DLL got is one of our objects (0x" + Abi.Addr(iface).ToString("X") + ")");
        return o!.Slots.First(s => s != null && s.Row.Name == method);
    }

    public static int Run(string dir, IntPtr dll, string? serverUrl)
    {
        _bad = 0;
        Environment.SetEnvironmentVariable("SteamAppId", "480"); Environment.SetEnvironmentVariable("SteamGameId", "480");
        var data = Path.Combine(dir, "data"); Directory.CreateDirectory(data); N.DataDir = data;
        Srv.C = new Cfg { AppId = 480, ReportedAppId = 480, AccountId = 88001, Language = "english", Server = serverUrl ?? "http://127.0.0.1:9/", Persona = "x86check", Instance = "x86check-1", Role = "client" };

        var err = Marshal.AllocHGlobal(1024); for (var i = 0; i < 1024; i++) Marshal.WriteByte(err, i, 0);
        var init = Fn<InitFlatD>(dll, "SteamAPI_InitFlat");
        var r = init(err);
        Chk(r == 0, "SteamAPI_InitFlat returned " + r + ": " + Marshal.PtrToStringAnsi(err));
        if (r != 0) return _bad;
        Console.WriteLine("valve: SteamAPI_InitFlat -> 0 (the original x86 DLL initialised against the in-memory steamclient)");

        var user = Fn<AccessorD>(dll, "SteamAPI_SteamUser_v023")(); var friends = Fn<AccessorD>(dll, "SteamAPI_SteamFriends_v018")();
        var stats = Fn<AccessorD>(dll, "SteamAPI_SteamUserStats_v013")(); var net = Fn<AccessorD>(dll, "SteamAPI_SteamNetworking_v006")();
        var nutils = Fn<AccessorD>(dll, "SteamAPI_SteamNetworkingUtils_SteamAPI_v004")(); var input = Fn<AccessorD>(dll, "SteamAPI_SteamInput_v007")();
        var utils = Fn<AccessorD>(dll, "SteamAPI_SteamUtils_v011")();
        foreach (var (n, p) in new[] { ("user", user), ("friends", friends), ("stats", stats), ("networking", net), ("networkingutils", nutils), ("input", input), ("utils", utils) }) Chk(p != IntPtr.Zero, "accessor for " + n + " returned NULL");
        if (_bad != 0) return _bad;

        // GetSteamID: hidden CSteamID, the wrapper reads it back through the EAX the stub returned
        var id = Fn<U64SelfD>(dll, "SteamAPI_ISteamUser_GetSteamID");
        var want = 76561197960265728UL + 88001UL;
        for (var i = 0; i < 3; i++) Chk(id(user) == want, "GetSteamID through Valve's wrapper returned 0x" + id(user).ToString("X") + ", want 0x" + want.ToString("X"));
        var s = Slot(user, "GetSteamID"); Chk(s.Hits >= 3, "GetSteamID reached our slot (" + s.Hits + " hits)");

        // GetFriendByIndex: hidden CSteamID + two int arguments (N = 12); a following call proves the stack is balanced
        var fr = Fn<FriendD>(dll, "SteamAPI_ISteamFriends_GetFriendByIndex"); ulong f0 = 0;
        for (var i = 0; i < 3; i++) f0 = fr(friends, 0, 4);
        Chk(Slot(friends, "GetFriendByIndex").Hits >= 3 && id(user) == want, "GetFriendByIndex reached the slot and the stack stayed balanced (friend 0x" + f0.ToString("X") + ")");

        // tail-jump wrapper (ret without N)
        var appId = Fn<U32SelfD>(dll, "SteamAPI_ISteamUtils_GetAppID")(utils);
        Chk(appId == 480, "GetAppID (a tail jmp in Valve's wrapper) returned " + appId);

        // int64 in EDX:EAX
        var ts = Fn<I64SelfD>(dll, "SteamAPI_ISteamNetworkingUtils_GetLocalTimestamp"); var t1 = ts(nutils); Thread.Sleep(5); var t2 = ts(nutils);
        Chk(t1 > 0 && t2 > t1 && Slot(nutils, "GetLocalTimestamp").Hits >= 2, "GetLocalTimestamp (int64, tail jmp) " + t1 + " -> " + t2);

        // float + double pushed by Valve's wrapper (fld/fstp), the stats override computes 15 over 5 s
        var avg = Fn<AvgD>(dll, "SteamAPI_ISteamUserStats_UpdateAvgRateStat"); var getf = Fn<GetFloatD>(dll, "SteamAPI_ISteamUserStats_GetStatFloat");
        var a1 = avg(stats, "X86Avg", 10f, 4.0); var a2 = avg(stats, "X86Avg", 5f, 1.0); var a3 = avg(stats, "X86Avg", 1f, 0.0);
        var gotv = getf(stats, "X86Avg", out var v);
        Chk(a1 == 1 && a2 == 1 && a3 == 0 && gotv == 1 && Math.Abs(v - 3.0f) < 1e-5, "UpdateAvgRateStat through Valve's wrapper: avg " + v + " (want 3), returns " + a1 + a2 + a3);

        // hidden 13-byte struct (returned by the wrapper through its own hidden pointer) and the 2-byte struct in AX
        var dig = Fn<DigitalD>(dll, "SteamAPI_ISteamInput_GetDigitalActionData"); var ana = Fn<AnalogD>(dll, "SteamAPI_ISteamInput_GetAnalogActionData");
        var dsl = Slot(input, "GetDigitalActionData"); var dsaved = dsl.Impl; dsl.Impl = (o, r) => { Marshal.WriteInt16((IntPtr)r[1], 0x0201); return 0; };
        ushort d0; try { d0 = dig(input, 0x1111222233334444UL, 0x5555666677778888UL); } finally { dsl.Impl = dsaved; }
        Chk(d0 == 0x0201 && Slot(input, "GetDigitalActionData").Hits >= 1, "GetDigitalActionData: 2-byte struct in AX = 0x" + d0.ToString("X"));
        var buf = Marshal.AllocHGlobal(32); for (var i = 0; i < 32; i++) Marshal.WriteByte(buf, i, 0xEE);
        var ret = ana(buf, input, 1UL, 2UL);
        var okb = ret == buf; for (var i = 0; i < 32; i++) okb &= Marshal.ReadByte(buf, i) == (i < 13 ? 0 : 0xEE);
        Chk(okb && Slot(input, "GetAnalogActionData").Hits >= 1, "GetAnalogActionData: 13 zero bytes through the hidden pointer, nothing around them touched");
        Chk(id(user) == want, "stack balanced after the struct returns");

        // by-value SteamIPAddress_t (20 bytes) + uint16 + int pushed by the wrapper
        {
            var cs = Slot(net, "CreateConnectionSocket"); var saved = cs.Impl; var mem = new byte[20]; long[] rr = new long[0];
            cs.Impl = (o, rg) => { rr = rg.ToArray(); Marshal.Copy((IntPtr)rg[1], mem, 0, 20); return 77; };
            try
            {
                var got = Fn<ConnD>(dll, "SteamAPI_ISteamNetworking_CreateConnectionSocket")(net, new Ip20 { A = 0x01020304, B = 0x05060708, C = 0x090A0B0C, D = 0x0D0E0F10, E = 0x11121314 }, 27015, 3);
                var exp = new byte[20]; Buffer.BlockCopy(new uint[] { 0x01020304, 0x05060708, 0x090A0B0C, 0x0D0E0F10, 0x11121314 }, 0, exp, 0, 20);
                Chk(got == 77 && mem.SequenceEqual(exp) && rr[2] == 27015 && rr[3] == 3, "CreateConnectionSocket: by-value struct, port " + (rr.Length > 2 ? rr[2] : -1) + ", timeout " + (rr.Length > 3 ? rr[3] : -1) + ", result " + got);
            }
            finally { cs.Impl = saved; }
        }

        // the ManualDispatch exports of the fake steamclient: CallbackMsg_t at the x86 offsets, GetAPICallResult with its ulong
        var pipe = Fn<PipeD>(dll, "SteamAPI_GetHSteamPipe")();
        Chk(pipe != 0, "SteamAPI_GetHSteamPipe returned " + pipe);
        Fn<ManualInitD>(dll, "SteamAPI_ManualDispatch_Init")();
        var next = Fn<NextD>(dll, "SteamAPI_ManualDispatch_GetNextCallback"); var free = Fn<FreeD>(dll, "SteamAPI_ManualDispatch_FreeLastCallback"); var getres = Fn<ResultD>(dll, "SteamAPI_ManualDispatch_GetAPICallResult");
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        Hub.Post(99999, payload);
        var call = Hub.NewCall(); var res = new byte[24]; for (var i = 0; i < 24; i++) res[i] = (byte)(0xA0 + i);
        Hub.CompleteCall(call, 4242, res);
        var msg = Marshal.AllocHGlobal(16); bool seenPost = false, seenDone = false;
        for (var i = 0; i < 400 && !(seenPost && seenDone); i++)
        {
            if (next(pipe, msg) == 0) { Thread.Sleep(5); continue; }
            var cb = Marshal.ReadInt32(msg, 4); var cub = Marshal.ReadInt32(msg, 12); var par = Marshal.ReadIntPtr(msg, 8);
            if (cb == 99999)
            {
                var mem = new byte[cub]; Marshal.Copy(par, mem, 0, cub);
                Chk(cub == 12 && mem.SequenceEqual(payload) && Marshal.ReadInt32(msg, 0) == Hub.ClientUser, "CallbackMsg_t at the x86 offsets: user " + Marshal.ReadInt32(msg, 0) + ", id " + cb + ", cub " + cub);
                seenPost = true;
            }
            else if (cb == 703 && (ulong)Marshal.ReadInt64(par, 0) == call)
            {
                Chk(cub == 16 && (ulong)Marshal.ReadInt64(par, 0) == call && Marshal.ReadInt32(par, 8) == 4242, "SteamAPICallCompleted_t delivered (call " + call + ")");
                var ob = Marshal.AllocHGlobal(32); var failed = Marshal.AllocHGlobal(4); Marshal.WriteInt32(failed, 0);
                var ok = getres(pipe, call, ob, 24, 4242, failed);
                var back = new byte[24]; Marshal.Copy(ob, back, 0, 24);
                Chk(ok == 1 && back.SequenceEqual(res) && Marshal.ReadByte(failed) == 0, "ManualDispatch_GetAPICallResult with a 64-bit call handle returned the 24 result bytes");
                seenDone = true;
            }
            free(pipe);
        }
        Chk(seenPost, "the posted callback arrived through Valve's GetNextCallback"); Chk(seenDone, "the call-completed callback arrived");
        Chk(id(user) == want, "stack balanced after the whole run");
        Console.WriteLine("selftest valve caller: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }
}
