using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// The socket half of ISteamNetworking (CreateListenSocket, CreateP2PConnectionSocket, SendDataOnSocket ... IsDataAvailable, SocketStatusCallback_t 1201): stream-like
/// sockets between two SteamIDs, relayed through the server like the P2P packets. Follows the legacy steam_api SteamNetworking (tag legacy-steam-api):
///  - a listener is keyed by (side, virtual port, ip, port): creating the same one again returns the existing handle;
///  - CreateP2PConnectionSocket returns a handle in state Initiated and sends a `legacy_sockets_open` frame (state TimeoutDuringConnect plus a status callback when the
///    frame cannot be queued); the peer's listener answers `legacy_sockets_accept` (Connected) or `legacy_sockets_reject` (TimeoutDuringConnect), `legacy_sockets_close`
///    ends it (RemoteEndDisconnected); every state change posts SocketStatusCallback_t (hSocket, hListenSocket, remote id, state);
///  - SendDataOnSocket works in state Connected only (at most 1 MiB, frame `legacy_sockets_data`, reliable = send type 2); received data waits in a queue of at most
///    2048 packets per socket; sockets accepted by a listener are read through the listener (IsDataAvailable / RetrieveData);
///  - handles come from one counter (never 0, unique across sockets and listeners). CreateConnectionSocket (to an IP address) is not supported (answers 0).
/// Frames are matched by (remote id, virtual port, source/target connection ids). All of it runs under one lock; the relay sender is <see cref="Net.Relay"/>.
/// </summary>
internal static class LegacySockets
{
    private const int Invalid = 0, Connected = 1, Initiated = 10, LocalDisconnect = 22, TimeoutDuringConnect = 23, RemoteEndDisconnected = 24;
    private const int MaxQueued = 2048, MaxData = 1024 * 1024, StatusId = 1201;

    private sealed class Listener { public uint Handle; public bool Gs; public int VPort; public uint Ip; public ushort Port; }
    private sealed class Sock
    {
        public uint Handle, Listen, Peer, Ip; public ushort Port;
        public bool Gs; public ulong Local, Remote; public int VPort, State;
        public readonly Queue<byte[]> In = new Queue<byte[]>();
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<uint, Listener> Listeners = new Dictionary<uint, Listener>();
    private static readonly Dictionary<uint, Sock> Socks = new Dictionary<uint, Sock>();
    private static int _next;

    private static uint NewHandle()
    {
        while (true)
        {
            var h = unchecked((uint)Interlocked.Increment(ref _next));
            if (h != 0 && !Listeners.ContainsKey(h) && !Socks.ContainsKey(h)) return h;
        }
    }

    private static void W32(long p, uint v) { if (p != 0) Marshal.WriteInt32((IntPtr)p, unchecked((int)v)); }
    private static void W16(long p, ushort v) { if (p != 0) Marshal.WriteInt16((IntPtr)p, unchecked((short)v)); }
    private static void W64(long p, ulong v) { if (p != 0) Marshal.WriteInt64((IntPtr)p, unchecked((long)v)); }

    /// <summary>SocketStatusCallback_t (20 bytes): hSocket @0, hListenSocket @4, steamIDRemote @8, eSNetSocketState @16.</summary>
    private static void PostStatus(Sock s) =>
        Hub.Post(StatusId, N.Struct(20, b => { N.W32(b, 0, (int)s.Handle); N.W32(b, 4, (int)s.Listen); N.W64(b, 8, s.Remote); N.W32(b, 16, s.State); }), s.Gs);

    private static bool Frame(string kind, Sock s, byte[]? payload, int sendType = 0) =>
        s.Remote != 0 && Net.Relay(kind, s.Gs, s.Local, s.Remote, s.VPort, 0, s.Handle, s.Peer, payload, sendType);

    // ---------------------------------------------------------------- calls (game thread)

    public static long Listen(bool gs, int vport, uint ip, ushort port)
    {
        lock (Gate)
        {
            var l = Listeners.Values.FirstOrDefault(x => x.Gs == gs && x.VPort == vport && x.Ip == ip && x.Port == port);
            if (l == null) { l = new Listener { Handle = NewHandle(), Gs = gs, VPort = vport, Ip = ip, Port = port }; Listeners[l.Handle] = l; }
            return l.Handle;
        }
    }

