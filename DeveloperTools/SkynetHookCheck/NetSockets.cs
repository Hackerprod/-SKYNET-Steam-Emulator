using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// `netsockets`: drives ISteamNetworkingSockets013 through the native vtable of the hook (the way the game calls it), without a game and without a server.
/// A) loopback: client and game-server objects of one process (Spacewar "Start New Server"): listen / connect / accept / 1000 messages both ways / poll group / info / close
///    (no local failure callback, the peer sees ClosedByPeer with the reason) / listen socket close / no listener.
/// B) relay with a fake server: the frames the engine would post (captured through Net.Transmit) and the p2p_packet events fed to Net.OnFrame, for an outgoing
///    connection to a game server elsewhere, an incoming one on a game-server listener, a reject, and a relay failure.
/// </summary>
internal static class NetSockets
{
    private delegate long Native(IntPtr fn, long a, long b, long c, long d, long e, long f, long g, long h);

    /// <summary>A real unmanaged call (calli) of a native function pointer with eight integer arguments: the same path the game takes into the hook's vtable.</summary>
    private static readonly Native Calli = MakeCalli();

    private static Native MakeCalli()
    {
        var args = new[] { typeof(IntPtr), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) };
        var dm = new System.Reflection.Emit.DynamicMethod("calli", typeof(long), args, typeof(NetSockets).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 1; i < 9; i++) il.Emit(System.Reflection.Emit.OpCodes.Ldarg, i);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, typeof(long), new[] { typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) });
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Native)dm.CreateDelegate(typeof(Native));
    }

    private static int _bad;
    private static void Check(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("netsockets FAIL: " + what); } }

    private static long Call(IntPtr obj, int slot, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0)
    {
        var fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * 8);
        return Calli(fn, (long)obj, a, b, c, d, e, 0, 0);
    }

    // vtable slots of ISteamNetworkingSockets013
    private const int Listen = 2, ConnectP2P = 3, Accept = 4, CloseConn = 5, CloseListen = 6, SendMsg = 11, RecvConn = 14, GetInfo = 15, CreateGroup = 24, DestroyGroup = 25, SetGroup = 26, RecvGroup = 27;

    private sealed class Cb { public uint Conn; public int Old, State, Reason, Listen; public string Debug = ""; public ulong Remote; }

    private static List<Cb> Drain(bool gs)
    {
        var l = new List<Cb>();
        while (Hub.TryDequeue(gs, out var p))
        {
            if (p.Id != 1221) continue;
            Check(p.Data.Length == 712, "callback 1221 is " + p.Data.Length + " bytes, expected 712");
            l.Add(new Cb
            {
                Conn = BitConverter.ToUInt32(p.Data, 0), Old = BitConverter.ToInt32(p.Data, 704), State = BitConverter.ToInt32(p.Data, 8 + 176), Reason = BitConverter.ToInt32(p.Data, 8 + 180),
                Listen = BitConverter.ToInt32(p.Data, 8 + 144), Debug = Encoding.UTF8.GetString(p.Data, 8 + 184, 128).TrimEnd('\0'), Remote = BitConverter.ToUInt64(p.Data, 8 + 8),
            });
        }
        return l;
    }

    private static IntPtr Ident(ulong id)
    {
        var p = Marshal.AllocHGlobal(136);
        for (var i = 0; i < 136; i += 8) Marshal.WriteInt64(p, i, 0);
        Marshal.WriteInt32(p, 0, 16); Marshal.WriteInt32(p, 4, 8); Marshal.WriteInt64(p, 8, (long)id);
        return p;
    }

    private static IntPtr Bytes(byte[] b) { var p = Marshal.AllocHGlobal(Math.Max(1, b.Length)); Marshal.Copy(b, 0, p, b.Length); return p; }

    /// <summary>Reads and releases (through m_pfnRelease, like the game) up to max messages; returns their payloads and numbers.</summary>
    private static List<(byte[] Data, long No, ulong Peer, uint Conn)> Recv(IntPtr obj, int slot, uint handle, int max)
    {
        var arr = Marshal.AllocHGlobal(8 * max);
        var n = (int)Call(obj, slot, handle, (long)arr, max);
        var l = new List<(byte[], long, ulong, uint)>();
        for (var i = 0; i < n; i++)
        {
            var m = Marshal.ReadIntPtr(arr, i * 8);
            var size = Marshal.ReadInt32(m, 8); var data = new byte[size];
            Check(Marshal.ReadIntPtr(m, 0) == m + 216, "m_pData points right behind the 216-byte struct");
            Marshal.Copy(Marshal.ReadIntPtr(m, 0), data, 0, size);
            l.Add((data, Marshal.ReadInt64(m, 168), (ulong)Marshal.ReadInt64(m, 16 + 8), (uint)Marshal.ReadInt32(m, 12)));
            Check(Marshal.ReadInt32(m, 16) == 16 && Marshal.ReadInt32(m, 196) >= 0, "message identity type");
            Calli(Marshal.ReadIntPtr(m, 184), (long)m, 0, 0, 0, 0, 0, 0, 0);
        }
        Marshal.FreeHGlobal(arr);
        return l;
    }

    private static Dictionary<string, object> Ev(string transport, ulong from, ulong target, uint src, uint tgt, byte[]? payload = null, int vport = 0) => new Dictionary<string, object>
    {
        ["Type"] = "p2p_packet", ["Transport"] = transport, ["TransportVersion"] = 1, ["RemoteSteamId"] = from, ["TargetSteamId"] = target, ["SourceConnectionId"] = (long)src,
        ["TargetConnectionId"] = (long)tgt, ["VirtualPort"] = vport, ["PayloadBase64"] = Convert.ToBase64String(payload ?? new byte[0]), ["Channel"] = 0,
    };

    private static byte[] Reason(int r, string dbg) { var t = Encoding.UTF8.GetBytes(dbg); var b = new byte[4 + t.Length]; BitConverter.GetBytes(r).CopyTo(b, 0); t.CopyTo(b, 4); return b; }

    private static ulong Self() => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;

    public static int Run()
    {
        _bad = 0;
        var gsO = Factory.Get("SteamNetworkingSockets013", true); var usO = Factory.Get("SteamNetworkingSockets013", false);
        Check(gsO != IntPtr.Zero && usO != IntPtr.Zero, "SteamNetworkingSockets013 objects");
        var util = Factory.ByPtr(Factory.Get("SteamNetworkingUtils004", false));
        Check(util != null && util.Slots[7].Impl != null, "SteamNetworkingUtils004: CheckPingDataUpToDate is overridden");
        Check(Call(Factory.Get("SteamNetworkingUtils004", false), 7) == 1, "CheckPingDataUpToDate = true");
        var ser = Factory.ByPtr(Factory.Get("SteamNetworkingSocketsSerialized005", false));
        Check(ser != null && ser.Slots.Where(s => s != null && s.Impl != null).Select(s => s.Row.Name).OrderBy(x => x).SequenceEqual(new[] { "BAllowDirectConnectToPeer", "BeginAsyncRequestFakeIP", "GetCertAsync", "PostConnectionStateMsg" }), "SteamNetworkingSocketsSerialized005 binds GetCertAsync, PostConnectionStateMsg, BAllowDirectConnectToPeer, BeginAsyncRequestFakeIP");
        Drain(false); Drain(true);
        Loopback(gsO, usO);
        Relay(gsO, usO);
        Console.WriteLine("netsockets: loopback + relay state machine, " + _bad + " problems");
        return _bad == 0 ? 0 : 1;
    }

    private static void Loopback(IntPtr gsO, IntPtr usO)
    {
        var gsId = Gs.SteamId;
        var ls = (uint)Call(gsO, Listen, 0, 0, 0);
        Check(ls != 0, "CreateListenSocketP2P");
        Check(Call(gsO, Listen, 0, 0, 0) == 0, "a second listen socket on the same (side, vport) is refused");
        Check(Call(usO, Listen, 0, 0, 0) != 0, "the client side has its own vport 0 namespace");
        var poll = (uint)Call(gsO, CreateGroup);
        Check(poll != 0, "CreatePollGroup");

        var c = (uint)Call(usO, ConnectP2P, (long)Ident(gsId), 0, 0, 0);
        Check(c != 0, "ConnectP2P to the game server of this process");
        var cc = Drain(false); var sc = Drain(true);
        Check(cc.Count == 1 && cc[0].Conn == c && cc[0].Old == Net.None && cc[0].State == Net.Connecting && cc[0].Listen == 0 && cc[0].Remote == gsId, "client: None->Connecting, remote = game server id");
        Check(sc.Count == 1 && sc[0].Old == Net.None && sc[0].State == Net.Connecting && sc[0].Listen == (int)ls, "game server: None->Connecting on its listen socket");
        var s = sc.Count == 1 ? sc[0].Conn : 0;

        Check(Call(gsO, Accept, 999999) == 8, "AcceptConnection of an unknown handle = InvalidParam");
        Check(Call(gsO, Accept, s) == 1, "AcceptConnection = OK");
        Check(Call(gsO, Accept, s) == 11, "AcceptConnection twice = InvalidState");
        cc = Drain(false); sc = Drain(true);
        Check(cc.Count == 1 && cc[0].Old == Net.Connecting && cc[0].State == Net.Connected, "client: Connecting->Connected");
        Check(sc.Count == 1 && sc[0].Old == Net.Connecting && sc[0].State == Net.Connected, "game server: Connecting->Connected");
        Check(Call(gsO, SetGroup, s, poll) == 1 && Call(gsO, SetGroup, 424242, poll) == 0 && Call(gsO, SetGroup, s, 424242) == 0, "SetConnectionPollGroup");

        var info = Marshal.AllocHGlobal(696);
        Check(Call(usO, GetInfo, c, (long)info) == 1 && Marshal.ReadInt32(info, 176) == Net.Connected && (ulong)Marshal.ReadInt64(info, 8) == gsId && Marshal.ReadInt32(info, 144) == 0, "GetConnectionInfo (client): Connected, remote = game server");
        Check(Call(gsO, GetInfo, s, (long)info) == 1 && Marshal.ReadInt32(info, 144) == (int)ls, "GetConnectionInfo (game server): listen socket set");
        Check(Call(usO, GetInfo, 31337, (long)info) == 0, "GetConnectionInfo of an unknown handle = false");

        // client -> server over the poll group: reliable and unreliable, 1000 messages, in order
        var no = Marshal.AllocHGlobal(8);
        for (var i = 0; i < 1000; i++)
        {
            var b = new byte[1 + i % 50]; for (var k = 0; k < b.Length; k++) b[k] = (byte)(i + k);
            var p = Bytes(b);
            if (Call(usO, SendMsg, c, (long)p, b.Length, (i & 1) == 0 ? 8 : 0, (long)no) != 1 || Marshal.ReadInt64(no) != i + 1) { Check(false, "SendMessageToConnection #" + i); break; }
            Marshal.FreeHGlobal(p);
        }
        var got = new List<(byte[] Data, long No, ulong Peer, uint Conn)>();
        for (var guard = 0; guard < 20 && got.Count < 1000; guard++) got.AddRange(Recv(gsO, RecvGroup, poll, 128));
        Check(got.Count == 1000, "poll group delivered " + got.Count + " of 1000");
        var ordered = true;
        for (var i = 0; i < got.Count; i++) if (got[i].No != i + 1 || got[i].Data.Length != 1 + i % 50 || got[i].Data[0] != (byte)i || got[i].Peer != Self() || got[i].Conn != s) ordered = false;
        Check(ordered, "messages in order with number, payload, peer identity and connection");
        Check(Recv(gsO, RecvGroup, poll, 8).Count == 0, "poll group empty afterwards");
        Check(Call(gsO, RecvGroup, 777, (long)no, 1) == -1, "ReceiveMessagesOnPollGroup of an unknown group = -1");

        // server -> client on the connection itself
        var hello = Bytes(new byte[] { 1, 2, 3 });
        Check(Call(gsO, SendMsg, s, (long)hello, 3, 8, 0) == 1, "send on the game-server connection through the game-server object");
        Check(Call(usO, SendMsg, s, (long)hello, 3, 8, 0) == 1, "send on the game-server connection through the client object (handles are global)");
        var back = Recv(usO, RecvConn, c, 32);
        Check(back.Count == 2 && back[0].Data.SequenceEqual(new byte[] { 1, 2, 3 }) && back[0].Peer == gsId, "client received the two messages from the game server");
        Check(Call(usO, RecvConn, 55555, (long)no, 1) == -1, "ReceiveMessagesOnConnection of an unknown handle = -1");
        Check(Call(usO, SendMsg, 55555, (long)hello, 3, 8, 0) == 8, "send to an unknown handle = InvalidParam");
        Check(Call(usO, SendMsg, c, 0, 3, 8, 0) == 8, "send with null data = InvalidParam");
        Check(Call(usO, SendMsg, c, (long)hello, 600000, 8, 0) == 8, "send over 512 KiB = InvalidParam");

        // client closes: the server sees ClosedByPeer + reason, the client no failure
        var dbg = N.Str("bye");
        Check(Call(usO, CloseConn, c, 1234, (long)dbg, 0) == 1, "CloseConnection");
        Check(Call(usO, CloseConn, c, 1234, 0, 0) == 0, "CloseConnection twice = false");
        cc = Drain(false); sc = Drain(true);
        Check(sc.Count == 1 && sc[0].Old == Net.Connected && sc[0].State == Net.ClosedByPeer && sc[0].Reason == 1234 && sc[0].Debug == "bye", "game server: Connected->ClosedByPeer, reason 1234 'bye'");
        Check(cc.Count == 1 && cc[0].State == Net.None && cc.All(x => x.State != Net.ProblemDetectedLocally), "client: only (Connected->None), never ProblemDetectedLocally");
        Check(Call(usO, SendMsg, c, (long)hello, 3, 8, 0) == 8, "the closed handle is gone");
        Check(Call(gsO, SendMsg, s, (long)hello, 3, 8, 0) == 3, "send on a connection closed by the peer = NoConnection");
        Check(Call(gsO, CloseConn, s, 0, 0, 0) == 1, "game server closes its side");
        Drain(true);

        // closing a listen socket closes what it accepted; connecting with no listener is refused
        var c2 = (uint)Call(usO, ConnectP2P, (long)Ident(gsId), 0, 0, 0);
        var s2 = Drain(true).FirstOrDefault()?.Conn ?? 0; Drain(false);
        Check(Call(gsO, Accept, s2) == 1, "second connection accepted");
        Drain(false); Drain(true);
        Check(Call(gsO, CloseListen, ls) == 1 && Call(gsO, CloseListen, ls) == 0, "CloseListenSocket, then false");
        cc = Drain(false);
        Check(cc.Count == 1 && cc[0].Conn == c2 && cc[0].State == Net.ClosedByPeer, "client of a closed listen socket: ClosedByPeer");
        var c3 = (uint)Call(usO, ConnectP2P, (long)Ident(gsId), 0, 0, 0);
        cc = Drain(false);
        Check(cc.Count == 2 && cc[0].State == Net.Connecting && cc[1].State == Net.ClosedByPeer && cc[1].Reason == 5010, "no listen socket: Connecting then ClosedByPeer 5010");
        Call(usO, CloseConn, c2, 0, 0, 0); Call(usO, CloseConn, c3, 0, 0, 0);
        Check(Call(gsO, DestroyGroup, poll) == 1 && Call(gsO, DestroyGroup, poll) == 0, "DestroyPollGroup");
        Check(Call(usO, ConnectP2P, 0, 0, 0, 0) == 0, "ConnectP2P without identity = 0");
        Drain(false); Drain(true);
    }

    private static void Relay(IntPtr gsO, IntPtr usO)
    {
        var sent = new List<Dictionary<string, object>>();
        var accept = true;
        Net.Transmit = batch => { lock (sent) { if (!accept) return false; sent.AddRange(batch); } return true; };
        List<Dictionary<string, object>> Take() { Check(Net.Drained(3000), "relay frames drained"); lock (sent) { var l = sent.ToList(); sent.Clear(); return l; } }
        var remoteGs = (1UL << 56) | (3UL << 52) | (1UL << 32) | 0x7777UL;

        // outgoing: client -> a game server elsewhere
        var c = (uint)Call(usO, ConnectP2P, (long)Ident(remoteGs), 0, 0, 0);
        var f = Take(); var cb = Drain(false);
        Check(cb.Count == 1 && cb[0].State == Net.Connecting, "relay: client None->Connecting");
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_open" && (ulong)f[0]["RemoteSteamId"] == remoteGs && (uint)f[0]["SourceConnectionId"] == c && (uint)f[0]["TargetConnectionId"] == 0 && !f[0].ContainsKey("LocalSteamId"), "relay: open frame addressed to the game server id, no identity override");
        var hello = Bytes(new byte[] { 9, 8, 7 });
        Check(Call(usO, SendMsg, c, (long)hello, 3, 8, 0) == 1, "relay: send while Connecting is queued");
        f = Take();
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_data" && Convert.FromBase64String((string)f[0]["BufferBase64"]).Length == 12 + 3, "relay: data frame = 12-byte header + payload");
        Net.OnFrame(Ev("sockets_accept", remoteGs, 0, 4242, c));
        cb = Drain(false);
        Check(cb.Count == 1 && cb[0].State == Net.Connected && cb[0].Remote == remoteGs, "relay: accept frame -> Connected");
        var hdr = new byte[12 + 2]; hdr[1] = 8; BitConverter.GetBytes(7L).CopyTo(hdr, 4); hdr[12] = 5; hdr[13] = 6;
        Net.OnFrame(Ev("sockets_data", remoteGs, 0, 4242, c, hdr));
        var rx = Recv(usO, RecvConn, c, 8);
        Check(rx.Count == 1 && rx[0].No == 7 && rx[0].Data.SequenceEqual(new byte[] { 5, 6 }) && rx[0].Peer == remoteGs, "relay: data frame -> message");
        Net.OnFrame(Ev("sockets_close", remoteGs, 0, 4242, c, Reason(1005, "server exiting")));
        cb = Drain(false);
        Check(cb.Count == 1 && cb[0].State == Net.ClosedByPeer && cb[0].Reason == 1005 && cb[0].Debug == "server exiting", "relay: close frame -> ClosedByPeer with the reason and text");
        Check(Call(usO, CloseConn, c, 0, 0, 0) == 1, "relay: close after ClosedByPeer"); Drain(false);
        Check(Take().Count == 0, "relay: nothing is sent when the peer already closed");

        // incoming: a remote client -> the game server of this process
        var gsId = Gs.SteamId; var remoteUser = 76561198000000001UL;
        var ls = (uint)Call(gsO, Listen, 0, 0, 0);
        Check(ls != 0, "relay: game-server listen socket");
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 555, 0));
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 555, 0));   // a repeated open is ignored
        var sc = Drain(true);
        Check(sc.Count == 1 && sc[0].Old == Net.None && sc[0].State == Net.Connecting && sc[0].Listen == (int)ls && sc[0].Remote == remoteUser, "relay: open -> game server None->Connecting (once)");
        var s = sc.Count == 1 ? sc[0].Conn : 0;
        Check(Call(gsO, Accept, s) == 1, "relay: accept");
        f = Take(); Drain(true);
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_accept" && (ulong)f[0]["RemoteSteamId"] == remoteUser && (ulong)f[0]["LocalSteamId"] == gsId && (uint)f[0]["SourceConnectionId"] == s && (uint)f[0]["TargetConnectionId"] == 555, "relay: accept frame speaks as the game server to the remote user");
        var poll = (uint)Call(gsO, CreateGroup); Call(gsO, SetGroup, s, poll);
        Net.OnFrame(Ev("sockets_data", remoteUser, gsId, 555, s, new byte[] { 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 42 }));
        rx = Recv(gsO, RecvGroup, poll, 8);
        Check(rx.Count == 1 && rx[0].Data.SequenceEqual(new byte[] { 42 }) && rx[0].Peer == remoteUser && rx[0].No == 1, "relay: data from the remote user on the poll group");
        Net.OnFrame(Ev("sockets_data", remoteUser, gsId, 555, 0, new byte[] { 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 43 }));   // addressed by (user, source) as the peer does before it knows our id
        Check(Recv(gsO, RecvGroup, poll, 8).Count == 1, "relay: data found by (remote, source connection)");
        Call(gsO, SendMsg, s, (long)hello, 3, 0, 0);
        f = Take();
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_data" && (ulong)f[0]["LocalSteamId"] == gsId && (uint)f[0]["TargetConnectionId"] == 555, "relay: data to the remote user speaks as the game server");
        Check(Call(gsO, CloseConn, s, 1001, (long)N.Str("kicked"), 0) == 1, "relay: close");
        f = Take(); Drain(true);
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_close" && Reason(1001, "kicked").SequenceEqual(Convert.FromBase64String((string)f[0]["BufferBase64"])), "relay: close frame carries reason and text");
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 556, 0));
        sc = Drain(true); var s2 = sc.Count == 1 ? sc[0].Conn : 0;
        Check(Call(gsO, CloseConn, s2, 1002, 0, 0) == 1, "relay: closing a connection never accepted");
        f = Take(); Drain(true);
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_reject" && (uint)f[0]["TargetConnectionId"] == 556, "relay: an unaccepted connection is answered with a reject frame");
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 557, 0, null, 9));   // no listen socket on vport 9
        f = Take();
        Check(f.Count == 1 && (string)f[0]["Transport"] == "sockets_reject" && (uint)f[0]["TargetConnectionId"] == 557 && BitConverter.ToInt32(Convert.FromBase64String((string)f[0]["BufferBase64"]), 0) == 5010, "relay: open without a listen socket is rejected (5010)");
        Check(Drain(true).Count == 0, "relay: ... and posts nothing");
        Call(gsO, CloseListen, ls); Drain(true);

        // a peer that closes right after sending: its pending messages are still delivered on the poll group, once
        ls = (uint)Call(gsO, Listen, 0, 0, 0);
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 600, 0));
        sc = Drain(true); var s3 = sc.Count == 1 ? sc[0].Conn : 0;
        Call(gsO, Accept, s3); Take(); Drain(true);
        var poll3 = (uint)Call(gsO, CreateGroup); Call(gsO, SetGroup, s3, poll3);
        Net.OnFrame(Ev("sockets_data", remoteUser, gsId, 600, s3, new byte[] { 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 77 }));
        Net.OnFrame(Ev("sockets_close", remoteUser, gsId, 600, s3, Reason(1000, "bye")));
        sc = Drain(true);
        Check(sc.Count == 1 && sc[0].State == Net.ClosedByPeer, "relay: peer close -> ClosedByPeer");
        rx = Recv(gsO, RecvGroup, poll3, 8);
        Check(rx.Count == 1 && rx[0].Data.SequenceEqual(new byte[] { 77 }), "relay: the poll group still delivers the message of a connection the peer closed");
        Check(Recv(gsO, RecvGroup, poll3, 8).Count == 0, "relay: ... exactly once");
        Call(gsO, CloseConn, s3, 0, 0, 0); Drain(true); Take();

        // a game that never polls: the inbox is bounded (unreliable messages past the cap are dropped)
        Net.OnFrame(Ev("sockets_open", remoteUser, gsId, 601, 0));
        sc = Drain(true); var s4 = sc.Count == 1 ? sc[0].Conn : 0;
        Call(gsO, Accept, s4); Take(); Drain(true);
        for (var i = 0; i < 5000; i++) Net.OnFrame(Ev("sockets_data", remoteUser, gsId, 601, s4, new byte[] { 0, 0, 0, 0, (byte)i, (byte)(i >> 8), 0, 0, 0, 0, 0, 0, 1 }));
        var total = 0; for (var guard = 0; guard < 100; guard++) { var got = Recv(gsO, RecvConn, s4, 256).Count; total += got; if (got == 0) break; }
        Check(total == 4096, "relay: an unpolled inbox keeps at most 4096 unreliable messages (" + total + ")");
        Call(gsO, CloseConn, s4, 0, 0, 0); Drain(true); Take();
        Call(gsO, CloseListen, ls); Drain(true);

        // the server does not take the frames: the connection fails once
        accept = false;
        var c4 = (uint)Call(usO, ConnectP2P, (long)Ident(remoteGs), 0, 0, 0);
        Net.Drained(5000);
        cb = Drain(false);
        Check(cb.Count == 2 && cb[1].State == Net.ProblemDetectedLocally && cb[1].Reason == 5005, "relay: three failed posts -> ProblemDetectedLocally 5005 (once)");
        accept = true; Call(usO, CloseConn, c4, 0, 0, 0); Drain(false); Take();
        Check(Net.IsFrame(Ev("sockets_data", 1, 0, 1, 1)) && !Net.IsFrame(Ev("legacy", 1, 0, 0, 0)) && !Net.IsFrame(Ev("legacy_sockets_open", 1, 0, 1, 0)), "only sockets_* frames are routed to the engine");
    }
}
