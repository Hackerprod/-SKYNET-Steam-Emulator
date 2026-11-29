using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

internal sealed class NetConn
{
    public uint Handle, ListenHandle, PollGroup;
    public bool Gs;                      // callback queue / identity side: true = game-server object
    public bool Incoming;                // created by a listen socket
    public bool Loopback;                // the peer lives in this process
    public bool Relay;                   // frames travel through the SKYNET server
    public ulong LocalId, RemoteId;
    public int VPort, State, EndReason;
    public string EndDebug = "";
    public uint PeerHandle;              // the peer's connection id (relay: learned from open/accept)
    public NetConn? Loop;                // loopback peer
    public long NextSendNo;
    public long UserData = -1;           // SetConnectionUserData; -1 until the game sets one
    public string Name = "";             // SetConnectionName
    public byte[]? Identity;             // the peer identity of a socket pair when it is not a SteamID (raw 136 bytes)
    public bool Pair;                    // made by CreateSocketPair: no listener, no endpoint
    public readonly Queue<NetMsg> Inbox = new Queue<NetMsg>();
    public long InboxBytes;
}

internal sealed class NetMsg { public byte[] Data = null!; public long Number; public int Flags; }
internal sealed class NetListener { public uint Handle; public bool Gs; public int VPort; public byte[]? Address; }   // Address: the 18-byte SteamNetworkingIPAddr of a CreateListenSocketIP socket (VPort -1)
internal sealed class NetGroup { public uint Handle; public int Next; }

/// <summary>
/// The connection state machine behind ISteamNetworkingSockets (all versions: listen / connect / accept / send / receive / close / poll group / info / user data / socket pair).
/// One process-wide handle table (a client object and a game-server object of the same process share handles, a game may mix them). Every state change posts one
/// SteamNetConnectionStatusChangedCallback_t (1221) on the queue of the side that owns the connection, under the lock, so the order per connection is kept.
/// Delivery: when both ends are in this process the bytes go straight to the peer's inbox (loopback: a game hosting its own server); otherwise through the SKYNET server
/// (`api/network/p2p/send-batch` frames `sockets_open|accept|reject|close|data`, answered by `p2p_packet` events: Net.OnFrame). The relay is reliable and FIFO
/// (HTTP, one sender thread), so there are no timers, keep-alives or retransmissions: the game's own timeouts apply. The game's callback is the only status path
/// (the game's global status function pointer, when it registered one, is called with the same structure on the game thread).
/// </summary>
internal static class Net
{
    public const int None = 0, Connecting = 1, Connected = 3, ClosedByPeer = 4, ProblemDetectedLocally = 5;
    private const int OK = 1, NoConnection = 3, InvalidParam = 8, InvalidState = 11, Ignored = 41;
    private const int EndGeneric = 1000, EndNoConnection = 5010, EndSendFailed = 5005;       // k_ESteamNetConnectionEnd_App_Generic / Misc_PeerSentNoConnection / Misc_SteamConnectivity
    private const int MaxMessage = 512 * 1024, MaxBatch = 64, Reliable = 8;
    private const int MaxInboxMessages = 4096, MaxInboxBytes = 16 * 1024 * 1024, MaxPendingFrames = 4096;
    private const int LimitExceeded = 25;

    private static readonly object Gate = new object();
    private static readonly Dictionary<uint, NetConn> Conns = new Dictionary<uint, NetConn>();
    private static readonly Dictionary<uint, NetListener> Listeners = new Dictionary<uint, NetListener>();
    private static readonly Dictionary<uint, NetGroup> Groups = new Dictionary<uint, NetGroup>();
    private static int _handle = 0xFF;

    /// <summary>Where the browser last saw a game server (SteamID -> game address): what GetConnectionInfo reports for a relayed connection to it.</summary>
    public static readonly ConcurrentDictionary<ulong, (uint Ip, ushort Port)> Endpoints = new ConcurrentDictionary<ulong, (uint, ushort)>();

    private static uint NewHandle() => (uint)Interlocked.Increment(ref _handle);
    private static ulong SelfId => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;