    public static long Connect(bool gs, ulong target, int vport)
    {
        if (target == 0) return 0;
        Sock s;
        lock (Gate)
        {
            s = new Sock { Handle = NewHandle(), Gs = gs, Local = Net.IdOf(gs), Remote = target, VPort = vport, State = Initiated };
            Socks[s.Handle] = s;
        }
        if (!Frame("legacy_sockets_open", s, null)) { lock (Gate) s.State = TimeoutDuringConnect; PostStatus(s); }
        return s.Handle;
    }

    public static bool Destroy(uint h, bool notify)
    {
        Sock s;
        lock (Gate) { if (!Socks.TryGetValue(h, out s!)) return false; s.State = LocalDisconnect; Socks.Remove(h); }
        if (notify) Frame("legacy_sockets_close", s, null);
        PostStatus(s);
        return true;
    }

    public static bool DestroyListener(uint h, bool notify)
    {
        List<Sock> ended;
        lock (Gate)
        {
            if (!Listeners.Remove(h)) return false;
            ended = Socks.Values.Where(x => x.Listen == h).ToList();
            foreach (var s in ended) { s.State = LocalDisconnect; Socks.Remove(s.Handle); }
        }
        foreach (var s in ended) { if (notify) Frame("legacy_sockets_close", s, null); PostStatus(s); }
        return true;
    }

    public static bool Send(uint h, IntPtr data, uint size, bool reliable)
    {
        if ((size > 0 && data == IntPtr.Zero) || size > MaxData) return false;
        Sock s;
        lock (Gate) { if (!Socks.TryGetValue(h, out s!) || s.State != Connected) return false; }
        var bytes = new byte[size];
        if (size > 0) Marshal.Copy(data, bytes, 0, (int)size);
        return Frame("legacy_sockets_data", s, bytes, reliable ? 2 : 0);
    }

    public static bool Available(uint h, long pSize)
    {
        lock (Gate)
        {
            if (!Socks.TryGetValue(h, out var s) || s.In.Count == 0) { W32(pSize, 0); return false; }
            W32(pSize, (uint)s.In.Peek().Length);
            return true;
        }
    }

    public static bool Retrieve(uint h, IntPtr dest, uint cubDest, long pSize)
    {
        byte[] p;
        lock (Gate)
        {
            if (!Socks.TryGetValue(h, out var s) || s.In.Count == 0) { W32(pSize, 0); return false; }
            p = s.In.Dequeue();
        }
        W32(pSize, (uint)p.Length);
        var n = (int)Math.Min((uint)p.Length, cubDest);
        if (n > 0 && dest != IntPtr.Zero) Marshal.Copy(p, 0, dest, n);
        return true;
    }

    private static Sock? WithData(uint listen) => Listeners.ContainsKey(listen) ? Socks.Values.FirstOrDefault(x => x.Listen == listen && x.In.Count > 0) : null;

    public static bool AvailableOnListener(uint listen, long pSize, long pSock)
    {
        lock (Gate)
        {
            var s = WithData(listen);
            if (s == null) { W32(pSize, 0); W32(pSock, 0); return false; }
            W32(pSize, (uint)s.In.Peek().Length); W32(pSock, s.Handle);
            return true;
        }
    }

    public static bool RetrieveFromListener(uint listen, IntPtr dest, uint cubDest, long pSize, long pSock)
    {
        uint h;
        lock (Gate)
        {
            var s = WithData(listen);
            if (s == null) { W32(pSize, 0); W32(pSock, 0); return false; }
            h = s.Handle;
        }
        W32(pSock, h);
        return Retrieve(h, dest, cubDest, pSize);
    }

    /// <summary>GetSocketInfo: remote SteamID, state and address (always 0). <paramref name="ipBytes"/> is the size of the address out parameter (4, or 24 for SteamIPAddress_t).</summary>
    public static bool Info(uint h, long pRemote, long pState, long pIp, int ipBytes, long pPort)
    {
        lock (Gate)
        {
            Socks.TryGetValue(h, out var s);
            W64(pRemote, s?.Remote ?? 0); W32(pState, (uint)(s?.State ?? Invalid)); W16(pPort, s?.Port ?? 0);
            if (pIp != 0) for (var i = 0; i < ipBytes; i += 4) W32(pIp + i, i == 0 ? s?.Ip ?? 0 : 0);
            return s != null;
        }
    }

