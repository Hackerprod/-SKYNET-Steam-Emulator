using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworking (001..006): the P2P packet calls (003..006) and the old socket calls (001..006, see <see cref="LegacySockets"/>), bound by method name for every
/// version; the spec row says where the shape differs (003 has no channel argument, 004 calls it a virtual port: both read as the channel; CreateListenSocket takes an
/// IPv4 address or a SteamIPAddress_t; GetSocketInfo / GetListenSocketInfo write the same). Follows the logic of the legacy steam_api
/// SteamNetworking + APIClient P2P relay (tag legacy-steam-api) against the same server endpoints:
///  - SendP2PPacket copies the bytes into an outgoing queue; one dispatcher thread posts up to 64 packets at a time to
///    api/network/p2p/send-batch (single api/network/p2p/send per packet when the batch is refused). The game thread never does HTTP.
///  - The server answers with `p2p_packet` events for the destination ({RemoteSteamId = sender, PayloadBase64, Channel, Transport});
///    OnEvent keeps them in one FIFO queue per channel and, on the first packet of a user without a session, posts
///    P2PSessionRequest_t (1202) which the game answers with AcceptP2PSessionWithUser.
///  - IsP2PPacketAvailable / ReadP2PPacket read the head of the channel queue (lock-free: the game polls ~10k times a run);
///    ReadP2PPacket leaves the packet queued and returns false when the caller buffer is too small (legacy behaviour).
///  - Accept/Close keep the set of known sessions; GetP2PSessionState always reports an active, relay-free session (legacy); CloseP2PChannelWithUser and
///    AllowP2PPacketRelay answer true.
/// Differences from legacy: sending also opens the session (real Steam: no P2PSessionRequest_t for a peer we wrote first);
/// an empty packet (null data, size 0) is sent (a game may open its sessions with one; legacy refused a null pointer);
/// only the "legacy" transport is accepted here (the sockets, messages and old-socket frames have their own engines).
/// r[0] = this; CSteamID by value = one register; bool results are the low byte.
/// </summary>
internal static class SteamNetworking
{
    private sealed class Pkt { public ulong From; public byte[] Data = null!; }