    /// <summary>The SteamID the calling side speaks as: the game server's own id for a game-server object, else the logged-in user.</summary>
    internal static ulong IdOf(bool gs) => gs ? Gs.SteamId : SelfId;

    internal static (uint Ip, ushort Port) EndpointOf(NetConn c)
    {
        if (c.Pair) return default;
        if (c.Loopback) return c.Incoming ? default : Gs.Endpoint;   // the game server of this process; a game server does not know where its client is
        return Endpoints.TryGetValue(c.RemoteId, out var e) ? e : default;
    }

    private static void Post(NetConn c, int oldState)
    {
        var b = NetStructs.StatusCallback(c, oldState);
        Hub.Post(NetStructs.StatusCallbackId, b, c.Gs);
        SteamNetworkingUtils.Deliver(SteamNetworkingUtils.ConnectionStatusFn, b);
    }

    private static void Change(NetConn c, int state, int reason, string debug)
    {
        var old = c.State;
        c.State = state; c.EndReason = reason; c.EndDebug = debug;
        Log.W("[NET] " + c.Handle + " " + old + "->" + state + (reason != 0 ? " reason " + reason + " '" + debug + "'" : "") + (c.Gs ? " [GS]" : ""));
        Post(c, old);
    }

    // ---------------------------------------------------------------- Sockets calls (game thread)

    public static long Listen(bool gs, int vport)
    {
        lock (Gate)
        {
            if (Listeners.Values.Any(l => l.Gs == gs && l.VPort == vport)) return 0;
            var l = new NetListener { Handle = NewHandle(), Gs = gs, VPort = vport };
            Listeners[l.Handle] = l;
            Log.W("[NET] listen " + l.Handle + " vport " + vport + (gs ? " [GS]" : ""));
            return l.Handle;
        }
    }

    /// <summary>CreateListenSocketIP: a listener keyed by its address; it never receives anything (there is no route to an IP peer), but the game gets a handle and can read the address back.</summary>
    public static long ListenIP(bool gs, IntPtr addr)
    {
        if (addr == IntPtr.Zero) return 0;
        var a = new byte[18]; Marshal.Copy(addr, a, 0, 18);
        lock (Gate)
        {
            var l = new NetListener { Handle = NewHandle(), Gs = gs, VPort = -1, Address = a };
            Listeners[l.Handle] = l;
            Log.W("[NET] listen " + l.Handle + " on an IP address" + (gs ? " [GS]" : ""));
            return l.Handle;
        }
    }

    /// <summary>GetListenSocketAddress: the stored address of an IP listener, zeros for a P2P one; false for an unknown handle.</summary>
    public static bool ListenAddress(uint h, IntPtr addr)
    {
        if (addr == IntPtr.Zero) return false;
        lock (Gate)
        {
            if (!Listeners.TryGetValue(h, out var l)) return false;
            Marshal.Copy(l.Address ?? new byte[18], 0, addr, 18);
            return true;
        }
    }

    public static long Connect(bool gs, IntPtr identity, int vport)
    {
        var remote = NetStructs.ReadIdentity(identity);
        if (remote == 0) { Log.W("[NET] ConnectP2P: the identity is not a SteamID: refused"); return 0; }
        lock (Gate)
        {
            var c = new NetConn { Handle = NewHandle(), Gs = gs, LocalId = IdOf(gs), RemoteId = remote, VPort = vport };
            Conns[c.Handle] = c;
            Log.W("[NET] connect " + c.Handle + " -> " + remote + " vport " + vport + (gs ? " [GS]" : ""));
            c.State = Connecting; Post(c, None);
            var tgtGs = Gs.OwnsId(remote);
            if (tgtGs || remote == SelfId)
            {
                var l = Listeners.Values.FirstOrDefault(x => x.Gs == tgtGs && x.VPort == vport);
                if (l == null) { Change(c, ClosedByPeer, EndNoConnection, "No listen socket"); return c.Handle; }
                var s = new NetConn { Handle = NewHandle(), Gs = l.Gs, Incoming = true, ListenHandle = l.Handle, LocalId = remote, RemoteId = c.LocalId, VPort = vport, Loop = c, Loopback = true, State = Connecting };
                c.Loop = s; c.Loopback = true;
                Conns[s.Handle] = s;
                Log.W("[NET] loopback " + c.Handle + " <-> " + s.Handle + " listen " + l.Handle);
                Post(s, None);
            }
            else
            {
                c.Relay = true;
                Frame("sockets_open", c, c.RemoteId, c.Handle, 0, null);
            }
            return c.Handle;
        }
    }