    public static bool ListenerInfo(uint h, long pIp, int ipBytes, long pPort)
    {
        lock (Gate)
        {
            Listeners.TryGetValue(h, out var l);
            W16(pPort, l?.Port ?? 0);
            if (pIp != 0) for (var i = 0; i < ipBytes; i += 4) W32(pIp + i, i == 0 ? l?.Ip ?? 0 : 0);
            return l != null;
        }
    }

    /// <summary>ESNetSocketConnectionType: UDPRelay (3) while connected, NotConnected (0) otherwise.</summary>
    public static long ConnectionType(uint h) { lock (Gate) return Socks.TryGetValue(h, out var s) && s.State == Connected ? 3 : 0; }

    // ---------------------------------------------------------------- relay frames (skynet-events thread)

    public static bool IsFrame(object e) => J.S(e, "Transport").StartsWith("legacy_sockets_", StringComparison.Ordinal);

    public static void OnFrame(object e)
    {
        var kind = J.S(e, "Transport");
        var remote = J.U64(e, "RemoteSteamId"); var target = J.U64(e, "TargetSteamId");
        var src = (uint)J.U64(e, "SourceConnectionId"); var tgt = (uint)J.U64(e, "TargetConnectionId"); var vport = J.I(e, "VirtualPort");
        byte[] data;
        try { data = Convert.FromBase64String(J.S(e, "PayloadBase64")); } catch { Log.W("[SNET] dropping a frame with invalid Base64"); return; }
        if (remote == 0) return;
        Sock? changed = null;
        lock (Gate)
        {
            switch (kind)
            {
                case "legacy_sockets_open":
                {
                    if (Socks.Values.Any(x => x.Listen != 0 && x.Remote == remote && x.VPort == vport && x.Peer == src)) return;
                    var gs = target != 0 && Gs.OwnsId(target);
                    var l = Listeners.Values.FirstOrDefault(x => x.Gs == gs && x.VPort == vport);
                    var local = gs ? target : Net.IdOf(false);
                    if (l == null) { Net.Relay("legacy_sockets_reject", gs, local, remote, vport, 0, 0, src, null, 0); return; }
                    var s = new Sock { Handle = NewHandle(), Listen = l.Handle, Gs = l.Gs, Local = local, Remote = remote, VPort = vport, Peer = src, State = Connected };
                    Socks[s.Handle] = s;
                    Net.Relay("legacy_sockets_accept", gs, local, remote, vport, 0, s.Handle, src, null, 0);
                    changed = s;
                    break;
                }
                case "legacy_sockets_accept":
                    if (Socks.TryGetValue(tgt, out var a) && a.Listen == 0 && a.Remote == remote && a.VPort == vport && a.State == Initiated) { a.Peer = src; a.State = Connected; changed = a; }
                    break;
                case "legacy_sockets_reject": changed = End(remote, vport, src, tgt, TimeoutDuringConnect); break;
                case "legacy_sockets_close": changed = End(remote, vport, src, tgt, RemoteEndDisconnected); break;
                case "legacy_sockets_data":
                {
                    var s = Socks.Values.FirstOrDefault(x => Matches(x, remote, vport, src, tgt) && x.State == Connected);
                    if (s == null || s.In.Count >= MaxQueued) Log.W("[SNET] dropping a packet: unknown socket or full queue");
                    else s.In.Enqueue(data);
                    break;
                }
            }
        }
        if (changed != null) PostStatus(changed);
    }

    private static Sock? End(ulong remote, int vport, uint src, uint tgt, int state)
    {
        var s = Socks.Values.FirstOrDefault(x => Matches(x, remote, vport, src, tgt));
        if (s != null) s.State = state;
        return s;
    }

    private static bool Matches(Sock s, ulong remote, int vport, uint src, uint tgt) =>
        s.Remote == remote && s.VPort == vport && (tgt == 0 || s.Handle == tgt) && (src == 0 || s.Peer == 0 || s.Peer == src);
}