    private const int MaxQueue = 2048, MaxIncoming = 4096, MaxPacket = 1024 * 1024, MaxBatch = 64;
    private static readonly ConcurrentDictionary<int, ConcurrentQueue<Pkt>> Incoming = new ConcurrentDictionary<int, ConcurrentQueue<Pkt>>();
    private static readonly ConcurrentDictionary<ulong, byte> Sessions = new ConcurrentDictionary<ulong, byte>();
    private static readonly ConcurrentQueue<Dictionary<string, object>> Outgoing = new ConcurrentQueue<Dictionary<string, object>>();
    private static readonly AutoResetEvent Signal = new AutoResetEvent(false);
    private static readonly ConcurrentDictionary<string, int> Counts = new ConcurrentDictionary<string, int>();
    private static int _queued, _started;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var n = row.ParamTypes.Length;
        string P(int i) => i < n ? row.ParamTypes[i] : "";
        var v6 = P(1).Contains("SteamIPAddress_t") || P(3).Contains("SteamIPAddress_t");   // 006: the address travels as a SteamIPAddress_t (24 bytes, by pointer)
        switch (row.Name)
        {
            case "SendP2PPacket": return (o, r) => Send((ulong)r[1], (IntPtr)r[2], (uint)r[3], (int)r[4], n > 4 ? (int)r[5] : 0) ? 1 : 0;
            case "IsP2PPacketAvailable": return (o, r) => IsAvailable((IntPtr)r[1], n > 1 ? (int)r[2] : 0) ? 1 : 0;
            case "ReadP2PPacket": return (o, r) => Read((IntPtr)r[1], (uint)r[2], (IntPtr)r[3], (IntPtr)r[4], n > 4 ? (int)r[5] : 0) ? 1 : 0;
            case "AcceptP2PSessionWithUser": return (o, r) => { Note("accept", "AcceptP2PSessionWithUser " + (ulong)r[1]); Sessions[(ulong)r[1]] = 1; return 1; };
            case "CloseP2PSessionWithUser": return (o, r) => { Note("close", "CloseP2PSessionWithUser " + (ulong)r[1]); Sessions.TryRemove((ulong)r[1], out _); return 1; };
            case "CloseP2PChannelWithUser": return (o, r) => 1;
            case "AllowP2PPacketRelay": return (o, r) => 1;
            case "GetP2PSessionState": return (o, r) => SessionState((IntPtr)r[2]) ? 1 : 0;

            case "CreateListenSocket":
                return v6 ? (Func<IfaceObj, long[], long>)((o, r) => LegacySockets.Listen(o.Gs, (int)r[1], r[2] == 0 ? 0 : IPv4((IntPtr)r[2]), (ushort)r[3]))
                          : (o, r) => LegacySockets.Listen(o.Gs, (int)r[1], (uint)r[2], (ushort)r[3]);
            case "CreateP2PConnectionSocket": return (o, r) => LegacySockets.Connect(o.Gs, (ulong)r[1], (int)r[2]);
            case "DestroySocket": return (o, r) => LegacySockets.Destroy((uint)r[1], (byte)r[2] != 0) ? 1 : 0;
            case "DestroyListenSocket": return (o, r) => LegacySockets.DestroyListener((uint)r[1], (byte)r[2] != 0) ? 1 : 0;
            case "SendDataOnSocket": return (o, r) => LegacySockets.Send((uint)r[1], (IntPtr)r[2], (uint)r[3], (byte)r[4] != 0) ? 1 : 0;
            case "IsDataAvailableOnSocket": return (o, r) => LegacySockets.Available((uint)r[1], r[2]) ? 1 : 0;
            case "RetrieveDataFromSocket": return (o, r) => LegacySockets.Retrieve((uint)r[1], (IntPtr)r[2], (uint)r[3], r[4]) ? 1 : 0;
            case "IsDataAvailable": return (o, r) => LegacySockets.AvailableOnListener((uint)r[1], r[2], r[3]) ? 1 : 0;
            case "RetrieveData": return (o, r) => LegacySockets.RetrieveFromListener((uint)r[1], (IntPtr)r[2], (uint)r[3], r[4], r[5]) ? 1 : 0;
            case "GetSocketInfo": return (o, r) => LegacySockets.Info((uint)r[1], r[2], r[3], r[4], v6 ? 24 : 4, r[5]) ? 1 : 0;
            case "GetListenSocketInfo": return (o, r) => LegacySockets.ListenerInfo((uint)r[1], r[2], v6 ? 24 : 4, r[3]) ? 1 : 0;
            case "GetSocketConnectionType": return (o, r) => LegacySockets.ConnectionType((uint)r[1]);
            case "GetMaxPacketSize": return (o, r) => 1200;
        }
        return null;   // CreateConnectionSocket (an IP peer has no SteamID to route through the relay) stays a default slot
    }

    /// <summary>The IPv4 address (host order) of a SteamIPAddress_t: 16 address bytes, type @16 (0 = IPv4; the address is then the first four bytes, network order).</summary>
    private static uint IPv4(IntPtr p)
    {
        if (Marshal.ReadInt32(p, 16) != 0) return 0;
        return (uint)(Marshal.ReadByte(p, 0) << 24 | Marshal.ReadByte(p, 1) << 16 | Marshal.ReadByte(p, 2) << 8 | Marshal.ReadByte(p, 3));
    }

    /// <summary>Log line, rate-limited like Factory.Dispatch (n &lt;= 2 or a power of two per key).</summary>
    private static void Note(string key, string msg)
    {
        var n = Counts.AddOrUpdate(key, 1, (_, c) => c + 1);
        if (n <= 2 || (n & (n - 1)) == 0) Log.W("[P2P] " + msg + (n > 2 ? " (#" + n + ")" : ""));
    }

    private static bool Send(ulong to, IntPtr data, uint size, int sendType, int channel)
    {
        if (to == 0 || size > MaxPacket || (size > 0 && data == IntPtr.Zero)) return false;
        var bytes = new byte[size];
        if (size > 0) Marshal.Copy(data, bytes, 0, (int)size);
        var n = Interlocked.Increment(ref _queued);
        if (n > MaxQueue && (sendType == 0 || sendType == 1 || n > MaxQueue * 2))   // saturated: unreliable packets are dropped (reported as sent), reliable ones up to twice the cap
        {
            Interlocked.Decrement(ref _queued);
            Note("drop", "send queue saturated, dropping packet to " + to + " type " + sendType);
            return sendType == 0 || sendType == 1;
        }
        Sessions[to] = 1;
        Outgoing.Enqueue(new Dictionary<string, object>
        {
            ["RemoteSteamId"] = to, ["BufferBase64"] = Convert.ToBase64String(bytes), ["SendType"] = sendType, ["Channel"] = channel,
            ["TransportVersion"] = 1, ["Transport"] = "legacy", ["VirtualPort"] = 0, ["SourceConnectionId"] = 0, ["TargetConnectionId"] = 0,
        });
        Note("send", "SendP2PPacket to " + to + " ch " + channel + " type " + sendType + " " + size + " bytes");
        Signal.Set();
        if (Interlocked.Exchange(ref _started, 1) == 0) new Thread(Dispatch) { IsBackground = true, Name = "skynet-p2p-send" }.Start();
        return true;
    }

    private static bool IsAvailable(IntPtr sizePtr, int channel)
    {
        if (Incoming.TryGetValue(channel, out var q) && q.TryPeek(out var p))
        {
            if (sizePtr != IntPtr.Zero) Marshal.WriteInt32(sizePtr, p.Data.Length);
            return true;
        }
        if (sizePtr != IntPtr.Zero) Marshal.WriteInt32(sizePtr, 0);
        return false;
    }

    private static bool Read(IntPtr dest, uint destSize, IntPtr sizePtr, IntPtr idPtr, int channel)
    {
        if (!Incoming.TryGetValue(channel, out var q) || !q.TryPeek(out var p))
        {
            if (sizePtr != IntPtr.Zero) Marshal.WriteInt32(sizePtr, 0);
            if (idPtr != IntPtr.Zero) Marshal.WriteInt64(idPtr, 0);
            return false;
        }
        if (sizePtr != IntPtr.Zero) Marshal.WriteInt32(sizePtr, p.Data.Length);
        if (idPtr != IntPtr.Zero) Marshal.WriteInt64(idPtr, (long)p.From);
        if (destSize < p.Data.Length || dest == IntPtr.Zero) { Note("small", "ReadP2PPacket buffer " + destSize + " < packet " + p.Data.Length + " (ch " + channel + ")"); return false; }
        Marshal.Copy(p.Data, 0, dest, p.Data.Length);
        q.TryDequeue(out _);
        Note("read", "ReadP2PPacket from " + p.From + " ch " + channel + " " + p.Data.Length + " bytes");
        return true;
    }

    /// <summary>P2PSessionState_t (20 bytes): active, connecting, error, usingRelay, bytesQueued @4, packetsQueued @8, remoteIP @12, remotePort @16.</summary>
    private static bool SessionState(IntPtr state)
    {
        if (state == IntPtr.Zero) return false;
        for (var i = 0; i < 20; i += 4) Marshal.WriteInt32(state, i, 0);
        Marshal.WriteByte(state, 0, 1);
        Marshal.WriteInt16(state, 16, 27015);
        return true;
    }

    /// <summary>Server `p2p_packet` event (never from the replay batch).</summary>
    public static void OnEvent(object e)
    {
        var transport = J.S(e, "Transport");
        if (!(transport == "legacy" || (transport.Length == 0 && J.I(e, "TransportVersion") == 0))) { Note("foreign", "dropping p2p frame, transport " + transport); return; }
        var from = J.U64(e, "RemoteSteamId"); if (from == 0) from = J.U64(e, "SteamId");
        byte[] data;
        try { data = Convert.FromBase64String(J.S(e, "PayloadBase64")); } catch { Note("badframe", "dropping p2p frame with invalid Base64"); return; }
        if (from == 0) return;
        var channel = J.I(e, "Channel");
        if (Sessions.TryAdd(from, 1))
        {
            Note("request", "P2PSessionRequest_t from " + from);
            Hub.Post(1202, BitConverter.GetBytes(from));
        }
        var q = Incoming.GetOrAdd(channel, _ => new ConcurrentQueue<Pkt>());
        q.Enqueue(new Pkt { From = from, Data = data });
        while (q.Count > MaxIncoming && q.TryDequeue(out _)) Note("overflow", "incoming queue of channel " + channel + " full, dropped the oldest packet");
        Note("recv", "p2p_packet from " + from + " ch " + channel + " " + data.Length + " bytes");
    }

    private static int Post(List<Dictionary<string, object>> batch, bool single)
    {
        var st = 0;
        if (single) { foreach (var p in batch) Srv.Call("POST", "api/network/p2p/send", p, 4000, out st); return st; }
        Srv.Call("POST", "api/network/p2p/send-batch", new Dictionary<string, object> { ["Packets"] = batch }, 4000, out st);
        return st;
    }

    private static void Dispatch()
    {
        while (true)
        {
            try
            {
                if (Volatile.Read(ref _queued) <= 0) Signal.WaitOne(25);
                if (Volatile.Read(ref _queued) <= 0) continue;
                if (!Srv.EnsureSession(3000)) { Thread.Sleep(100); continue; }
                var batch = new List<Dictionary<string, object>>(MaxBatch);
                while (batch.Count < MaxBatch && Outgoing.TryDequeue(out var p)) { Interlocked.Decrement(ref _queued); batch.Add(p); }
                if (batch.Count == 0) continue;
                var st = Post(batch, false);
                if (st / 100 != 2) { Note("batchfail", "send-batch of " + batch.Count + " -> HTTP " + st + ", sending one by one"); if (st != 0) Post(batch, true); }
            }
            catch (Exception ex) { Log.W("[P2P] dispatch failed: " + ex.Message); Thread.Sleep(100); }
        }
    }
}