    public static long Accept(uint h)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return InvalidParam;
            if (!c.Incoming || c.State != Connecting) return InvalidState;
            Change(c, Connected, 0, "");
            if (c.Loop != null) { if (c.Loop.State == Connecting) Change(c.Loop, Connected, 0, ""); }
            else if (c.Relay) Frame("sockets_accept", c, c.RemoteId, c.Handle, c.PeerHandle, null);
            return OK;
        }
    }

    public static bool Close(uint h, int reason, string debug)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return false;
            CloseLocked(c, reason == 0 ? EndGeneric : reason, debug);
            return true;
        }
    }

    /// <summary>Removes the connection and tells the peer; the owner gets the (state -> None) callback the real library posts for its own close, never a failure.</summary>
    private static void CloseLocked(NetConn c, int reason, string debug)
    {
        Conns.Remove(c.Handle);
        var old = c.State;
        var live = old == Connecting || old == Connected;
        if (c.Loop != null)
        {
            var p = c.Loop; p.Loop = null; c.Loop = null;
            if (p.State == Connecting || p.State == Connected) Change(p, ClosedByPeer, reason, debug);
        }
        else if (c.Relay && live)
        {
            var body = new byte[4 + Math.Min(120, Encoding.UTF8.GetByteCount(debug ?? ""))];
            BitConverter.GetBytes(reason).CopyTo(body, 0);
            var t = Encoding.UTF8.GetBytes(debug ?? ""); Array.Copy(t, 0, body, 4, body.Length - 4);
            if (c.Incoming && old == Connecting) { if (c.PeerHandle != 0) Frame("sockets_reject", c, c.RemoteId, c.Handle, c.PeerHandle, body); }
            else Frame("sockets_close", c, c.RemoteId, c.Handle, c.PeerHandle, body);
        }
        c.State = None; c.PollGroup = 0;
        Log.W("[NET] close " + c.Handle + " (was " + old + ") reason " + reason + " '" + debug + "'");
        Post(c, old);
    }

    public static bool CloseListen(uint h)
    {
        lock (Gate)
        {
            if (!Listeners.Remove(h)) return false;
            foreach (var c in Conns.Values.Where(x => x.ListenHandle == h).ToList()) CloseLocked(c, EndGeneric, "Listen socket closed");
            Log.W("[NET] close listen " + h);
            return true;
        }
    }

    public static long Send(uint h, IntPtr data, uint size, int flags, IntPtr outNumber)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return InvalidParam;
            if (size > MaxMessage || (size > 0 && data == IntPtr.Zero)) return InvalidParam;
            if (c.State != Connecting && c.State != Connected) return NoConnection;
            if (c.Relay && Volatile.Read(ref _pending) >= MaxPendingFrames) return LimitExceeded;   // the relay is not taking frames: the game sees a full send buffer
            var no =++c.NextSendNo;
            if (outNumber != IntPtr.Zero) Marshal.WriteInt64(outNumber, no);
            var bytes = new byte[size];
            if (size > 0) Marshal.Copy(data, bytes, 0, (int)size);
            if (c.Loop != null) PushInbox(c.Loop, new NetMsg { Data = bytes, Number = no, Flags = flags & Reliable });
            else if (c.Relay)
            {
                var body = new byte[12 + bytes.Length];            // u8 kind (0 = data), u8 flags (bit 3 = reliable), u16 0, i64 message number, payload
                body[1] = (byte)(flags & Reliable);
                BitConverter.GetBytes(no).CopyTo(body, 4); bytes.CopyTo(body, 12);
                Frame("sockets_data", c, c.RemoteId, c.Handle, c.PeerHandle, body, flags);
            }
            return OK;
        }
    }

    /// <summary>SendMessages: every message is sent on its own connection with its own flags; the message number (or the negative EResult) goes to <c>numbers[i]</c>, and every message is released.</summary>
    public static void SendMessages(int n, IntPtr msgs, IntPtr numbers)
    {
        if (n <= 0 || msgs == IntPtr.Zero) return;
        var no = Marshal.AllocHGlobal(8);
        try
        {
            for (var i = 0; i < n; i++)
            {
                var m = Marshal.ReadIntPtr(msgs, i * 8);
                long result = -InvalidParam;
                if (NetStructs.ReadOutbound(m, out var conn, out var data, out var flags))
                {
                    var buf = Marshal.AllocHGlobal(Math.Max(1, data.Length));
                    try
                    {
                        if (data.Length > 0) Marshal.Copy(data, 0, buf, data.Length);
                        Marshal.WriteInt64(no, 0);
                        var r = Send(conn, buf, (uint)data.Length, flags, no);
                        result = r == OK ? Marshal.ReadInt64(no) : -r;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                if (numbers != IntPtr.Zero) Marshal.WriteInt64(numbers, i * 8, result);
                NetStructs.ReleaseMessage(m);
            }
        }
        finally { Marshal.FreeHGlobal(no); }
    }

    /// <summary>FlushMessagesOnConnection: InvalidParam for an unknown handle, NoConnection once it ended, OK when connected, Ignored while connecting.</summary>
    public static long Flush(uint h)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return InvalidParam;
            if (c.State == None || c.State == ClosedByPeer || c.State == ProblemDetectedLocally) return NoConnection;
            return c.State == Connected ? OK : Ignored;
        }
    }

    public static bool SetUserData(uint h, long v) { lock (Gate) { if (!Conns.TryGetValue(h, out var c)) return false; c.UserData = v; return true; } }
    public static long GetUserData(uint h) { lock (Gate) return Conns.TryGetValue(h, out var c) ? c.UserData : -1; }
    public static void SetName(uint h, string name) { lock (Gate) if (Conns.TryGetValue(h, out var c)) c.Name = name ?? ""; }

    /// <summary>GetConnectionName: the name the game set (empty until then), UTF-8, NUL terminated and cut to the buffer; false for an unknown handle.</summary>
    public static bool GetName(uint h, IntPtr buf, int max)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return false;
            NetStructs.PutString(buf, max, c.Name);
            return true;
        }
    }

    /// <summary>GetConnectionRealTimeStatus: OK for a known connection (the statistics structure stays untouched), NoConnection otherwise.</summary>
    public static long RealTimeStatus(uint h) { lock (Gate) return Conns.ContainsKey(h) ? OK : NoConnection; }

    /// <summary>ConfigureConnectionLanes: accepted for a known connection (there is a single lane), InvalidParam for a negative count or an unknown handle.</summary>
    public static long ConfigureLanes(uint h, int lanes) { lock (Gate) return lanes < 0 || !Conns.ContainsKey(h) ? InvalidParam : OK; }

    private static readonly string[] StateNames = { "None", "Connecting", "FindingRoute", "Connected", "ClosedByPeer", "ProblemDetectedLocally" };

    /// <summary>GetDetailedConnectionStatus: a one-line text; -1 for an unknown handle; 0, or the size needed when the buffer is too small.</summary>
    public static int Detailed(uint h, IntPtr buf, int max)
    {
        string text;
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return -1;
            text = "SKYNET P2P: " + (c.State >= 0 && c.State < StateNames.Length ? StateNames[c.State] : c.State.ToString()) + " remote=steamid:" + c.RemoteId + " port=" + c.VPort;
        }
        NetStructs.PutString(buf, max, text);
        return text.Length + 1 > max ? text.Length + 1 : 0;
    }

    /// <summary>CreateSocketPair: two connected connections talking to each other in this process (no listener, no status callbacks), the peer identities as given (the local host when none).</summary>
    public static bool SocketPair(bool gs, IntPtr out1, IntPtr out2, IntPtr id1, IntPtr id2)
    {
        if (out1 == IntPtr.Zero || out2 == IntPtr.Zero) return false;
        NetConn a, b;
        lock (Gate)
        {
            a = PairEnd(gs, id1); b = PairEnd(gs, id2);
            a.Loop = b; b.Loop = a;
            Conns[a.Handle] = a; Conns[b.Handle] = b;
        }
        Marshal.WriteInt32(out1, unchecked((int)a.Handle)); Marshal.WriteInt32(out2, unchecked((int)b.Handle));
        return true;
    }

    private static NetConn PairEnd(bool gs, IntPtr identity)
    {
        var c = new NetConn { Handle = NewHandle(), Gs = gs, Pair = true, Loopback = true, State = Connected, LocalId = IdOf(gs) };
        if (identity == IntPtr.Zero) c.Identity = NetStructs.LocalHostIdentity();
        else { c.RemoteId = NetStructs.ReadIdentity(identity); if (c.RemoteId == 0) c.Identity = NetStructs.CopyIdentity(identity); }
        return c;
    }

    private static NetMsg PopInbox(NetConn c) { var m = c.Inbox.Dequeue(); c.InboxBytes -= m.Data.Length; return m; }

    /// <summary>Bounded inbox (a game that stops polling must not grow memory): an unreliable message past the cap is dropped, a reliable one cannot be, so the connection is closed.</summary>
    private static void PushInbox(NetConn c, NetMsg m)
    {
        if (c.Inbox.Count >= MaxInboxMessages || c.InboxBytes + m.Data.Length > MaxInboxBytes)
        {
            if ((m.Flags & Reliable) == 0) return;
            CloseLocked(c, EndGeneric, "Receive queue overflow");
            return;
        }
        c.Inbox.Enqueue(m); c.InboxBytes += m.Data.Length;
    }

    public static int ReceiveOnConnection(uint h, IntPtr outp, int max)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(h, out var c)) return -1;
            if (max <= 0 || outp == IntPtr.Zero || (c.State != Connected && c.State != ClosedByPeer)) return 0;
            var n = 0;
            while (n < max && c.Inbox.Count > 0) { var m = PopInbox(c); Marshal.WriteIntPtr(outp, n * 8, NetStructs.NewMessage(c, m.Data, m.Number, m.Flags)); n++; }
            return n;
        }
    }

    public static bool Info(uint h, IntPtr pInfo)
    {
        lock (Gate)
        {
            if (pInfo == IntPtr.Zero || !Conns.TryGetValue(h, out var c)) return false;
            Marshal.Copy(NetStructs.Info(c), 0, pInfo, NetStructs.InfoSize);
            return true;
        }
    }

    public static long CreatePollGroup() { lock (Gate) { var g = new NetGroup { Handle = NewHandle() }; Groups[g.Handle] = g; return g.Handle; } }

    public static bool DestroyPollGroup(uint h)
    {
        lock (Gate)
        {
            if (!Groups.Remove(h)) return false;
            foreach (var c in Conns.Values) if (c.PollGroup == h) c.PollGroup = 0;
            return true;
        }
    }

    public static bool SetPollGroup(uint hConn, uint hGroup)
    {
        lock (Gate)
        {
            if (!Conns.TryGetValue(hConn, out var c)) return false;
            if (hGroup != 0 && !Groups.ContainsKey(hGroup)) return false;
            c.PollGroup = hGroup;
            return true;
        }
    }

    /// <summary>One message per connection per round (a chatty client cannot starve the others), connected connections, and closed-by-peer ones until their pending messages are delivered.</summary>
    public static int ReceiveOnPollGroup(uint h, IntPtr outp, int max)
    {
        lock (Gate)
        {
            if (!Groups.TryGetValue(h, out var g)) return -1;
            if (max <= 0 || outp == IntPtr.Zero) return 0;
            var members = Conns.Values.Where(c => c.PollGroup == h && (c.State == Connected || (c.State == ClosedByPeer && c.Inbox.Count > 0))).OrderBy(c => c.Handle).ToList();
            var n = 0;
            for (var progress = members.Count > 0; progress && n < max;)
            {
                progress = false;
                for (var i = 0; i < members.Count && n < max; i++)
                {
                    var c = members[(g.Next + i) % members.Count];
                    if (c.Inbox.Count == 0) continue;
                    var m = PopInbox(c);
                    Marshal.WriteIntPtr(outp, n * 8, NetStructs.NewMessage(c, m.Data, m.Number, m.Flags)); n++; progress = true;
                }
                if (members.Count > 0) g.Next = (g.Next + 1) % members.Count;
            }
            return n;
        }
    }

    // ---------------------------------------------------------------- relay: sender

    private sealed class Out { public Dictionary<string, object> Dto = null!; public uint Conn; }
    private static readonly ConcurrentQueue<Out> Outgoing = new ConcurrentQueue<Out>();
    private static readonly AutoResetEvent Signal = new AutoResetEvent(false);
    private static int _started, _pending;   // _pending: frames queued or in the batch being sent

    /// <summary>Posts one batch to the server; true when it was accepted. Replaceable by a test (no server).</summary>
    internal static Func<List<Dictionary<string, object>>, bool> Transmit = batch =>
    {
        Srv.Call("POST", "api/network/p2p/send-batch", new Dictionary<string, object> { ["Packets"] = batch }, 4000, out var st);
        return st / 100 == 2;
    };

    private static void Frame(string transport, NetConn c, ulong remote, uint source, uint target, byte[]? payload, int sendFlags = 0) =>
        Relay(transport, c.Gs, c.LocalId, remote, c.VPort, 0, source, target, payload, sendFlags, c.Handle);

    /// <summary>Queues one frame for the relay sender thread (the game thread never does HTTP). <paramref name="conn"/> is the connection to fail when the server does not take it (0: none). False when the sender is saturated.</summary>
    internal static bool Relay(string transport, bool gs, ulong local, ulong remote, int vport, int channel, uint source, uint target, byte[]? payload, int sendFlags, uint conn = 0)
    {
        if (Volatile.Read(ref _pending) >= MaxPendingFrames * 2) return false;
        var dto = new Dictionary<string, object>
        {
            ["RemoteSteamId"] = remote, ["BufferBase64"] = Convert.ToBase64String(payload ?? new byte[0]), ["SendType"] = sendFlags, ["Channel"] = channel,
            ["TransportVersion"] = 1, ["Transport"] = transport, ["VirtualPort"] = vport, ["SourceConnectionId"] = source, ["TargetConnectionId"] = target,
        };
        if (gs) dto["LocalSteamId"] = local;                     // a game server speaks as its own id; the server checks the session owns it
        Interlocked.Increment(ref _pending);
        Outgoing.Enqueue(new Out { Dto = dto, Conn = conn });
        if (Interlocked.Exchange(ref _started, 1) == 0) new Thread(SendLoop) { IsBackground = true, Name = "skynet-netsock-send" }.Start();
        Signal.Set();
        return true;
    }

    private static void SendLoop()
    {
        while (true)
        {
            try
            {
                if (Outgoing.IsEmpty) Signal.WaitOne(25);
                var batch = new List<Out>(MaxBatch);
                while (batch.Count < MaxBatch && Outgoing.TryDequeue(out var o)) batch.Add(o);
                if (batch.Count == 0) continue;
                var dtos = batch.Select(b => b.Dto).ToList();
                try
                {
                    var ok = false;
                    for (var attempt = 0; attempt < 3 && !ok; attempt++) { ok = Transmit(dtos); if (!ok) Thread.Sleep(200); }
                    if (!ok) FailBatch(batch);
                }
                finally { Interlocked.Add(ref _pending, -batch.Count); }
            }
            catch (Exception ex) { Log.W("[NET] sender: " + ex.Message); Thread.Sleep(100); }
        }
    }

    /// <summary>The server did not take the frames (three tries): the connections they belong to are lost.</summary>
    private static void FailBatch(List<Out> batch)
    {
        lock (Gate)
            foreach (var h in batch.Select(b => b.Conn).Distinct())
                if (Conns.TryGetValue(h, out var c) && (c.State == Connecting || c.State == Connected))
                    Change(c, ProblemDetectedLocally, EndSendFailed, "Relay unreachable");
    }

    /// <summary>Test seam: waits until everything queued was handed to <see cref="Transmit"/>.</summary>
    internal static bool Drained(int timeoutMs)
    {
        var end = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < end) { if (Volatile.Read(ref _pending) == 0) return true; Thread.Sleep(5); }
        return false;
    }

    // ---------------------------------------------------------------- relay: receiver (skynet-events thread)

    public static bool IsFrame(object e) => J.S(e, "Transport").StartsWith("sockets_", StringComparison.Ordinal);

    /// <summary>A `p2p_packet` event of a sockets_* transport. Only mutates state and posts callbacks (no I/O on the event thread but queuing a reject).</summary>
    public static void OnFrame(object e)
    {
        var kind = J.S(e, "Transport");
        var remote = J.U64(e, "RemoteSteamId"); var target = J.U64(e, "TargetSteamId");
        var src = (uint)J.U64(e, "SourceConnectionId"); var tgt = (uint)J.U64(e, "TargetConnectionId"); var vport = J.I(e, "VirtualPort");
        byte[] data;
        try { data = Convert.FromBase64String(J.S(e, "PayloadBase64")); } catch { Log.W("[NET] dropping a frame with invalid Base64"); return; }
        if (remote == 0) return;
        lock (Gate)
        {
            NetConn? c = null;
            if (tgt != 0) Conns.TryGetValue(tgt, out c);
            if (c == null && src != 0 && kind != "sockets_open") c = Conns.Values.FirstOrDefault(x => x.Relay && x.RemoteId == remote && x.PeerHandle == src);
            switch (kind)
            {
                case "sockets_open":
                {
                    if (Conns.Values.Any(x => x.Relay && x.Incoming && x.RemoteId == remote && x.PeerHandle == src)) return;
                    var gs = target != 0 && Gs.OwnsId(target);
                    var l = Listeners.Values.FirstOrDefault(x => x.Gs == gs && x.VPort == vport);
                    if (l == null)
                    {
                        Log.W("[NET] open from " + remote + " vport " + vport + ": no listen socket, rejected");
                        var rej = new NetConn { Gs = gs, LocalId = gs ? target : SelfId, VPort = vport };
                        var body = new byte[4]; BitConverter.GetBytes(EndNoConnection).CopyTo(body, 0);
                        Frame("sockets_reject", rej, remote, 0, src, body);
                        return;
                    }
                    var s = new NetConn { Handle = NewHandle(), Gs = l.Gs, Incoming = true, Relay = true, ListenHandle = l.Handle, LocalId = gs ? target : SelfId, RemoteId = remote, VPort = vport, PeerHandle = src, State = Connecting };
                    Conns[s.Handle] = s;
                    Log.W("[NET] open from " + remote + " -> " + s.Handle + " listen " + l.Handle);
                    Post(s, None);
                    return;
                }
                case "sockets_accept":
                    if (c == null || c.Incoming || c.State != Connecting) return;
                    c.PeerHandle = src; c.RemoteId = remote;
                    Change(c, Connected, 0, "");
                    return;
                case "sockets_reject":
                case "sockets_close":
                    if (c == null || (c.State != Connecting && c.State != Connected)) return;
                    Change(c, ClosedByPeer, data.Length >= 4 ? BitConverter.ToInt32(data, 0) : (kind == "sockets_reject" ? EndNoConnection : 4001), data.Length > 4 ? Encoding.UTF8.GetString(data, 4, data.Length - 4) : "");
                    return;
                case "sockets_data":
                    if (c == null || c.State == None || data.Length < 12 || data[0] != 0) return;
                    PushInbox(c, new NetMsg { Data = data.Skip(12).ToArray(), Number = BitConverter.ToInt64(data, 4), Flags = data[1] & Reliable });
                    return;
            }
        }
    }
}
