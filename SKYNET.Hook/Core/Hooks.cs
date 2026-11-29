using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// Memory patches on the exports of the ORIGINAL steam_api64.dll: each patched export's first 12 bytes become
/// `mov rax, imm64; jmp rax` to a managed delegate thunk (the original body is never run: there is no Steam client
/// for it to talk to). Nothing on disk changes and no replacement DLL exists.
/// </summary>
internal static class Hooks
{
    /// <summary>What SteamGameServer_GetHSteamUser/Pipe return; Steam client calls carrying it belong to the local game server.</summary>
    public const int GsHandle = 2;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitD(IntPtr versions, IntPtr outErr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitFlatD(IntPtr outErr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte BoolD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte RestartD(uint appId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void VoidD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int IntD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RegD(IntPtr p, int id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RegResD(IntPtr p, ulong call);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UnregD(IntPtr p);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CtxD(IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr FindD(int user, IntPtr version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateD(IntPtr version);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GsInitV2D(uint ip, ushort gp, ushort qp, uint mode, IntPtr ver, IntPtr checks, IntPtr err);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr ClientD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate ulong U64D();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CtxInitFn(IntPtr slot);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void StrD(IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void UIntD(uint v);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void MiniDumpD(uint code, IntPtr info, uint buildId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BreakpadD(IntPtr version, IntPtr date, IntPtr time, byte fullDumps, IntPtr context, IntPtr preCallback);

    private static readonly List<Delegate> Keep = new List<Delegate>();
    public static readonly List<string> Report = new List<string>();
    private static long _ctr = 1;
    private static readonly object CtxLock = new object();
    private static bool _sessionStarted;

    public static int Install(IntPtr mod)
    {
        var ok = 0;
        ok += P(mod, "SteamInternal_SteamAPI_Init", new InitD((v, e) => Init("SteamInternal_SteamAPI_Init", e)));
        ok += P(mod, "SteamAPI_InitFlat", new InitFlatD(e => Init("SteamAPI_InitFlat", e)));
        ok += P(mod, "SteamAPI_Init", new BoolD(() => (byte)(Init("SteamAPI_Init", IntPtr.Zero) == 0 ? 1 : 0)));
        ok += P(mod, "SteamAPI_InitSafe", new BoolD(() => (byte)(Init("SteamAPI_InitSafe", IntPtr.Zero) == 0 ? 1 : 0)));
        ok += P(mod, "SteamAPI_InitAnonymousUser", new BoolD(() => (byte)(Init("SteamAPI_InitAnonymousUser", IntPtr.Zero) == 0 ? 1 : 0)));
        ok += P(mod, "SteamAPI_IsSteamRunning", new BoolD(() => { Log.W("SteamAPI_IsSteamRunning -> true"); return 1; }));
        ok += P(mod, "SteamAPI_RestartAppIfNecessary", new RestartD(a => { Log.W("SteamAPI_RestartAppIfNecessary(" + a + ") -> false"); return 0; }));
        ok += P(mod, "SteamAPI_Shutdown", new VoidD(() => Log.W("SteamAPI_Shutdown")));
        ok += P(mod, "SteamAPI_ReleaseCurrentThreadMemory", new VoidD(() => { }));
        ok += P(mod, "SteamAPI_GetHSteamUser", new IntD(() => 1));
        ok += P(mod, "SteamAPI_GetHSteamPipe", new IntD(() => 1));
        ok += P(mod, "GetHSteamUser", new IntD(() => 1));
        ok += P(mod, "GetHSteamPipe", new IntD(() => 1));
        ok += P(mod, "SteamGameServer_GetHSteamUser", new IntD(() => GsHandle));
        ok += P(mod, "SteamGameServer_GetHSteamPipe", new IntD(() => GsHandle));
        ok += P(mod, "SteamGameServer_BSecure", new BoolD(() => 0));
        ok += P(mod, "SteamGameServer_GetSteamID", new U64D(() => Gs.SteamId));
        ok += P(mod, "SteamGameServer_Shutdown", new VoidD(() => Log.W("SteamGameServer_Shutdown")));
        ok += P(mod, "SteamGameServer_RunCallbacks", new VoidD(() => Hub.Run(true)));
        ok += P(mod, "SteamAPI_RunCallbacks", new VoidD(() => Hub.Run(false)));
        ok += P(mod, "SteamAPI_RegisterCallback", new RegD((p, id) => Hub.Register(p, id)));
        ok += P(mod, "SteamAPI_RegisterCallResult", new RegResD((p, c) => Hub.RegisterResult(p, c)));
        ok += P(mod, "SteamAPI_UnregisterCallback", new UnregD(p => Hub.Unregister(p)));
        ok += P(mod, "SteamAPI_UnregisterCallResult", new RegResD((p, c) => Hub.UnregisterResult(p, c)));
        ok += P(mod, "SteamInternal_ContextInit", new CtxD(ContextInit));
        ok += P(mod, "SteamInternal_FindOrCreateUserInterface", new FindD((u, v) => Find("FindOrCreateUserInterface", v, false)));
        ok += P(mod, "SteamInternal_FindOrCreateGameServerInterface", new FindD((u, v) => Find("FindOrCreateGameServerInterface", v, true)));
        ok += P(mod, "SteamInternal_CreateInterface", new CreateD(v => Find("CreateInterface", v, false)));
        ok += P(mod, "SteamInternal_GameServer_Init_V2", new GsInitV2D((a, b, c, d, e, f, g) => { Log.W("SteamInternal_GameServer_Init_V2 ip=" + a + " port=" + b + " query=" + c + " -> 0"); Bump(); Gs.Init(a, b, c, N.ReadStr((long)e)); return 0; }));
        ok += P(mod, "SteamClient", new ClientD(() => Factory.Get("SteamClient023", false)));
        // Valve crash handler / minidump exports: their original bodies talk to the Steam client, so they become no-ops.
        ok += P(mod, "SteamAPI_SetBreakpadAppID", new UIntD(a => { }));
        ok += P(mod, "SteamAPI_SetMiniDumpComment", new StrD(c => { }));
        ok += P(mod, "SteamAPI_WriteMiniDump", new MiniDumpD((c, i, b) => { }));
        ok += P(mod, "SteamAPI_UseBreakpadCrashHandler", new BreakpadD((v, d, t, f, c, cb) => { }));
        return ok;
    }

    private static int P(IntPtr mod, string name, Delegate d)
    {
        try
        {
            var addr = N.GetProcAddress(mod, name);
            if (addr == IntPtr.Zero) { Report.Add(name + ": export not found"); return 0; }
            var before = new byte[16]; Marshal.Copy(addr, before, 0, 16);
            var thunk = Marshal.GetFunctionPointerForDelegate(d);
            Keep.Add(d);
            var code = new byte[12];
            code[0] = 0x48; code[1] = 0xB8; BitConverter.GetBytes((long)thunk).CopyTo(code, 2); code[10] = 0xFF; code[11] = 0xE0;
            if (!N.VirtualProtect(addr, (UIntPtr)12, 0x40, out var old)) { Report.Add(name + ": VirtualProtect failed"); return 0; }
            Marshal.Copy(code, 0, addr, 12);
            N.VirtualProtect(addr, (UIntPtr)12, old, out _);
            N.FlushInstructionCache(N.GetCurrentProcess(), addr, (UIntPtr)12);
            Report.Add(name + ": patched @0x" + ((long)addr).ToString("X") + " (was " + BitConverter.ToString(before, 0, 12).Replace("-", "") + ")");
            return 1;
        }
        catch (Exception ex) { Report.Add(name + ": " + ex.Message); return 0; }
    }

    private static void Bump() { lock (CtxLock) _ctr++; }

    private static int Init(string via, IntPtr outErr)
    {
        Log.W(via + " called -> forcing success (original body not run)");
        try { if (outErr != IntPtr.Zero) Marshal.WriteByte(outErr, 0, 0); } catch { }
        Bump();
        StartSession();
        return 0;
    }

    public static void StartSessionPublic() => StartSession();

    private static void StartSession()
    {
        lock (CtxLock) { if (_sessionStarted) return; _sessionStarted = true; }
        // One bounded attempt on the init call, then keep trying in the background.
        var ok = false;
        try { ok = Srv.EnsureSession(5000); } catch (Exception ex) { Log.W("session: " + ex.Message); }
        if (!ok) ThreadPool.QueueUserWorkItem(_ =>
        {
            while (!Srv.HasSession) { Thread.Sleep(3000); try { Srv.EnsureSession(5000); } catch { } }
            Social.Refresh(true);
            EventLoop.Start();
        });
        if (ok)
        {
            // friends loaded right away so the first GetFriendCount of the game already sees them
            try { Social.Refresh(true); } catch (Exception ex) { Log.W("friends: " + ex.Message); }
            EventLoop.Start();
        }
    }

    private static IntPtr Find(string via, IntPtr verPtr, bool gs)
    {
        var v = N.ReadStr((long)verPtr);
        var p = Factory.Get(v, gs);
        Log.W("SteamInternal_" + via + " " + v + " -> 0x" + ((long)p).ToString("X"));
        return p;
    }

    /// <summary>Port of SteamInternal.SteamInternal_ContextInit (the original compares against a counter owned by the real init).</summary>
    private static IntPtr ContextInit(IntPtr data)
    {
        if (data == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var fn = Marshal.ReadIntPtr(data);
            if (fn == IntPtr.Zero) return IntPtr.Zero;
            var counterPtr = IntPtr.Add(data, 8);
            var slot = IntPtr.Add(data, 16);
            lock (CtxLock)
            {
                var cur = Interlocked.Read(ref _ctr);
                var stored = Marshal.ReadIntPtr(counterPtr).ToInt64();
                if (stored != cur)
                {
                    Marshal.GetDelegateForFunctionPointer<CtxInitFn>(fn)(slot);
                    Marshal.WriteIntPtr(counterPtr, new IntPtr(cur));
                    Log.W("SteamInternal_ContextInit initialized counter=" + cur);
                }
            }
            return slot;
        }
        catch (Exception ex) { Log.W("ContextInit failed: " + ex.Message); return IntPtr.Zero; }
    }
}

/// <summary>Server event pump (api/events long poll): friend events refresh the model and post PersonaStateChange_t; gc_message events feed the GC queue.</summary>
internal static class EventLoop
{
    private static int _started;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        new Thread(Loop) { IsBackground = true, Name = "skynet-events" }.Start();
    }

    private static void Loop()
    {
        var cursor = "";
        var epoch = -1;
        while (true)
        {
            try
            {
                if (!Srv.HasSession && !Srv.EnsureSession(3000)) { Thread.Sleep(1000); continue; }
                // any relogin (here or in a worker that got a 401) changes the epoch: new session, new cursor (its first batch is a replay)
                var e0 = Srv.SessionEpoch;
                if (e0 != epoch) { epoch = e0; cursor = ""; }
                var initial = cursor.Length == 0;
                var env = Srv.Events(cursor, 1000);
                if (env == null) { Thread.Sleep(500); continue; }
                var c = J.S(env, "Cursor");
                if (c.Length > 0) cursor = c;
                var evs = J.L(env, "Events");
                if (initial && c.Length > 0) Social.Refresh(true);   // replay batch: social events are skipped, one snapshot is the truth
                var social = false;
                foreach (var e in evs)
                {
                    var t = J.S(e, "Type");
                    switch (t)
                    {
                        case "persona_state_changed": case "friend_added": case "friend_request_received": case "friend_request_sent":
                        case "friend_presence_changed": case "friend_removed":
                            if (!initial) social = true;
                            break;
                        case "lobby_created": case "lobby_updated": case "lobby_member_updated": case "lobby_joined": case "lobby_left": case "lobby_removed":
                            if (!initial) Lobbies.OnEvent(t, e);
                            break;
                        case "lobby_invite": case "game_invite":
                            if (!initial) OverlayHost.OnInvite(t, e);
                            break;
                        case "p2p_packet":
                            if (!initial) SteamNetworking.OnEvent(e);
                            break;
                        case "gc_message":
                            if (initial || J.S(e, "PayloadBase64").Length == 0) break;
                            var tj = J.Get(e, "TargetJobId");
                            GcBridge.PushServerMessage((uint)J.U64(e, "MessageType"), Convert.FromBase64String(J.S(e, "PayloadBase64")), tj == null ? ulong.MaxValue : J.U64(e, "TargetJobId"), J.B(e, "Protobuf"));
                            break;
                    }
                }
                if (social) Social.Refresh(true);
            }
            catch (Exception ex) { Log.W("event loop: " + ex.Message); Thread.Sleep(500); }
        }
    }
}
