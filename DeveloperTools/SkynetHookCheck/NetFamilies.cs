using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Hook;
using SKYNET.Iface;

namespace SKYNET.Hook.Check;

/// <summary>
/// `netfamilies`: the networking and matchmaking families through the native vtable of every spec version (the way the game calls them), without a game and without
/// a server: bind coverage and struct sizes, ISteamNetworkingSockets 002..013 loopback / user data / name / flush / pair / lanes / identity / SendMessages,
/// the global status function pointer, ISteamNetworkingUtils 001..004, SteamNetworkingSocketsSerialized, ISteamNetworking 003..006 (packets and the old sockets over
/// fake relay frames), ISteamNetworkingMessages, ISteamMatchmaking 001..009 through a fake server transport, ISteamMatchmakingServers 002/003, game search, parties,
/// master server updater.
/// </summary>
internal static class NetFamilies
{
    private delegate long Native(IntPtr fn, long a, long b, long c, long d, long e, long f, long g, long h);
    private delegate float NativeF(IntPtr fn, long a, long b);
    private static readonly Native Calli = MakeCalli();
    private static readonly NativeF CalliF = MakeCalliF();

    private static Native MakeCalli()
    {
        var args = new[] { typeof(IntPtr), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) };
        var dm = new System.Reflection.Emit.DynamicMethod("calli", typeof(long), args, typeof(NetFamilies).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 1; i < 9; i++) il.Emit(System.Reflection.Emit.OpCodes.Ldarg, i);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, typeof(long), new[] { typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) });
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Native)dm.CreateDelegate(typeof(Native));
    }

    private static NativeF MakeCalliF()
    {
        var args = new[] { typeof(IntPtr), typeof(long), typeof(long) };
        var dm = new System.Reflection.Emit.DynamicMethod("calliF", typeof(float), args, typeof(NetFamilies).Module, true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1); il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2); il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, typeof(float), new[] { typeof(long), typeof(long) });
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (NativeF)dm.CreateDelegate(typeof(NativeF));
    }

    private static int _bad;
    private static void Check(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("netfamilies FAIL: " + what); } }

    private static readonly Dictionary<string, List<SpecRow>> Rows = new Dictionary<string, List<SpecRow>>();
    private static SpecRow Row(string spec, string name)
    {
        if (!Rows.TryGetValue(spec, out var l)) Rows[spec] = l = SpecStore.Load(spec, out _)!;
        return l.First(r => r.Name == name);
    }
    private static bool Has(string spec, string name) { if (!Rows.TryGetValue(spec, out var l)) Rows[spec] = l = SpecStore.Load(spec, out _)!; return l.Any(r => r.Name == name); }
    private static IfaceObj Obj(string spec, bool gs) => Factory.ByPtr(Factory.Get(spec, gs))!;
    private static bool Bound(string spec, string name, bool gs = false) => Obj(spec, gs).Slots[Row(spec, name).Index].Impl != null;
    private static IntPtr Fn(string spec, string name, bool gs = false) { var o = Obj(spec, gs); return Marshal.ReadIntPtr(o.Vtable, Row(spec, name).Index * 8); }
    private static long C(string spec, bool gs, string name, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0, long f = 0, long g = 0)
    {
        var o = Obj(spec, gs);
        return Calli(Marshal.ReadIntPtr(o.Vtable, Row(spec, name).Index * 8), (long)o.Ptr, a, b, c, d, e, f, g);
    }
    private static long CU(string spec, string name, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0, long f = 0, long g = 0) => C(spec, false, name, a, b, c, d, e, f, g);

    private static List<(int Id, byte[] Data)> Drain(bool gs)
    {
        var l = new List<(int, byte[])>();
        while (Hub.TryDequeue(gs, out var p)) l.Add((p.Id, p.Data));
        return l;
    }

    private static IntPtr Ident(ulong id) { var p = Marshal.AllocHGlobal(136); NetStructs.WriteIdentity(p, id); return p; }
    private static IntPtr Bytes(params byte[] b) { var p = Marshal.AllocHGlobal(Math.Max(1, b.Length)); Marshal.Copy(b, 0, p, b.Length); return p; }
    private static IntPtr Str(string s) => N.Str(s);
    private static string Text(IntPtr p, int max = 256) { var b = new byte[max]; Marshal.Copy(p, b, 0, max); var n = Array.IndexOf(b, (byte)0); return Encoding.UTF8.GetString(b, 0, n < 0 ? max : n); }
    private static IntPtr Buf(int n) { var p = Marshal.AllocHGlobal(n); for (var i = 0; i < n; i++) Marshal.WriteByte(p, i, 0); return p; }
    private static byte[] Read(IntPtr p, int n) { var b = new byte[n]; Marshal.Copy(p, b, 0, n); return b; }
    private static ulong SelfId() => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;

    private static string[] Versions(string family) => SpecStore.Names().Where(n => System.Text.RegularExpressions.Regex.IsMatch(n, "^" + family + @"\d+$")).ToArray();

    public static int Run()
    {
        _bad = 0;
        Drain(false); Drain(true);
        Coverage();
        SocketsVersions();
        StatusPointer();
        Utils();
        Serialized();
        Networking();
        LegacySocketsApi();
        Messages();
        Lobbies2();
        Mms2();
        Tier2();
        Console.WriteLine("netfamilies: bind coverage, per-version calls, " + _bad + " problems");
        return _bad == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- bind coverage (what the families bind, per version)

    private static void Coverage()
    {
        var always = new[] { "AcceptConnection", "CloseConnection", "SetConnectionUserData", "GetConnectionUserData", "SetConnectionName", "GetConnectionName", "FlushMessagesOnConnection", "GetDetailedConnectionStatus", "CloseListenSocket", "SendMessageToConnection" };
        foreach (var v in Versions("SteamNetworkingSockets"))
        {
            foreach (var m in always) Check(Bound(v, m), v + "." + m + " is bound");
            foreach (var m in new[] { "CreateListenSocketP2P", "ConnectP2P", "GetConnectionInfo", "ReceiveMessagesOnConnection", "CreateSocketPair", "GetIdentity", "GetListenSocketAddress", "CreateListenSocketIP" })
            {
                var other = v == "SteamNetworkingSockets001" && (m == "GetConnectionInfo" || m == "ReceiveMessagesOnConnection");   // the 001 info and message structures are another layout
                if (Has(v, m)) Check(Bound(v, m) == !other, v + "." + m + (other ? " (another ABI) stays default" : " is bound"));
            }
            if (v.CompareTo("SteamNetworkingSockets008") >= 0) foreach (var m in new[] { "CreatePollGroup", "DestroyPollGroup", "SetConnectionPollGroup", "ReceiveMessagesOnPollGroup" }) Check(Bound(v, m), v + "." + m + " is bound");
            if (Has(v, "SendMessages")) Check(Bound(v, "SendMessages"), v + ".SendMessages is bound");
            if (Has(v, "ConnectByIPAddress")) Check(!Bound(v, "ConnectByIPAddress"), v + ".ConnectByIPAddress stays default (an IP peer has no identity to route)");
        }
        foreach (var v in Versions("SteamNetworkingUtils"))
        {
            foreach (var m in new[] { "CheckPingDataUpToDate", "GetLocalPingLocation", "GetLocalTimestamp", "SetConfigValue", "GetConfigValue", "GetConfigValueInfo", "SteamNetworkingIPAddr_ToString", "SteamNetworkingIdentity_ParseString", "GetPingToDataCenter" }) Check(Bound(v, m), v + "." + m + " is bound");
            if (Has(v, "GetRelayNetworkStatus")) Check(Bound(v, "GetRelayNetworkStatus"), v + ".GetRelayNetworkStatus is bound");
            if (Has(v, "AllocateMessage")) Check(Bound(v, "AllocateMessage"), v + ".AllocateMessage is bound");
        }
        Check(!Bound("SteamNetworkingUtils001", "IsPingMeasurementInProgress"), "SteamNetworkingUtils001.IsPingMeasurementInProgress stays default");
        foreach (var v in Versions("SteamNetworkingSocketsSerialized"))
        {
            Check(Bound(v, "GetCertAsync") && Bound(v, "PostConnectionStateMsg"), v + " binds GetCertAsync and PostConnectionStateMsg");
            if (Has(v, "BAllowDirectConnectToPeer")) Check(Bound(v, "BAllowDirectConnectToPeer"), v + ".BAllowDirectConnectToPeer is bound");
            Check(!Bound(v, "GetNetworkConfigJSON") && !Bound(v, "SendP2PRendezvous"), v + ": GetNetworkConfigJSON and the rendezvous calls are not ported");
        }
        foreach (var v in Versions("SteamNetworking"))
        {
            foreach (var m in new[] { "CreateListenSocket", "CreateP2PConnectionSocket", "DestroySocket", "DestroyListenSocket", "SendDataOnSocket", "IsDataAvailableOnSocket", "RetrieveDataFromSocket", "IsDataAvailable", "RetrieveData", "GetSocketInfo", "GetListenSocketInfo" }) Check(Bound(v, m), v + "." + m + " is bound");
            Check(!Bound(v, "CreateConnectionSocket"), v + ".CreateConnectionSocket stays default");
            if (Has(v, "SendP2PPacket")) foreach (var m in new[] { "SendP2PPacket", "IsP2PPacketAvailable", "ReadP2PPacket", "AcceptP2PSessionWithUser", "CloseP2PSessionWithUser", "GetP2PSessionState" }) Check(Bound(v, m), v + "." + m + " is bound");
            if (Has(v, "GetMaxPacketSize")) Check(Bound(v, "GetMaxPacketSize") && Bound(v, "GetSocketConnectionType"), v + ".GetMaxPacketSize / GetSocketConnectionType are bound");
            if (Has(v, "CloseP2PChannelWithUser")) Check(Bound(v, "CloseP2PChannelWithUser") && Bound(v, "AllowP2PPacketRelay"), v + ".CloseP2PChannelWithUser / AllowP2PPacketRelay are bound");
        }
        foreach (var v in Versions("SteamMatchMaking"))
        {
            foreach (var m in new[] { "GetLobbyByIndex", "LeaveLobby", "GetNumLobbyMembers", "GetLobbyMemberByIndex", "GetLobbyData", "SetLobbyData", "RequestLobbyData", "SetLobbyMemberData", "GetLobbyMemberData", "InviteUserToLobby", "SendLobbyChatMsg", "GetLobbyChatEntry", "GetFavoriteGameCount", "AddFavoriteGame", "GetFavoriteGame", "RemoveFavoriteGame" })
                if (Has(v, m)) Check(Bound(v, m), v + "." + m + " is bound");
            foreach (var m in new[] { "CreateLobby", "CreateLobby_OLD", "RequestLobbyList", "RequestLobbyList_OLD", "JoinLobby", "JoinLobby_OLD" }) if (Has(v, m)) Check(Bound(v, m), v + "." + m + " is bound");
            foreach (var m in new[] { "SetLobbyMemberLimit", "GetLobbyGameServer", "SetLobbyGameServer", "SetLobbyOwner", "SetLobbyType", "DeleteLobbyData", "SetLinkedLobby", "AddRequestLobbyListStringFilter", "AddRequestLobbyListFilter", "AddRequestLobbyListNearValueFilter", "AddRequestLobbyListSlotsAvailableFilter", "GetLobbyDistance" }) if (Has(v, m)) Check(Bound(v, m), v + "." + m + " is bound");
            Check(Obj(v, true).Slots.All(s => s == null || s.Impl == null), v + ": the game-server object has no overrides (client interface)");
        }
        foreach (var v in Versions("SteamMatchMakingServers"))
        {
            Check(Bound(v, "PingServer") && Bound(v, "PlayerDetails") && Bound(v, "ServerRules") && Bound(v, "CancelServerQuery"), v + " binds the server queries");
            var handles = v != "SteamMatchMakingServers001";
            foreach (var m in new[] { "RequestInternetServerList", "RequestLANServerList", "RequestFriendsServerList", "RequestFavoritesServerList", "RequestHistoryServerList", "RequestSpectatorServerList", "GetServerDetails", "CancelQuery", "RefreshQuery", "IsRefreshing", "GetServerCount", "RefreshServer", "ReleaseRequest" })
                if (Has(v, m)) Check(Bound(v, m) == (handles || m == "ReleaseRequest"), v + "." + m + (handles ? " is bound" : " (EMatchMakingType ABI) stays default"));
            if (Has(v, "ServerFriends")) Check(!Bound(v, "ServerFriends"), v + ".ServerFriends stays default");
        }
        foreach (var row in SpecStore.Load("SteamMatchGameSearch001", out _)!) Check(Bound("SteamMatchGameSearch001", row.Name) == (row.Ret == "EGameSearchErrorCode_t"), "SteamMatchGameSearch001." + row.Name + " by return type");
        Check(Obj("SteamMasterServerUpdater001", false).Slots.All(s => s == null || s.Impl == null), "SteamMasterServerUpdater001: no override (every call answers false/0 like the default slots)");
        var ps = Obj("SteamParties002", false).Slots.Where(s => s != null && s.Impl != null).Select(s => s.Row.Name).OrderBy(x => x).ToArray();
        Check(ps.SequenceEqual(new[] { "GetBeaconDetails", "GetNumAvailableBeaconLocations" }), "SteamParties002 overrides exactly the two out-parameter calls");
        Check(Bound("SteamNetworkingMessages002", "SendMessageToUser") && Bound("SteamNetworkingMessages002", "GetSessionConnectionInfo"), "SteamNetworkingMessages002 is bound");
    }

    // ---------------------------------------------------------------- ISteamNetworkingSockets, every version

    private sealed class Cb { public uint Conn; public int Old, State; }
    private static List<Cb> Conns(bool gs) => Drain(gs).Where(x => x.Id == 1221).Select(x => new Cb { Conn = BitConverter.ToUInt32(x.Data, 0), Old = BitConverter.ToInt32(x.Data, 704), State = BitConverter.ToInt32(x.Data, 8 + 176) }).ToList();

    private static void SocketsVersions()
    {
        foreach (var v in Versions("SteamNetworkingSockets"))
        {
            if (v == "SteamNetworkingSockets001") continue;
            var n = int.Parse(v.Substring(v.Length - 3));
            var gsId = Gs.SteamId;
            var ls = (uint)C(v, true, "CreateListenSocketP2P", 0, 0, 0);
            Check(ls != 0, v + ": CreateListenSocketP2P");
            var c = (uint)CU(v, "ConnectP2P", (long)Ident(gsId), 0, 0, 0);
            Check(c != 0, v + ": ConnectP2P to the game server of this process");
            var cc = Conns(false); var sc = Conns(true);
            var s = sc.Count == 1 ? sc[0].Conn : 0;
            Check(cc.Count == 1 && cc[0].State == Net.Connecting && sc.Count == 1 && sc[0].State == Net.Connecting, v + ": both sides see Connecting");
            Check(CU(v, "FlushMessagesOnConnection", c) == 41, v + ": Flush while connecting = Ignored");
            Check(C(v, true, "AcceptConnection", s) == 1, v + ": AcceptConnection");
            Conns(false); Conns(true);
            Check(CU(v, "FlushMessagesOnConnection", c) == 1 && CU(v, "FlushMessagesOnConnection", 99999) == 8, v + ": Flush when connected = OK, unknown = InvalidParam");

            var hello = Bytes(7, 8, 9);
            var no = Buf(8);
            Check(CU(v, "SendMessageToConnection", c, (long)hello, 3, 8, (long)no) == 1 && (n < 6 || Marshal.ReadInt64(no) == 1), v + ": SendMessageToConnection" + (n >= 6 ? " writes the message number" : ""));
            var arr = Buf(32);
            var got = (int)C(v, true, "ReceiveMessagesOnConnection", s, (long)arr, 4);
            Check(got == 1 && Read(Marshal.ReadIntPtr(Marshal.ReadIntPtr(arr, 0), 0), 3).SequenceEqual(new byte[] { 7, 8, 9 }), v + ": ReceiveMessagesOnConnection delivers the bytes");
            if (got == 1) NetStructs.ReleaseMessage(Marshal.ReadIntPtr(arr, 0));

            // user data, name, info
            Check(CU(v, "GetConnectionUserData", c) == -1 && CU(v, "SetConnectionUserData", c, 0x1234567890L) == 1 && CU(v, "GetConnectionUserData", c) == 0x1234567890L, v + ": connection user data (-1, set, get)");
            var info = Buf(696);
            Check(CU(v, "GetConnectionInfo", c, (long)info) == 1 && Marshal.ReadInt64(info, 136) == 0x1234567890L && Marshal.ReadInt32(info, 176) == Net.Connected, v + ": GetConnectionInfo reports the user data and state");
            CU(v, "SetConnectionName", c, (long)Str("alpha"));
            var nb = Buf(16);
            Check(CU(v, "GetConnectionName", c, (long)nb, 16) == 1 && Text(nb) == "alpha" && CU(v, "GetConnectionName", c, (long)nb, 3) == 1 && Text(nb) == "al" && CU(v, "GetConnectionName", 4242, (long)nb, 16) == 0, v + ": connection name (set, truncated, unknown = false)");
            var db = Buf(128);
            Check(CU(v, "GetDetailedConnectionStatus", 4242, (long)db, 128) == -1 && CU(v, "GetDetailedConnectionStatus", c, (long)db, 128) == 0 && Text(db).StartsWith("SKYNET P2P: Connected remote=steamid:" + gsId), v + ": GetDetailedConnectionStatus text");
            Check(CU(v, "GetDetailedConnectionStatus", c, (long)db, 8) > 8 && Text(db).Length == 7, v + ": GetDetailedConnectionStatus returns the size needed for a small buffer");

            // identity, listen socket address
            var idb = Buf(136);
            Check(CU(v, "GetIdentity", (long)idb) == 1 && Marshal.ReadInt32(idb, 0) == 16 && (ulong)Marshal.ReadInt64(idb, 8) == SelfId() && C(v, true, "GetIdentity", (long)idb) == 1 && (ulong)Marshal.ReadInt64(idb, 8) == gsId, v + ": GetIdentity (client and game-server object)");
            var addr = Buf(18); var want = new byte[18]; want[10] = 0xFF; want[11] = 0xFF; want[12] = 1; want[13] = 2; want[14] = 3; want[15] = 4; want[16] = 0x87; want[17] = 0x69;
            var ipl = (uint)CU(v, "CreateListenSocketIP", (long)Bytes(want), 0, 0);
            var back = Buf(18);
            Check(ipl != 0 && CU(v, "GetListenSocketAddress", ipl, (long)back) == 1 && Read(back, 18).SequenceEqual(want), v + ": CreateListenSocketIP keeps its address for GetListenSocketAddress");
            Check(C(v, true, "GetListenSocketAddress", ls, (long)back) == 1 && Read(back, 18).All(x => x == 0) && CU(v, "GetListenSocketAddress", 4242, (long)back) == 0, v + ": a P2P listen socket has a zero address, unknown = false");
            Check(CU(v, "ConnectByIPAddress", (long)Bytes(want), 0, 0, 0) == 0, v + ": ConnectByIPAddress = 0");
            CU(v, "CloseListenSocket", ipl);

            if (Has(v, "ConfigureConnectionLanes")) Check(CU(v, "ConfigureConnectionLanes", c, 2, 0, 0) == 1 && CU(v, "ConfigureConnectionLanes", c, -1, 0, 0) == 8 && CU(v, "ConfigureConnectionLanes", 4242, 1, 0, 0) == 8, v + ": ConfigureConnectionLanes");
            if (Has(v, "GetConnectionRealTimeStatus")) Check(CU(v, "GetConnectionRealTimeStatus", c, 0, 0, 0) == 1 && CU(v, "GetConnectionRealTimeStatus", 4242, 0, 0, 0) == 3, v + ": GetConnectionRealTimeStatus");
            if (Has(v, "InitAuthentication")) { var au = Buf(260); Check(CU(v, "InitAuthentication") == 100 && CU(v, "GetAuthenticationStatus", (long)au) == 100 && Marshal.ReadInt32(au, 0) == 100, v + ": authentication status"); }
            if (Has(v, "ResetIdentity")) { var rb = Ident(5); CU(v, "ResetIdentity", (long)rb); Check(Read(rb, 136).All(x => x == 0), v + ": ResetIdentity clears the identity"); }
            if (Has(v, "GetHostedDedicatedServerAddress") && Row(v, "GetHostedDedicatedServerAddress").Ret == "EResult") Check(CU(v, "GetHostedDedicatedServerAddress", 0) == 42 && CU(v, "GetGameCoordinatorServerLogin", 0, 0, 0) == 3, v + ": hosted server address = NoMatch, GC login = NoConnection");
            if (Has(v, "GetRemoteFakeIPForConnection")) Check(CU(v, "GetRemoteFakeIPForConnection", c, 0) == 42, v + ": GetRemoteFakeIPForConnection = NoMatch");

            // SendMessages with messages built the way the library hands them out (own release function), and with AllocateMessage blocks
            if (Has(v, "SendMessages"))
            {
                var released = 0;
                var rel = new NetStructs.ReleaseFn(m => { released++; });
                Keep.Add(rel);
                var relPtr = Marshal.GetFunctionPointerForDelegate(rel);
                var msgs = Buf(24); var nums = Buf(24);
                for (var i = 0; i < 3; i++)
                {
                    var m = Buf(216 + 8); var data = new byte[] { (byte)(10 + i), 1 };
                    Marshal.WriteIntPtr(m, 0, m + 216); Marshal.Copy(data, 0, m + 216, 2); Marshal.WriteInt32(m, 8, 2);
                    Marshal.WriteInt32(m, 12, i == 2 ? 31337 : (int)c); Marshal.WriteInt32(m, 196, 8); Marshal.WriteIntPtr(m, 184, relPtr);
                    Marshal.WriteIntPtr(msgs, i * 8, m);
                }
                CU(v, "SendMessages", 3, (long)msgs, (long)nums, 1);
                var n0 = Marshal.ReadInt64(nums, 0); var n1 = Marshal.ReadInt64(nums, 8); var n2 = Marshal.ReadInt64(nums, 16);
                Check(n0 > 0 && n1 == n0 + 1 && n2 == -8 && released == 3, v + ": SendMessages: numbers " + n0 + "," + n1 + ",-InvalidParam (" + n2 + "), every message released (" + released + ")");
                var rx = Buf(64); var cnt = (int)C(v, true, "ReceiveMessagesOnConnection", s, (long)rx, 8);
                Check(cnt == 2, v + ": the two sent messages arrive");
                for (var i = 0; i < cnt; i++) NetStructs.ReleaseMessage(Marshal.ReadIntPtr(rx, i * 8));
            }

            // socket pair: both ends connected, messages both ways
            var p1 = Buf(4); var p2 = Buf(4);
            var pairOk = CU(v, "CreateSocketPair", (long)p1, (long)p2, 1, 0, 0) == 1;
            uint h1 = (uint)Marshal.ReadInt32(p1), h2 = (uint)Marshal.ReadInt32(p2);
            Check(pairOk && h1 != 0 && h2 != 0 && h1 != h2, v + ": CreateSocketPair");
            var all = true;
            for (var i = 0; i < 100 && pairOk; i++)
            {
                var b = Bytes((byte)i);
                all &= CU(v, "SendMessageToConnection", h1, (long)b, 1, 8, 0) == 1 && CU(v, "SendMessageToConnection", h2, (long)b, 1, 8, 0) == 1;
            }
            var r1 = Buf(8 * 128); var r2 = Buf(8 * 128);
            Check(all && CU(v, "ReceiveMessagesOnConnection", h1, (long)r1, 128) == 100 && CU(v, "ReceiveMessagesOnConnection", h2, (long)r2, 128) == 100, v + ": socket pair: 100 messages each way");
            Check(CU(v, "GetConnectionInfo", h1, (long)info) == 1 && Marshal.ReadInt32(info, 0) == 1 && Marshal.ReadInt32(info, 176) == Net.Connected, v + ": socket pair without identities reports the local host");
            Check(Conns(false).Count == 0, v + ": a socket pair posts no status callbacks");
            CU(v, "CloseConnection", h1, 0, 0, 0); CU(v, "CloseConnection", h2, 0, 0, 0);

            // close: the peer is told, the listener goes
            CU(v, "CloseConnection", c, 0, 0, 0);
            Check(C(v, true, "CloseListenSocket", ls) == 1, v + ": CloseListenSocket");
            C(v, true, "CloseConnection", s, 0, 0, 0);
            Conns(false); Conns(true);
        }
        // poll groups on one version (the engine is the same for all)
        {
            var v = "SteamNetworkingSockets009";
            var ls = (uint)C(v, true, "CreateListenSocketP2P", 0, 0, 0);
            var pg = (uint)C(v, true, "CreatePollGroup");
            var c = (uint)CU(v, "ConnectP2P", (long)Ident(Gs.SteamId), 0, 0, 0);
            var s = Conns(true).FirstOrDefault()?.Conn ?? 0; Conns(false);
            C(v, true, "AcceptConnection", s); Conns(true); Conns(false);
            Check(C(v, true, "SetConnectionPollGroup", s, pg) == 1, "009: SetConnectionPollGroup");
            var b = Bytes(5); CU(v, "SendMessageToConnection", c, (long)b, 1, 8, 0);
            var arr = Buf(16);
            Check(C(v, true, "ReceiveMessagesOnPollGroup", pg, (long)arr, 2) == 1, "009: ReceiveMessagesOnPollGroup");
            NetStructs.ReleaseMessage(Marshal.ReadIntPtr(arr, 0));
            C(v, true, "DestroyPollGroup", pg); CU(v, "CloseConnection", c, 0, 0, 0); C(v, true, "CloseListenSocket", ls); Conns(false); Conns(true);
        }
        // the 001 layout is not ported
        Check(!Bound("SteamNetworkingSockets001", "ConnectBySteamID") && !Bound("SteamNetworkingSockets001", "GetConnectionInfo") && !Bound("SteamNetworkingSockets001", "ReceiveMessagesOnConnection"), "001: connect by SteamID, info and receive (another ABI) stay default");
        Check(Bound("SteamNetworkingSockets001", "AcceptConnection") && Bound("SteamNetworkingSockets001", "SendMessageToConnection"), "001: the calls with the same layout are bound");
        // a hosted dedicated server listen socket is a P2P listen socket
        var hs = C("SteamNetworkingSockets004", true, "CreateHostedDedicatedServerListenSocket", 5);
        Check(hs != 0 && C("SteamNetworkingSockets004", true, "CreateHostedDedicatedServerListenSocket", 5) == 0, "004: CreateHostedDedicatedServerListenSocket listens like CreateListenSocketP2P (a second one on the port is refused)");
        C("SteamNetworkingSockets004", true, "CloseListenSocket", hs);
    }

    
    private static readonly List<object> Keep = new List<object>();

    // ---------------------------------------------------------------- the global status function pointer

    

    private static void ResetAnnounced() { lock (NetSerialized.Announced) { NetSerialized.Announced[0] = false; NetSerialized.Announced[1] = false; } }

    private static void StatusPointer()
    {
        var calls = new List<(uint Conn, int State, Thread T)>();
        var cb = new SteamNetworkingUtils.StatusFn(p => calls.Add(((uint)Marshal.ReadInt32(p, 0), Marshal.ReadInt32(p, 8 + 176), Thread.CurrentThread)));
        Keep.Add(cb);
        var fnPtr = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(fnPtr, Marshal.GetFunctionPointerForDelegate(cb));   // the SDK passes the address of the function pointer
        var u = "SteamNetworkingUtils004";
        Check(CU(u, "SetConfigValue", 201, 1, 0, 5, (long)fnPtr) == 1, "SetConfigValue(connection status callback) accepted");
        var other = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(other, Marshal.GetFunctionPointerForDelegate(new SteamNetworkingUtils.StatusFn(p => calls.Add((0xFFFFu, 0, Thread.CurrentThread)))));
        Keep.Add(other);
        Check(CU(u, "SetConfigValue", 201, 3, 0, 5, (long)other) == 1 && SteamNetworkingUtils.ConnectionStatusFn == Marshal.ReadIntPtr(fnPtr), "SetConfigValue of a connection-scope pointer is accepted without effect");
        var v = "SteamNetworkingSockets013";
        var ls = (uint)C(v, true, "CreateListenSocketP2P", 0, 0, 0);
        var c = (uint)CU(v, "ConnectP2P", (long)Ident(Gs.SteamId), 0, 0, 0);
        var cbs = Conns(false);
        Check(calls.Count == 0, "the pointer is not called from the calling thread's connect (queued for the game thread)");
        GamePump.Run();
        Check(calls.Count >= 2 && calls.Any(x => x.Conn == c && x.State == Net.Connecting) && calls.All(x => x.T == Thread.CurrentThread), "the status function pointer is called on the game thread with the 712-byte structure (" + calls.Count + " calls)");
        Check(cbs.Count == 1, "the callback queue still gets 1221 (" + cbs.Count + ")");
        Conns(true);
        CU(v, "CloseConnection", c, 0, 0, 0); C(v, true, "CloseListenSocket", ls); Conns(false); Conns(true);
        GamePump.Run();
        calls.Clear();
        Check(CU(u, "SetConfigValue", 201, 1, 0, 5, 0) == 1, "SetConfigValue(connection status callback, NULL) clears the pointer");
        var c2 = (uint)CU(v, "ConnectP2P", (long)Ident(Gs.SteamId), 0, 0, 0); GamePump.Run();
        Check(calls.Count == 0, "a cleared pointer is not called");
        CU(v, "CloseConnection", c2, 0, 0, 0); Conns(false); Conns(true); GamePump.Run();
        // the authentication and relay pointers are answered at once with the current status
        var auth = new List<int>(); var relay = new List<int>();
        var acb = new SteamNetworkingUtils.StatusFn(p => auth.Add(Marshal.ReadInt32(p, 0))); var rcb = new SteamNetworkingUtils.StatusFn(p => relay.Add(Marshal.ReadInt32(p, 0))); Keep.Add(acb); Keep.Add(rcb);
        var ap = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(ap, Marshal.GetFunctionPointerForDelegate(acb)); var rp = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(rp, Marshal.GetFunctionPointerForDelegate(rcb));
        CU(u, "SetConfigValue", 202, 1, 0, 5, (long)ap); CU(u, "SetConfigValue", 203, 1, 0, 5, (long)rp); GamePump.Run();
        Check(auth.Count >= 1 && auth[0] == 100 && relay.Count >= 1 && relay[0] == 100, "authentication and relay function pointers get the current status (100)");
        Drain(false);
        CU(u, "SetConfigValue", 202, 1, 0, 5, 0); CU(u, "SetConfigValue", 203, 1, 0, 5, 0); GamePump.Run(); Drain(false);
    }

    // ---------------------------------------------------------------- ISteamNetworkingUtils

    private static void Utils()
    {
        foreach (var v in Versions("SteamNetworkingUtils"))
        {
            Drain(false); Drain(true); ResetAnnounced();
            Check(CU(v, "CheckPingDataUpToDate") == 1, v + ": CheckPingDataUpToDate = true");
            var q = Drain(false);
            Check(q.Count(x => x.Id == 1222 && x.Data.Length == 260) == 1 && q.Count(x => x.Id == 1281 && x.Data.Length == 272) == 1 && q.Count == 2, v + ": posts one 1222 (260) and one 1281 (272) on the caller's queue");
            Check(Drain(true).Count == 0, v + ": ... and nothing on the other side");
            Check(CU(v, "CheckPingDataUpToDate") == 1 && Drain(false).Count == 0, v + ": a repeated CheckPingDataUpToDate posts nothing more");
            C(v, true, "CheckPingDataUpToDate"); Check(Drain(true).Count == 2 && Drain(false).Count == 0, v + ": a game-server object posts on the game-server queue");
            if (Has(v, "GetRelayNetworkStatus"))
            {
                var b = Buf(272); ResetAnnounced();
                Check(CU(v, "GetRelayNetworkStatus", (long)b) == 100 && Marshal.ReadInt32(b, 0) == 100 && Marshal.ReadInt32(b, 8) == 100 && Marshal.ReadInt32(b, 12) == 100 && Text(b + 16) == "Secure SDR", v + ": GetRelayNetworkStatus fills availability and text");
                Check(Drain(false).Count(x => x.Id == 1281) == 1, v + ": ... and posts 1281 once");
                Check(CU(v, "GetRelayNetworkStatus", (long)b) == 100 && Drain(false).Count == 0, v + ": a repeated GetRelayNetworkStatus posts nothing more");
            }
            if (Has(v, "AllocateMessage"))
            {
                var m = (IntPtr)CU(v, "AllocateMessage", 100);
                Check(m != IntPtr.Zero && Marshal.ReadInt32(m, 8) == 100 && Marshal.ReadIntPtr(m, 0) == m + 216 && Marshal.ReadIntPtr(m, 184) != IntPtr.Zero, v + ": AllocateMessage(100): data, size, release");
                NetStructs.ReleaseMessage(m);
            }
            Check(CU(v, "GetLocalTimestamp") > 0 && CU(v, "EstimatePingTimeFromLocalHost", 0) == 15 && CU(v, "EstimatePingTimeBetweenTwoLocations", 0, 0) == 15, v + ": timestamp and ping estimates");
            var loc = Buf(512);
            var pl = CalliF(Fn(v, "GetLocalPingLocation"), (long)Obj(v, false).Ptr, (long)loc);
            Check(pl == 2.0f && Marshal.ReadByte(loc, 0) == 20, v + ": GetLocalPingLocation returns 2.0f (xmm0) and fills the location");
            Check(CalliF(Fn(v, "GetLocalPingLocation"), (long)Obj(v, false).Ptr, 0) == -1.0f, v + ": GetLocalPingLocation(NULL) = -1");
            var sb = Buf(32);
            CU(v, "ConvertPingLocationToString", (long)loc, (long)sb, 32);
            Check(Text(sb) == "us=8+5" && CU(v, "ParsePingLocationString", (long)Str("us=8+5"), (long)loc) == 1, v + ": ping location string");
            var via = Buf(4); Marshal.WriteInt32(via, 77);
            Check(CU(v, "GetPingToDataCenter", 5, (long)via) == 0 && Marshal.ReadInt32(via) == 0 && CU(v, "GetPOPCount") == 0, v + ": no data centers");

            // text conversions
            var ip = Buf(18);
            Check(CU(v, "SteamNetworkingIPAddr_ParseString", (long)ip, (long)Str("1.2.3.4:27015")) == 1 && Read(ip, 18).SequenceEqual(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 255, 255, 1, 2, 3, 4, 0x87, 0x69 }), v + ": IPv4 parse");
            var tb = Buf(64);
            CU(v, "SteamNetworkingIPAddr_ToString", (long)ip, (long)tb, 64, 1); var withPort = Text(tb); CU(v, "SteamNetworkingIPAddr_ToString", (long)ip, (long)tb, 64, 0);
            Check(withPort == "1.2.3.4:27015" && Text(tb) == "1.2.3.4", v + ": IPv4 text with and without the port");
            Check(CU(v, "SteamNetworkingIPAddr_ParseString", (long)ip, (long)Str("[::1]:1")) == 1, v + ": IPv6 parse");
            CU(v, "SteamNetworkingIPAddr_ToString", (long)ip, (long)tb, 64, 1);
            Check(Text(tb) == "[::1]:1", v + ": IPv6 text (" + Text(tb) + ")");
            Check(CU(v, "SteamNetworkingIPAddr_ParseString", (long)ip, (long)Str("nonsense")) == 0 && Read(ip, 18).All(x => x == 0), v + ": a bad address fails and clears the structure");
            var id = Buf(136);
            Check(CU(v, "SteamNetworkingIdentity_ParseString", (long)id, (long)Str("steamid:76561197960265729")) == 1 && Marshal.ReadInt32(id, 0) == 16 && Marshal.ReadInt64(id, 8) == 76561197960265729L, v + ": identity parse");
            CU(v, "SteamNetworkingIdentity_ToString", (long)id, (long)tb, 64);
            Check(Text(tb) == "steamid:76561197960265729", v + ": identity text");
            foreach (var t in new[] { "ip:1.2.3.4:27015", "str:hello", "gen:0a0b" })
            {
                CU(v, "SteamNetworkingIdentity_ParseString", (long)id, (long)Str(t)); CU(v, "SteamNetworkingIdentity_ToString", (long)id, (long)tb, 64);
                Check(Text(tb) == t, v + ": identity round trip " + t + " -> " + Text(tb));
            }
            Check(CU(v, "SteamNetworkingIdentity_ParseString", (long)id, (long)Str("steamid:abc")) == 0 && Read(id, 136).All(x => x == 0), v + ": a bad identity fails and clears the structure");

            // config values
            var dt = Buf(4); Marshal.WriteInt32(dt, 9);
            Check(CU(v, "GetConfigValue", 1, 1, 0, (long)dt, 0, 0) == 0 && Marshal.ReadInt32(dt) == 0, v + ": GetConfigValue writes data type 0");
            if (Row(v, "GetConfigValueInfo").Ret == "bool")
            {
                var o = Buf(32); for (var i = 0; i < 32; i += 4) Marshal.WriteInt32(o, i, 9);
                Check(CU(v, "GetConfigValueInfo", 1, (long)o, (long)(o + 8), (long)(o + 12), (long)(o + 16)) == 0 && Marshal.ReadInt64(o, 0) == 0 && Marshal.ReadInt32(o, 8) == 0 && Marshal.ReadInt32(o, 12) == 0 && Marshal.ReadInt32(o, 16) == 0, v + ": GetConfigValueInfo (bool form) clears the outputs and answers false");
            }
            else
            {
                var o = Buf(8); Marshal.WriteInt32(o, 0, 9);
                Check(Text((IntPtr)CU(v, "GetConfigValueInfo", 1, (long)o, (long)(o + 4))) == "" && Marshal.ReadInt32(o, 0) == 0, v + ": GetConfigValueInfo (name form) answers \"\"");
                Check(CU(v, "GetRealIdentityForFakeIP", 0, 0) == 42, v + ": GetRealIdentityForFakeIP = NoMatch");
            }
            Check(CU(v, "SetConfigValue", 23, 1, 0, 1, 0) == 1, v + ": SetConfigValue of another value is accepted");
            Check(Drain(false).Count(x => x.Id == 1222) == 1, v + ": ... and re-posts the status for IP_AllowWithoutAuth");
        }
    }

    // ---------------------------------------------------------------- SteamNetworkingSocketsSerialized

    private static void Serialized()
    {
        foreach (var v in Versions("SteamNetworkingSocketsSerialized"))
        {
            Drain(false); Drain(true); ResetAnnounced();
            CU(v, "PostConnectionStateMsg", 0, 0);
            var q = Drain(false);
            Check(q.Count(x => x.Id == 1222) == 1 && q.Count(x => x.Id == 1281) == 1 && Drain(true).Count == 0, v + ": PostConnectionStateMsg posts the status on the caller's queue only");
            CU(v, "PostConnectionStateMsg", 0, 0); Check(Drain(false).Count == 0, v + ": a repeated PostConnectionStateMsg posts nothing more");
            if (Has(v, "BAllowDirectConnectToPeer")) Check(CU(v, "BAllowDirectConnectToPeer", (long)Ident(1)) == 1, v + ": BAllowDirectConnectToPeer = true");
            if (Has(v, "BeginAsyncRequestFakeIP")) Check(CU(v, "BeginAsyncRequestFakeIP", 1) == 1, v + ": BeginAsyncRequestFakeIP = 1");
        }
    }

    // ---------------------------------------------------------------- ISteamNetworking: packets

    private static Dictionary<string, object> P2pEv(string transport, ulong from, ulong target, int channel, byte[] payload) => new Dictionary<string, object>
    {
        ["Type"] = "p2p_packet", ["Transport"] = transport, ["TransportVersion"] = 1, ["RemoteSteamId"] = from, ["TargetSteamId"] = target, ["SourceConnectionId"] = 0L,
        ["TargetConnectionId"] = 0L, ["VirtualPort"] = 0, ["PayloadBase64"] = Convert.ToBase64String(payload), ["Channel"] = channel,
    };

    private static void Networking()
    {
        var peer = 76561198000000042UL;
        foreach (var v in new[] { "SteamNetworking003", "SteamNetworking004", "SteamNetworking005", "SteamNetworking006" })
        {
            Drain(false);
            var withChannel = Row(v, "IsP2PPacketAvailable").ParamTypes.Length > 1;
            SteamNetworking.OnEvent(P2pEv("legacy", peer, 0, 0, new byte[] { 1, 2, 3 }));
            if (withChannel) SteamNetworking.OnEvent(P2pEv("legacy", peer, 0, 5, new byte[] { 9 }));
            var sz = Buf(4);
            Check(CU(v, "IsP2PPacketAvailable", (long)sz, 0) == 1 && Marshal.ReadInt32(sz) == 3, v + ": IsP2PPacketAvailable on channel 0");
            var dest = Buf(16); var idp = Buf(8);
            Check(CU(v, "ReadP2PPacket", (long)dest, 16, (long)sz, (long)idp, 0) == 1 && Marshal.ReadInt32(sz) == 3 && Read(dest, 3).SequenceEqual(new byte[] { 1, 2, 3 }) && (ulong)Marshal.ReadInt64(idp) == peer, v + ": ReadP2PPacket on channel 0 (the channel argument is absent in 003)");
            if (withChannel)
            {
                Check(CU(v, "IsP2PPacketAvailable", (long)sz, 5) == 1 && Marshal.ReadInt32(sz) == 1, v + ": IsP2PPacketAvailable on channel 5");
                Check(CU(v, "ReadP2PPacket", (long)dest, 16, (long)sz, (long)idp, 5) == 1 && Marshal.ReadByte(dest) == 9, v + ": ReadP2PPacket on channel 5");
            }
            Check(CU(v, "AcceptP2PSessionWithUser", (long)peer) == 1 && CU(v, "CloseP2PSessionWithUser", (long)peer) == 1, v + ": accept / close session");
            if (Has(v, "CloseP2PChannelWithUser")) Check(CU(v, "CloseP2PChannelWithUser", (long)peer, 0) == 1 && CU(v, "AllowP2PPacketRelay", 1) == 1, v + ": CloseP2PChannelWithUser / AllowP2PPacketRelay = true");
            var st = Buf(20);
            Check(CU(v, "GetP2PSessionState", (long)peer, (long)st) == 1 && Marshal.ReadByte(st, 0) == 1, v + ": GetP2PSessionState");
            Drain(false);
        }
        Check(CU("SteamNetworking006", "GetMaxPacketSize", 1) == 1200, "SteamNetworking006.GetMaxPacketSize = 1200");
    }

    // ---------------------------------------------------------------- ISteamNetworking: old sockets over fake relay frames

    private static Dictionary<string, object> SnetEv(string kind, ulong from, ulong target, uint src, uint tgt, byte[]? payload = null, int vport = 0) => new Dictionary<string, object>
    {
        ["Type"] = "p2p_packet", ["Transport"] = kind, ["TransportVersion"] = 1, ["RemoteSteamId"] = from, ["TargetSteamId"] = target, ["SourceConnectionId"] = (long)src,
        ["TargetConnectionId"] = (long)tgt, ["VirtualPort"] = vport, ["PayloadBase64"] = Convert.ToBase64String(payload ?? new byte[0]), ["Channel"] = 0,
    };

    private static List<(uint Sock, uint Listen, ulong Remote, int State)> Status() => Drain(false).Where(x => x.Id == 1201).Select(x => { Check(x.Data.Length == 20, "SocketStatusCallback_t is 20 bytes"); return (BitConverter.ToUInt32(x.Data, 0), BitConverter.ToUInt32(x.Data, 4), BitConverter.ToUInt64(x.Data, 8), BitConverter.ToInt32(x.Data, 16)); }).ToList();

    private static void LegacySocketsApi()
    {
        var sent = new List<Dictionary<string, object>>();
        Net.Transmit = batch => { lock (sent) sent.AddRange(batch); return true; };
        List<Dictionary<string, object>> Take() { Check(Net.Drained(3000), "snet frames drained"); lock (sent) { var l = sent.ToList(); sent.Clear(); return l; } }
        var peer = 76561198000000077UL;
        Check(!Net.IsFrame(SnetEv("legacy_sockets_open", 1, 0, 1, 0)) && LegacySockets.IsFrame(SnetEv("legacy_sockets_open", 1, 0, 1, 0)) && !LegacySockets.IsFrame(SnetEv("sockets_open", 1, 0, 1, 0)), "legacy_sockets_* frames are not routed as sockets_* frames");
        foreach (var v in new[] { "SteamNetworking001", "SteamNetworking005", "SteamNetworking006" })
        {
            Drain(false);
            var ip6 = v.EndsWith("006");
            var vport = v.EndsWith("001") ? 21 : v.EndsWith("005") ? 22 : 23;
            long listen;
            if (ip6) { var ipst = Buf(24); listen = CU(v, "CreateListenSocket", vport, (long)ipst, 0, 1); Check(CU(v, "CreateListenSocket", vport, (long)ipst, 0, 1) == listen, v + ": the same listener key returns the same handle"); }
            else { listen = CU(v, "CreateListenSocket", vport, 0, 0, 1); Check(CU(v, "CreateListenSocket", vport, 0, 0, 1) == listen, v + ": the same listener key returns the same handle"); }
            Check(listen != 0, v + ": CreateListenSocket");
            // incoming open -> accept frame + status 1201 (Connected)
            LegacySockets.OnFrame(SnetEv("legacy_sockets_open", peer, 0, 700, 0, null, vport));
            LegacySockets.OnFrame(SnetEv("legacy_sockets_open", peer, 0, 700, 0, null, vport));   // repeated: ignored
            var f = Take(); var st = Status();
            Check(f.Count == 1 && (string)f[0]["Transport"] == "legacy_sockets_accept" && (ulong)f[0]["RemoteSteamId"] == peer && (uint)f[0]["TargetConnectionId"] == 700, v + ": open -> accept frame");
            Check(st.Count == 1 && st[0].State == 1 && st[0].Listen == (uint)listen && st[0].Remote == peer, v + ": open -> status 1201 Connected");
            var sock = st.Count == 1 ? st[0].Sock : 0;
            // data in
            LegacySockets.OnFrame(SnetEv("legacy_sockets_data", peer, 0, 700, sock, new byte[] { 4, 5, 6 }, vport));
            var sz = Buf(4); var sh = Buf(4); var dest = Buf(16);
            Check(CU(v, "IsDataAvailable", listen, (long)sz, (long)sh) == 1 && Marshal.ReadInt32(sz) == 3 && (uint)Marshal.ReadInt32(sh) == sock, v + ": IsDataAvailable on the listener names the socket");
            Check(CU(v, "IsDataAvailableOnSocket", sock, (long)sz) == 1 && Marshal.ReadInt32(sz) == 3, v + ": IsDataAvailableOnSocket");
            Check(CU(v, "RetrieveData", listen, (long)dest, 16, (long)sz, (long)sh) == 1 && Read(dest, 3).SequenceEqual(new byte[] { 4, 5, 6 }) && CU(v, "IsDataAvailableOnSocket", sock, (long)sz) == 0, v + ": RetrieveData");
            // data out
            var pl = Bytes(1, 2);
            Check(CU(v, "SendDataOnSocket", sock, (long)pl, 2, 1) == 1, v + ": SendDataOnSocket");
            f = Take();
            Check(f.Count == 1 && (string)f[0]["Transport"] == "legacy_sockets_data" && (int)f[0]["SendType"] == 2 && Convert.FromBase64String((string)f[0]["BufferBase64"]).SequenceEqual(new byte[] { 1, 2 }), v + ": data frame, reliable = send type 2");
            Check(CU(v, "SendDataOnSocket", 4242, (long)pl, 2, 1) == 0, v + ": SendDataOnSocket on an unknown socket = false");
            // info
            var rid = Buf(8); var rstate = Buf(4); var rip = Buf(24); var rport = Buf(2);
            Check(CU(v, "GetSocketInfo", sock, (long)rid, (long)rstate, (long)rip, (long)rport) == 1 && (ulong)Marshal.ReadInt64(rid) == peer && Marshal.ReadInt32(rstate) == 1, v + ": GetSocketInfo");
            Check(CU(v, "GetListenSocketInfo", listen, (long)rip, (long)rport) == 1 && CU(v, "GetListenSocketInfo", 4242, (long)rip, (long)rport) == 0, v + ": GetListenSocketInfo");
            if (Has(v, "GetSocketConnectionType")) Check(CU(v, "GetSocketConnectionType", sock) == 3 && CU(v, "GetMaxPacketSize", sock) == 1200, v + ": connection type UDPRelay, max packet 1200");
            // remote close -> state 24
            LegacySockets.OnFrame(SnetEv("legacy_sockets_close", peer, 0, 700, sock, null, vport));
            st = Status();
            Check(st.Count == 1 && st[0].State == 24, v + ": close frame -> state RemoteEndDisconnected (24)");
            Check(CU(v, "DestroySocket", sock, 1) == 1, v + ": DestroySocket");
            f = Take(); st = Status();
            Check(f.Count == 1 && (string)f[0]["Transport"] == "legacy_sockets_close" && st.Count == 1 && st[0].State == 22, v + ": DestroySocket(notify) sends a close frame and posts state LocalDisconnect (22)");
            // outgoing connect, accepted, rejected
            var cs = (uint)CU(v, "CreateP2PConnectionSocket", (long)peer, 5, 10, 1);
            f = Take(); st = Status();
            Check(cs != 0 && f.Count == 1 && (string)f[0]["Transport"] == "legacy_sockets_open" && (uint)f[0]["SourceConnectionId"] == cs && st.Count == 0, v + ": CreateP2PConnectionSocket sends an open frame");
            Check(CU(v, "SendDataOnSocket", cs, (long)pl, 2, 0) == 0, v + ": no data before the peer accepted");
            LegacySockets.OnFrame(SnetEv("legacy_sockets_accept", peer, 0, 9001, cs, null, 5));
            st = Status();
            Check(st.Count == 1 && st[0].State == 1 && st[0].Sock == cs, v + ": accept frame -> Connected");
            var cs2 = (uint)CU(v, "CreateP2PConnectionSocket", (long)peer, 6, 10, 1); Take();
            LegacySockets.OnFrame(SnetEv("legacy_sockets_reject", peer, 0, 0, cs2, null, 6));
            st = Status();
            Check(st.Count == 1 && st[0].State == 23, v + ": reject frame -> TimeoutDuringConnect (23)");
            Check(CU(v, "CreateP2PConnectionSocket", 0, 5, 10, 1) == 0, v + ": no target = 0");
            LegacySockets.OnFrame(SnetEv("legacy_sockets_open", peer, 0, 800, 0, null, 99));   // no listener on this port
            f = Take();
            Check(f.Count == 1 && (string)f[0]["Transport"] == "legacy_sockets_reject" && (uint)f[0]["TargetConnectionId"] == 800, v + ": open without a listener is rejected");
            CU(v, "DestroySocket", cs, 0); CU(v, "DestroySocket", cs2, 0);
            Check(CU(v, "DestroyListenSocket", listen, 0) == 1 && CU(v, "DestroyListenSocket", listen, 0) == 0, v + ": DestroyListenSocket, then false");
            Take(); Drain(false);
        }
    }

    // ---------------------------------------------------------------- ISteamNetworkingMessages

    private static void Messages()
    {
        var v = "SteamNetworkingMessages002";
        Drain(false); Drain(true);
        var self = SelfId(); var gsId = Gs.SteamId; var other = 76561198000000500UL;
        var data = Bytes(1, 2, 3, 4);
        Check(CU(v, "SendMessageToUser", (long)Ident(self), (long)data, 4, 8, 3) == 1, "SendMessageToUser to self");
        var arr = Buf(16);
        Check(CU(v, "ReceiveMessagesOnChannel", 3, (long)arr, 2) == 1, "the message arrives on channel 3");
        var m = Marshal.ReadIntPtr(arr, 0);
        Check(Marshal.ReadInt32(m, 8) == 4 && Marshal.ReadInt32(m, 16) == 16 && (ulong)Marshal.ReadInt64(m, 24) == self && Marshal.ReadInt32(m, 192) == 3 && Marshal.ReadInt32(m, 12) == 0 && Marshal.ReadInt64(m, 168) == 1, "message: size, identity of the sender, channel at 192, connection 0, number 1");
        NetStructs.ReleaseMessage(m);
        var q = Drain(false);
        Check(q.Count(x => x.Id == 1251 && x.Data.Length == 136) == 1, "the first message of a session posts SteamNetworkingMessagesSessionRequest_t (1251, 136 bytes) once");
        CU(v, "SendMessageToUser", (long)Ident(self), (long)data, 4, 8, 3);
        Check(Drain(false).Count(x => x.Id == 1251) == 0, "... not again for the same session");
        var again = (int)CU(v, "ReceiveMessagesOnChannel", 3, (long)arr, 2);
        for (var i = 0; i < again; i++) NetStructs.ReleaseMessage(Marshal.ReadIntPtr(arr, i * 8));
        // client -> game server of this process
        Check(CU(v, "SendMessageToUser", (long)Ident(gsId), (long)data, 4, 8, 1) == 1, "SendMessageToUser to the game server of this process");
        Check(C(v, true, "ReceiveMessagesOnChannel", 1, (long)arr, 1) == 1 && (ulong)Marshal.ReadInt64(Marshal.ReadIntPtr(arr, 0), 24) == self, "... arrives on the game-server side with the client as sender");
        NetStructs.ReleaseMessage(Marshal.ReadIntPtr(arr, 0));
        Check(CU(v, "ReceiveMessagesOnChannel", 1, (long)arr, 1) == 0, "... and not on the client side");
        // session table
        Drain(true);
        var id = Ident(other);
        Check(CU(v, "AcceptSessionWithUser", (long)id) == 0 && CU(v, "GetSessionConnectionInfo", (long)id, 0, 0) == 0, "no session: Accept = false, state None");
        var sent = new List<Dictionary<string, object>>();
        Net.Transmit = batch => { lock (sent) sent.AddRange(batch); return true; };
        Check(CU(v, "SendMessageToUser", (long)id, (long)data, 4, 0, 7) == 1 && Net.Drained(3000), "SendMessageToUser to a remote user goes to the relay");
        lock (sent) Check(sent.Count == 1 && (string)sent[0]["Transport"] == "messages" && (int)sent[0]["Channel"] == 7 && (ulong)sent[0]["RemoteSteamId"] == other, "relay frame: transport messages, remote channel");
        var info = Buf(696);
        Check(CU(v, "GetSessionConnectionInfo", (long)id, (long)info, 0) == 3 && Marshal.ReadInt32(info, 176) == 3 && (ulong)Marshal.ReadInt64(info, 8) == other, "an accepted session is Connected and the info names the remote");
        Check(CU(v, "CloseChannelWithUser", (long)id, 7) == 1 && CU(v, "CloseSessionWithUser", (long)id) == 0, "closing the last channel removes the session");
        Check(CU(v, "SendMessageToUser", (long)id, 0, 5, 0, 0) == 8 && CU(v, "SendMessageToUser", (long)Ident(0), (long)data, 4, 0, 0) == 8 && CU(v, "SendMessageToUser", (long)id, (long)data, 600000, 0, 0) == 8, "InvalidParam: NULL data with a size, no SteamID, over 512 KiB");
        // inbound from the relay
        SteamNetworkingMessages.OnFrame(P2pEv("messages", other, 0, 9, new byte[] { 5 }));
        SteamNetworkingMessages.OnFrame(P2pEv("messages", other, 0, 9, new byte[] { 6 }));
        Check(Drain(false).Count(x => x.Id == 1251) == 1, "a relay message from an unknown user posts the session request once");
        Check(CU(v, "GetSessionConnectionInfo", (long)id, (long)info, 0) == 1, "an unaccepted session is Connecting");
        Check(CU(v, "AcceptSessionWithUser", (long)id) == 1 && CU(v, "GetSessionConnectionInfo", (long)id, (long)info, 0) == 3, "Accept makes it Connected");
        Check(CU(v, "ReceiveMessagesOnChannel", 9, (long)arr, 8) == 2, "both relay messages are queued");
        for (var i = 0; i < 2; i++) NetStructs.ReleaseMessage(Marshal.ReadIntPtr(arr, i * 8));
        Check(!SteamNetworkingMessages.IsFrame(P2pEv("legacy", other, 0, 0, new byte[0])), "a legacy packet is not a messages frame");
        // queue cap: 2048 queued, the rest dropped
        for (var i = 0; i < 2050; i++) SteamNetworkingMessages.OnFrame(P2pEv("messages", other, 0, 11, new byte[] { 1 }));
        var total = 0; var big = Buf(8 * 256);
        for (var guard = 0; guard < 20; guard++) { var got = (int)CU(v, "ReceiveMessagesOnChannel", 11, (long)big, 256); for (var i = 0; i < got; i++) NetStructs.ReleaseMessage(Marshal.ReadIntPtr(big, i * 8)); total += got; if (got == 0) break; }
        Check(total == 2048, "the receive queue keeps at most 2048 messages (" + total + ")");
        CU(v, "CloseSessionWithUser", (long)id); Drain(false); Drain(true);
    }

    // ---------------------------------------------------------------- ISteamMatchmaking

    private static Dictionary<string, object> LobbyJson(ulong id, ulong owner, int max, Dictionary<string, object> data, Dictionary<string, object>? gs) => new Dictionary<string, object>
    {
        ["SteamId"] = id, ["OwnerSteamId"] = owner, ["MaxMembers"] = max, ["Joinable"] = true, ["LobbyData"] = data,
        ["Members"] = new List<object> { new Dictionary<string, object> { ["SteamId"] = owner, ["Data"] = new List<object>() } },
        ["GameServer"] = gs!,
    };

    private static void Lobbies2()
    {
        var calls = new List<(string Method, string Path, string Body)>();
        var lobbyId = (1UL << 56) | (8UL << 52) | (1UL << 32) | 0x42UL; var self = SelfId();
        var state = new Dictionary<string, object>(); var data = new Dictionary<string, object>(); Dictionary<string, object>? gsInfo = null; var owner = self; var max = 4;
        var saved = Lobbies.Transport;
        Lobbies.Transport = (method, path, body) =>
        {
            lock (calls) calls.Add((method, path, body == null ? "" : J.Dump(body)));
            var d = body as Dictionary<string, object>;
            if (method == "POST" && path == "api/lobbies") { max = (int)d!["MaxMembers"]; data = ((Dictionary<string, string>)d["LobbyData"]).ToDictionary(k => k.Key, k => (object)k.Value); return LobbyJson(lobbyId, self, max, data, null); }
            if (method == "POST" && path == "api/lobbies/query") return new List<object> { LobbyJson(lobbyId, self, max, data, null) };
            if (method == "PUT" && path.EndsWith("/settings")) { if (d!.ContainsKey("MaxMembers")) max = (int)d["MaxMembers"]; if (d.ContainsKey("OwnerSteamId")) owner = (ulong)d["OwnerSteamId"]; }
            if (method == "PUT" && path.EndsWith("/data")) data[(string)d!["Key"]] = d["Value"];
            if (method == "POST" && path.EndsWith("/data/delete")) data.Remove((string)d!["Key"]);
            if (method == "PUT" && path.EndsWith("/gameserver")) gsInfo = new Dictionary<string, object> { ["SteamId"] = d!["SteamIdGameServer"], ["IP"] = d["IP"], ["Port"] = d["Port"] };
            return LobbyJson(lobbyId, owner, max, data, gsInfo);
        };
        void Wait() => Check(Lobbies.Drained(5000), "lobby worker drained");
        (string Method, string Path, string Body)[] Calls() { lock (calls) return calls.ToArray(); }
        try
        {
            Drain(false);
            // every CreateLobby shape: SteamAPICall_t (type, max), SteamAPICall_t (type), void (bool private), void (game id, bool), void (type)
            var created = new List<(string Spec, string Name, long A, long B, int Type, int Max, bool Plain)>
            {
                ("SteamMatchMaking009", "CreateLobby", 2, 4, 2, 4, false),
                ("SteamMatchMaking006", "CreateLobby", 1, 0, 1, 250, false),
                ("SteamMatchMaking005", "CreateLobby_OLD", 2, 0, 2, 250, true),
                ("SteamMatchMaking003", "CreateLobby", 1, 0, 0, 250, true),    // bPrivate -> type 0
                ("SteamMatchMaking002", "CreateLobby", 0, 0, 2, 250, true),    // public -> type 2
                ("SteamMatchMaking001", "CreateLobby", 480, 1, 0, 250, true),  // (game id, private)
            };
            foreach (var t in created)
            {
                lock (calls) calls.Clear();
                var r = CU(t.Spec, t.Name, t.A, t.B);
                Wait();
                var post = Calls().First(x => x.Path == "api/lobbies" && x.Method == "POST");
                Check(post.Body.Contains("\"LobbyType\":" + t.Type + ",") && post.Body.Contains("\"MaxMembers\":" + t.Max), t.Spec + ".CreateLobby sends type " + t.Type + " max " + t.Max + ": " + post.Body);
                var q = Drain(false);
                Check(q.Any(x => x.Id == 504 && x.Data.Length == 24 && x.Data[16] == 1), t.Spec + ".CreateLobby posts LobbyEnter_t");
                if (t.Plain) Check(r == 0 && q.Any(x => x.Id == 513 && x.Data.Length == 16 && BitConverter.ToInt32(x.Data, 0) == 1 && BitConverter.ToUInt64(x.Data, 8) == lobbyId) && !q.Any(x => x.Id == 703), t.Spec + ".CreateLobby result is a plain LobbyCreated_t (513, 16 bytes), no call result");
                else
                {
                    var res = Buf(16);
                    Check(r != 0 && q.Any(x => x.Id == 703) && Hub.GetCallResult((ulong)r, res, 16, 513, out _) && Marshal.ReadInt32(res, 0) == 1 && (ulong)Marshal.ReadInt64(res, 8) == lobbyId, t.Spec + ".CreateLobby completes a call result");
                }
            }
            // joins
            foreach (var spec in new[] { "SteamMatchMaking009", "SteamMatchMaking005" })
            {
                var name = spec.EndsWith("009") ? "JoinLobby" : "JoinLobby_OLD";
                var r = CU(spec, name, (long)lobbyId); Wait();
                var q = Drain(false);
                if (spec.EndsWith("005")) Check(r == 0 && q.Any(x => x.Id == 504 && x.Data.Length == 24 && x.Data[16] == 1) && !q.Any(x => x.Id == 703), spec + ".JoinLobby_OLD posts LobbyEnter_t as a plain callback");
                else Check(r != 0 && q.Any(x => x.Id == 703), spec + ".JoinLobby completes a call result");
            }
            // searches with every filter form
            lock (calls) calls.Clear();
            var v = "SteamMatchMaking009";
            CU(v, "AddRequestLobbyListStringFilter", (long)Str("mode"), (long)Str("ranked"), 1);
            CU(v, "AddRequestLobbyListNearValueFilter", (long)Str("skill"), 50);
            CU(v, "AddRequestLobbyListNumericalFilter", (long)Str("n"), 3, 2);
            CU(v, "AddRequestLobbyListFilterSlotsAvailable", 2);
            var call = CU(v, "RequestLobbyList"); Wait();
            var qb = Calls().First(x => x.Path == "api/lobbies/query").Body;
            Check(call != 0 && qb.Contains("\"StringFilters\":[{\"KeyToMatch\":\"mode\",\"ValueToMatch\":\"ranked\",\"ComparisonType\":1}]") && qb.Contains("\"NearValueFilters\":[{\"KeyToMatch\":\"skill\",\"ValueToBeCloseTo\":50}]") && qb.Contains("\"SlotsAvailable\":2"), "009 RequestLobbyList sends string, near-value and slot filters: " + qb);
            Drain(false);
            CU(v, "RequestLobbyList"); Wait();
            Check(Calls().Last(x => x.Path == "api/lobbies/query").Body.Contains("\"StringFilters\":[]"), "the filters apply to one search only");
            Drain(false);
            lock (calls) calls.Clear();
            CU("SteamMatchMaking003", "AddRequestLobbyListFilter", (long)Str("k"), (long)Str("v"));
            CU("SteamMatchMaking003", "AddRequestLobbyListSlotsAvailableFilter");
            Check(CU("SteamMatchMaking003", "RequestLobbyList_OLD") == 0, "RequestLobbyList_OLD returns void");
            Wait();
            qb = Calls().First(x => x.Path == "api/lobbies/query").Body;
            var qq = Drain(false);
            Check(qb.Contains("\"ComparisonType\":0") && qb.Contains("\"KeyToMatch\":\"k\"") && qb.Contains("\"SlotsAvailable\":1") && qq.Any(x => x.Id == 510 && x.Data.Length == 4 && BitConverter.ToUInt32(x.Data, 0) == 1) && !qq.Any(x => x.Id == 703), "003: two-argument filter = Equal, slots filter = 1, result is a plain LobbyMatchList_t (510, 4 bytes)");
            lock (calls) calls.Clear();
            var pairs = Buf(1024); var kb = Encoding.UTF8.GetBytes("gk"); var vb = Encoding.UTF8.GetBytes("gv");
            Marshal.Copy(kb, 0, pairs, kb.Length); Marshal.Copy(vb, 0, pairs + 256, vb.Length);
            Check(CU("SteamMatchMaking001", "RequestLobbyList", 480, (long)pairs, 1) == 0, "001 RequestLobbyList(game id, pairs, count) returns void");
            Wait(); qb = Calls().First(x => x.Path == "api/lobbies/query").Body;
            Check(qb.Contains("\"KeyToMatch\":\"gk\",\"ValueToMatch\":\"gv\",\"ComparisonType\":0"), "001: the pairs become Equal string filters: " + qb);
            Drain(false);

            // data, member limit, owner, game server, chat, invite
            Check(CU(v, "SetLobbyData", (long)lobbyId, (long)Str("k1"), (long)Str("v1")) == 1, "SetLobbyData");
            Wait();
            Check(Text(C(v, false, "GetLobbyData", (long)lobbyId, (long)Str("k1")) is var pp && pp != 0 ? (IntPtr)pp : IntPtr.Zero) == "v1", "GetLobbyData");
            lock (calls) calls.Clear();
            Check(CU(v, "DeleteLobbyData", (long)lobbyId, (long)Str("k1")) == 1, "DeleteLobbyData returns true");
            Wait();
            Check(Calls().Any(x => x.Method == "POST" && x.Path == "api/lobbies/" + lobbyId + "/data/delete" && x.Body.Contains("k1")) && Text((IntPtr)CU(v, "GetLobbyData", (long)lobbyId, (long)Str("k1"))) == "", "DeleteLobbyData removes the key locally and POSTs api/lobbies/{id}/data/delete");
            lock (calls) calls.Clear();
            Check(CU(v, "SetLobbyMemberLimit", (long)lobbyId, 8) == 1, "SetLobbyMemberLimit");
            Wait();
            Check(CU(v, "GetLobbyMemberLimit", (long)lobbyId) == 8 && Calls().Any(x => x.Method == "PUT" && x.Path.EndsWith("/settings") && x.Body.Contains("\"MaxMembers\":8")), "member limit: cache and PUT settings");
            Check(CU(v, "SetLobbyOwner", (long)lobbyId, 76561198000000900L) == 1, "SetLobbyOwner");
            Wait();
            var ob = Buf(8);
            C(v, false, "GetLobbyOwner", (long)ob, (long)lobbyId);
            Check((ulong)Marshal.ReadInt64(ob) == 76561198000000900UL && Calls().Any(x => x.Body.Contains("\"OwnerSteamId\":76561198000000900")), "owner: cache and PUT settings");
            CU(v, "SetLobbyGameServer", (long)lobbyId, 0x0A000005, 27015, 76561198000000901L); Wait();
            var gip = Buf(4); var gport = Buf(2); var gid = Buf(8);
            Check(CU(v, "GetLobbyGameServer", (long)lobbyId, (long)gip, (long)gport, (long)gid) == 1 && Marshal.ReadInt32(gip) == 0x0A000005 && Marshal.ReadInt16(gport) == 27015 && Marshal.ReadInt64(gid) == 76561198000000901L, "GetLobbyGameServer writes ip, port and id");
            lock (calls) calls.Clear();
            Check(CU(v, "InviteUserToLobby", (long)lobbyId, 76561198000000902L) == 1, "InviteUserToLobby"); Wait();
            Check(Calls().Any(x => x.Method == "POST" && x.Path == "api/lobbies/" + lobbyId + "/invites" && x.Body.Contains("76561198000000902")), "InviteUserToLobby POSTs api/lobbies/{id}/invites");
            Check(CU(v, "InviteUserToLobby", 0, 5) == 0, "InviteUserToLobby of lobby 0 = false");
            lock (calls) calls.Clear();
            var msg = Bytes(11, 12, 13, 14, 15);
            Check(CU(v, "SendLobbyChatMsg", (long)lobbyId, (long)msg, 5) == 1 && CU(v, "SendLobbyChatMsg", (long)lobbyId, 0, 0) == 0, "SendLobbyChatMsg (an empty message = false)"); Wait();
            Check(Calls().Any(x => x.Method == "POST" && x.Path == "api/lobbies/" + lobbyId + "/chat" && x.Body.Contains(Convert.ToBase64String(new byte[] { 11, 12, 13, 14, 15 }))), "SendLobbyChatMsg POSTs api/lobbies/{id}/chat");
            Check(Drain(false).Count(x => x.Id == 507) == 0, "no local echo of a chat message");
            Drain(false);
            Lobbies.OnEvent("lobby_chat", new Dictionary<string, object> { ["Type"] = "lobby_chat", ["LobbyId"] = lobbyId, ["SteamId"] = 76561198000000903UL, ["PayloadBase64"] = Convert.ToBase64String(new byte[] { 11, 12, 13, 14, 15 }) });
            var cq = Drain(false);
            Check(cq.Count(x => x.Id == 507 && x.Data.Length == 24 && BitConverter.ToUInt64(x.Data, 0) == lobbyId && BitConverter.ToUInt64(x.Data, 8) == 76561198000000903UL && x.Data[16] == 1 && BitConverter.ToUInt32(x.Data, 20) == 0) == 1, "lobby_chat -> LobbyChatMsg_t (507, 24 bytes, chat id 0)");
            foreach (var spec in new[] { "SteamMatchMaking001", "SteamMatchMaking009" })
            {
                var cu = Buf(8); var cbuf = Buf(16); var ct = Buf(4);
                Check(CU(spec, "GetLobbyChatEntry", (long)lobbyId, 0, (long)cu, (long)cbuf, 16, (long)ct) == 5 && Read(cbuf, 5).SequenceEqual(new byte[] { 11, 12, 13, 14, 15 }) && (ulong)Marshal.ReadInt64(cu) == 76561198000000903UL && Marshal.ReadInt32(ct) == 1, spec + ".GetLobbyChatEntry returns the bytes, the sender and the entry type");
                Check(CU(spec, "GetLobbyChatEntry", (long)lobbyId, 7, (long)cu, (long)cbuf, 16, (long)ct) == 0 && Marshal.ReadInt64(cu) == 0, spec + ".GetLobbyChatEntry of an unknown id = 0");
            }
            OverlayHost.OnInvite("lobby_invite", new Dictionary<string, object> { ["Type"] = "lobby_invite", ["LobbyId"] = lobbyId, ["SteamId"] = 76561198000000904UL, ["AppId"] = 480 });
            var iq = Drain(false);
            Check(iq.Count(x => x.Id == 503 && x.Data.Length == 24 && BitConverter.ToUInt64(x.Data, 0) == 76561198000000904UL && BitConverter.ToUInt64(x.Data, 8) == lobbyId && BitConverter.ToUInt64(x.Data, 16) == (480UL | (1UL << 24))) == 1, "lobby_invite -> LobbyInvite_t (503: inviter, lobby, game id)");
            Check(CU("SteamMatchMaking001", "SetLobbyMemberData_OLD", (long)lobbyId, (long)Str("a"), (long)Str("b")) == 1, "001 SetLobbyMemberData_OLD answers true");
            Wait(); Drain(false);
            Check(CU("SteamMatchMaking003", "RequestFriendsLobbies") == 0 && CU("SteamMatchMaking003", "SetLobbyVoiceEnabled", (long)lobbyId, 1) == 0, "RequestFriendsLobbies = false, SetLobbyVoiceEnabled is a no-op (default)");
            Check(CalliF(Fn("SteamMatchMaking005", "GetLobbyDistance"), (long)Obj("SteamMatchMaking005", false).Ptr, (long)lobbyId) == 0.0f, "GetLobbyDistance returns 0.0f in xmm0");

            // favorites: with and without the query port
            var f = Buf(40);
            Check(CU("SteamMatchMaking002", "AddFavoriteGame", 480, 0x0A000001, 27015, 27016, 1, 1234) == 1 && CU("SteamMatchMaking002", "GetFavoriteGameCount") == 1, "AddFavoriteGame (with query port)");
            Check(CU("SteamMatchMaking002", "GetFavoriteGame", 0, (long)f, (long)(f + 4), (long)(f + 8), (long)(f + 10), (long)(f + 12), (long)(f + 16)) == 1 && Marshal.ReadInt32(f, 0) == 480 && Marshal.ReadInt32(f, 4) == 0x0A000001 && Marshal.ReadInt16(f, 8) == 27015 && Marshal.ReadInt16(f, 10) == 27016 && Marshal.ReadInt32(f, 12) == 1 && Marshal.ReadInt32(f, 16) == 1234, "GetFavoriteGame (with query port)");
            Check(CU("SteamMatchMaking002", "GetFavoriteGame", 3, (long)f, (long)(f + 4), (long)(f + 8), (long)(f + 10), (long)(f + 12), (long)(f + 16)) == 0, "GetFavoriteGame of a missing index = false");
            for (var i = 0; i < 40; i++) Marshal.WriteByte(f, i, 0);
            Check(CU("SteamMatchMaking001", "GetFavoriteGame", 0, (long)f, (long)(f + 4), (long)(f + 8), (long)(f + 12), (long)(f + 16)) == 1 && Marshal.ReadInt32(f, 0) == 480 && Marshal.ReadInt16(f, 8) == 27015 && Marshal.ReadInt32(f, 12) == 1 && Marshal.ReadInt32(f, 16) == 1234, "001 GetFavoriteGame (no query port)");
            Check(CU("SteamMatchMaking001", "AddFavoriteGame", 481, 0x0A000002, 27020, 2, 99) == 1 && CU("SteamMatchMaking001", "GetFavoriteGameCount") == 2, "001 AddFavoriteGame");
            Check(CU("SteamMatchMaking002", "RemoveFavoriteGame", 480, 0x0A000001, 27015, 27016, 1) == 1 && CU("SteamMatchMaking001", "RemoveFavoriteGame", 481, 0x0A000002, 27020, 2) == 1 && CU("SteamMatchMaking009", "GetFavoriteGameCount") == 0, "RemoveFavoriteGame (both shapes)");
        }
        finally { Lobbies.Transport = saved; Drain(false); }
    }

    // ---------------------------------------------------------------- ISteamMatchmakingServers 002 / 003 (requests, refresh, queries)

    private static readonly List<string> Log = new List<string>();

    private static IntPtr Resp(int kind)   // 0 list, 1 players, 2 rules
    {
        var vt = Marshal.AllocHGlobal(24); var obj = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(obj, vt);
        var d = new List<Delegate>();
        if (kind == 0)
        {
            d.Add(new SteamMatchmakingServers.V3((self, h, i) => Log.Add("responded:" + i)));
            d.Add(new SteamMatchmakingServers.V3((self, h, i) => Log.Add("failed:" + i)));
            d.Add(new SteamMatchmakingServers.V3((self, h, i) => Log.Add("complete:" + i)));
        }
        else if (kind == 1)
        {
            d.Add(new SteamMatchmakingServers.VPlayer((self, name, score, secs) => Log.Add("player:" + Text(name) + ":" + score + ":" + secs.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            d.Add(new SteamMatchmakingServers.V1(self => Log.Add("players-failed")));
            d.Add(new SteamMatchmakingServers.V1(self => Log.Add("players-complete")));
        }
        else
        {
            d.Add(new SteamMatchmakingServers.V3p((self, k, v) => Log.Add("rule:" + Text(k) + "=" + Text(v))));
            d.Add(new SteamMatchmakingServers.V1(self => Log.Add("rules-failed")));
            d.Add(new SteamMatchmakingServers.V1(self => Log.Add("rules-complete")));
        }
        for (var i = 0; i < 3; i++) { Keep.Add(d[i]); Marshal.WriteIntPtr(vt, i * 8, Marshal.GetFunctionPointerForDelegate(d[i])); }
        return obj;
    }

    private static void PumpUntil(Func<bool> done)
    {
        var end = Environment.TickCount + 3000;
        while (!done() && Environment.TickCount < end) { if (GamePump.HasWork) GamePump.Run(); Thread.Sleep(5); }
    }

    private static Dictionary<string, object> Srv2(ulong id, string name, int players, uint ip, int port, bool spectator = false)
    {
        var d = new Dictionary<string, object>
        {
            ["SteamId"] = id, ["AppId"] = 480, ["IP"] = ip, ["Port"] = port, ["QueryPort"] = port + 1, ["ModDir"] = "spacewar", ["MapName"] = "m", ["Description"] = "d", ["ServerName"] = name,
            ["MaxPlayers"] = 8, ["BotPlayers"] = 0, ["VersionString"] = "1.0.0.0", ["GameTags"] = "", ["Secure"] = 0, ["LoggedOn"] = true, ["AdvertiseActive"] = true,
            ["KeyValues"] = new Dictionary<string, object> { ["zeta"] = "z", ["alpha"] = "a" },
            ["Players"] = Enumerable.Range(0, players).Select(i => (object)new Dictionary<string, object> { ["SteamId"] = (ulong)(200 - i), ["Name"] = "p" + i, ["Score"] = 10 * i, ["TimePlayedSeconds"] = 1.5 * (i + 1) }).ToList(),
        };
        if (spectator) d["SpectatorPort"] = 27040;
        return d;
    }

    private static void Mms2()
    {
        var gsA = (1UL << 56) | (3UL << 52) | (1UL << 32) | 0x2111UL; var ipA = (10u << 24) | 9;
        var servers = new List<object> { Srv2(gsA, "Alpha", 2, ipA, 27015), Srv2(gsA + 1, "Spec", 0, ipA, 27020, true) };
        SteamMatchmakingServers.Source = app => servers.ToList();
        foreach (var v in new[] { "SteamMatchMakingServers002", "SteamMatchMakingServers003" })
        {
            Log.Clear();
            var resp = Resp(0);
            // the four list kinds that were default slots: friends, favorites, history answer the full list; spectator only servers with a spectator port
            foreach (var (name, want) in new[] { ("RequestFriendsServerList", 2), ("RequestFavoritesServerList", 2), ("RequestHistoryServerList", 2), ("RequestSpectatorServerList", 1) })
            {
                Log.Clear();
                var h = CU(v, name, 480, 0, 0, (long)resp);
                PumpUntil(() => Log.Count >= want + 1);
                Check(h != 0 && Log.Count == want + 1 && Log.Last() == "complete:0", v + "." + name + ": " + want + " servers then RefreshComplete: " + string.Join(",", Log));
                Check(CU(v, "GetServerCount", h) == want, v + ".GetServerCount after " + name);
                CU(v, "ReleaseRequest", h);
            }
            // refresh / cancel / is refreshing / refresh one server
            Log.Clear();
            var hr = CU(v, "RequestInternetServerList", 480, 0, 0, (long)resp);
            PumpUntil(() => Log.Count >= 3);
            Check(CU(v, "IsRefreshing", hr) == 0 && CU(v, "GetServerCount", hr) == 2, v + ": a finished list is not refreshing, count 2");
            Log.Clear();
            // the fetch runs on a pool thread: hold the server list back until IsRefreshing was read, or a fast fetch finishes first and the answer is a (correct) 0
            var hold = new ManualResetEventSlim(false);
            SteamMatchmakingServers.Source = app => { hold.Wait(5000); return servers.ToList(); };
            CU(v, "RefreshQuery", hr);
            Check(CU(v, "IsRefreshing", hr) == 1, v + ": IsRefreshing right after RefreshQuery");
            hold.Set(); SteamMatchmakingServers.Source = app => servers.ToList();
            PumpUntil(() => Log.Count >= 3);
            Check(Log.Count == 3 && Log.Last() == "complete:0" && CU(v, "IsRefreshing", hr) == 0, v + ": RefreshQuery answers the list again: " + string.Join(",", Log));
            Log.Clear();
            CU(v, "RefreshServer", hr, 0);
            PumpUntil(() => Log.Count >= 1);
            Check(Log.SequenceEqual(new[] { "responded:0" }), v + ": RefreshServer re-answers one server: " + string.Join(",", Log));
            servers.RemoveAt(0); Log.Clear();
            CU(v, "RefreshServer", hr, 0);
            PumpUntil(() => Log.Count >= 1);
            Check(Log.SequenceEqual(new[] { "failed:0" }), v + ": RefreshServer of a vanished server -> ServerFailedToRespond: " + string.Join(",", Log));
            servers.Insert(0, Srv2(gsA, "Alpha", 2, ipA, 27015));
            Log.Clear();
            CU(v, "RefreshQuery", hr); CU(v, "CancelQuery", hr);
            Check(CU(v, "IsRefreshing", hr) == 0, v + ": CancelQuery stops the refresh");
            Thread.Sleep(150); GamePump.Run();
            Check(Log.Count == 0, v + ": a cancelled refresh calls nothing back: " + string.Join(",", Log));
            CU(v, "ReleaseRequest", hr);

            // players and rules through the response vtables
            Log.Clear();
            var q = CU(v, "PlayerDetails", ipA, 27015, (long)Resp(1));
            PumpUntil(() => Log.Count >= 3);
            Check(q > 0 && Log.SequenceEqual(new[] { "player:p1:10:3", "player:p0:0:1.5", "players-complete" }), v + ": PlayerDetails: players by SteamID, name, score, float seconds, then complete: " + string.Join(",", Log));
            Log.Clear();
            CU(v, "PlayerDetails", ipA, 1, (long)Resp(1));
            PumpUntil(() => Log.Count >= 1);
            Check(Log.SequenceEqual(new[] { "players-failed" }), v + ": PlayerDetails of an unknown address -> PlayersFailedToRespond");
            Log.Clear();
            CU(v, "ServerRules", ipA, 27016, (long)Resp(2));
            PumpUntil(() => Log.Contains("rules-complete"));
            Check(Log.First() == "rule:alpha=a" && Log.Contains("rule:appid=480") && Log.Contains("rule:zeta=z") && Log.Contains("rule:players=2") && Log.Last() == "rules-complete" && Log.Take(Log.Count - 1).SequenceEqual(Log.Take(Log.Count - 1).OrderBy(x => x.Substring(5, x.IndexOf('=') - 5), StringComparer.OrdinalIgnoreCase)), v + ": ServerRules sorted by rule then complete: " + string.Join(",", Log));
            Log.Clear();
            var cq = CU(v, "ServerRules", ipA, 27015, (long)Resp(2));
            CU(v, "CancelServerQuery", cq);
            Thread.Sleep(150); GamePump.Run();
            Check(Log.Count == 0, v + ": a cancelled server query calls nothing back");
            Check(Obj(v, true).Slots.All(s => s == null || s.Impl == null), v + ": the game-server object has no overrides (client interface)");
        }
        SteamMatchmakingServers.Source = Srv.ListGameServers;
    }

    // ---------------------------------------------------------------- game search, parties, master server updater

    private static void Tier2()
    {
        var gsr = "SteamMatchGameSearch001";
        foreach (var row in SpecStore.Load(gsr, out _)!)
            Check(CU(gsr, row.Name, 1, 2, 3) == 7, gsr + "." + row.Name + " = Failed_Offline (7)");
        var ps = "SteamParties002";
        var owner = Buf(8); Marshal.WriteInt64(owner, 0x1234);
        Check(CU(ps, "GetBeaconDetails", 1, (long)owner, 0, 0, 0) == 0 && Marshal.ReadInt64(owner) == 0, ps + ".GetBeaconDetails clears the owner and returns false");
        var cnt = Buf(4); Marshal.WriteInt32(cnt, 9);
        Check(CU(ps, "GetNumAvailableBeaconLocations", (long)cnt) == 0 && Marshal.ReadInt32(cnt) == 0, ps + ".GetNumAvailableBeaconLocations writes 0 and returns false");
        Check(CU(ps, "GetNumActiveBeacons") == 0 && CU(ps, "JoinParty", 1) == 0, ps + ": the other calls keep their default answers");
        var mu = "SteamMasterServerUpdater001";
        Check(CU(mu, "SetActive", 1) == 0 && CU(mu, "GetNumMasterServers") == 0 && CU(mu, "HandleIncomingPacket", 0, 0, 0, 0) == 0 && CU(mu, "WasRestartRequested") == 0, mu + ": every call answers 0/false (the default)");
    }
}
