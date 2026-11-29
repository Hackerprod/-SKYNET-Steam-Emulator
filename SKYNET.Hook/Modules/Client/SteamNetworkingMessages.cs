using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworkingMessages (002): connectionless, channelled messages between two identities. Follows the legacy steam_api SteamNetworkingMessages (tag
/// legacy-steam-api): the server only relays envelopes (`p2p_packet` frames with transport `messages`, the remote channel in Channel); the session state and the
/// per-channel receive queues live here, one set for the client side and one for the game-server side of the process.
///  - SendMessageToUser opens (and accepts) the session and sends the bytes: straight into the other side's queue when the destination is this process, else
///    through the relay sender; InvalidParam for a non-SteamID identity, more than 512 KiB or NULL data with a size, NoConnection when the relay is saturated.
///  - An inbound message creates the session if needed, queues the message (at most 2048 per side; the rest is dropped), and the first message of a session posts
///    SteamNetworkingMessagesSessionRequest_t (1251) and calls the global session-request function pointer on the game thread.
///  - ReceiveMessagesOnChannel returns messages whose identity is the sender, connection 0 and the channel at offset 192.
///  - Accept / CloseSession / CloseChannel keep the session table: Accept needs an existing session, Close removes it, CloseChannel removes the session with its last channel.
///  - GetSessionConnectionInfo: None without a session, Connected once accepted, else Connecting; the info structure names the remote identity.
/// SteamNetworkingMessagesSessionFailed_t (1252) is never posted (the legacy only kept the pointer).
/// r[0] = this.
/// </summary>
internal static class SteamNetworkingMessages
{
    private const int MaxQueued = 2048, MaxMessage = 512 * 1024, InvalidParam = 8, NoConnection = 3, OK = 1;

    private sealed class Session { public bool Accepted, RequestNotified; public readonly HashSet<int> Channels = new HashSet<int>(); }
    private sealed class Incoming { public ulong From; public int Channel; public byte[] Data = null!; public long Number; }

    private sealed class Side
    {
        public readonly Dictionary<ulong, Session> Sessions = new Dictionary<ulong, Session>();
        public readonly Dictionary<int, Queue<Incoming>> Queues = new Dictionary<int, Queue<Incoming>>();
        public int Queued;
        public long Number;
    }

    private static readonly object Gate = new object();
    private static readonly Side Client = new Side(), Server = new Side();
    private static Side Of(bool gs) => gs ? Server : Client;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "SendMessageToUser": return (o, r) => Send(o.Gs, (IntPtr)r[1], (IntPtr)r[2], (uint)r[3], (int)r[4], (int)r[5]);
            case "ReceiveMessagesOnChannel": return (o, r) => Receive(o.Gs, (int)r[1], (IntPtr)r[2], (int)r[3]);
            case "AcceptSessionWithUser": return (o, r) => Accept(o.Gs, (IntPtr)r[1]) ? 1 : 0;
            case "CloseSessionWithUser": return (o, r) => Close(o.Gs, (IntPtr)r[1], null) ? 1 : 0;
            case "CloseChannelWithUser": return (o, r) => Close(o.Gs, (IntPtr)r[1], (int)r[2]) ? 1 : 0;
            case "GetSessionConnectionInfo": return (o, r) => SessionInfo(o.Gs, (IntPtr)r[1], (IntPtr)r[2]);
        }
        return null;
    }

    private static long Send(bool gs, IntPtr identity, IntPtr data, uint size, int flags, int channel)
    {
        var remote = NetStructs.ReadIdentity(identity);
        if (remote == 0 || size > MaxMessage || (size > 0 && data == IntPtr.Zero)) return InvalidParam;
        var bytes = new byte[size];
        if (size > 0) Marshal.Copy(data, bytes, 0, (int)size);
        lock (Gate)
        {
            var side = Of(gs);
            if (!side.Sessions.TryGetValue(remote, out var s)) side.Sessions[remote] = s = new Session();
            s.Accepted = true;                                   // sending implicitly accepts a pending session
            s.Channels.Add(channel);
        }
        var toGs = Gs.OwnsId(remote);
        if (toGs || remote == Net.IdOf(false))                   // the other side lives in this process
        {
            Inbound(toGs, Net.IdOf(gs), channel, bytes);
            return OK;
        }
        return Net.Relay("messages", gs, Net.IdOf(gs), remote, 0, channel, 0, 0, bytes, flags) ? OK : NoConnection;
    }

    /// <summary>A `p2p_packet` event of transport `messages` (from the relay; never from the replay batch).</summary>
    public static void OnFrame(object e)
    {
        var from = J.U64(e, "RemoteSteamId"); var target = J.U64(e, "TargetSteamId");
        byte[] data;
        try { data = Convert.FromBase64String(J.S(e, "PayloadBase64")); } catch { Log.W("[MSG] dropping a frame with invalid Base64"); return; }
        if (from == 0) return;
        Inbound(target != 0 && Gs.OwnsId(target), from, J.I(e, "Channel"), data);
    }

    public static bool IsFrame(object e) => J.S(e, "Transport") == "messages";

    private static void Inbound(bool gs, ulong from, int channel, byte[] data)
    {
        var notify = false;
        lock (Gate)
        {
            var side = Of(gs);
            if (!side.Sessions.TryGetValue(from, out var s)) side.Sessions[from] = s = new Session();
            s.Channels.Add(channel);
            if (!s.RequestNotified) { s.RequestNotified = true; notify = true; }
            if (side.Queued >= MaxQueued) Log.W("[MSG] receive queue full, dropping a message from " + from);
            else
            {
                if (!side.Queues.TryGetValue(channel, out var q)) side.Queues[channel] = q = new Queue<Incoming>();
                q.Enqueue(new Incoming { From = from, Channel = channel, Data = data, Number = ++side.Number });
                side.Queued++;
            }
        }
        if (!notify) return;
        var id = new byte[NetStructs.IdentitySize];
        var p = Marshal.AllocHGlobal(NetStructs.IdentitySize);
        try { NetStructs.WriteIdentity(p, from); Marshal.Copy(p, id, 0, id.Length); } finally { Marshal.FreeHGlobal(p); }
        Hub.Post(1251, id, gs);                                  // SteamNetworkingMessagesSessionRequest_t { identity }
        SteamNetworkingUtils.Deliver(SteamNetworkingUtils.MessagesSessionRequestFn, id);
    }

    private static long Receive(bool gs, int channel, IntPtr outp, int max)
    {
        if (outp == IntPtr.Zero || max <= 0) return 0;
        var got = new List<Incoming>();
        lock (Gate)
        {
            var side = Of(gs);
            if (!side.Queues.TryGetValue(channel, out var q)) return 0;
            while (got.Count < max && q.Count > 0) { got.Add(q.Dequeue()); side.Queued--; }
        }
        for (var i = 0; i < got.Count; i++) Marshal.WriteIntPtr(outp, i * 8, NetStructs.NewMessage(got[i].From, got[i].Channel, got[i].Data, got[i].Number));
        return got.Count;
    }

    private static bool Accept(bool gs, IntPtr identity)
    {
        var id = NetStructs.ReadIdentity(identity);
        lock (Gate) { if (id == 0 || !Of(gs).Sessions.TryGetValue(id, out var s)) return false; s.Accepted = true; return true; }
    }

    private static bool Close(bool gs, IntPtr identity, int? channel)
    {
        var id = NetStructs.ReadIdentity(identity);
        lock (Gate)
        {
            var side = Of(gs);
            if (id == 0 || !side.Sessions.TryGetValue(id, out var s)) return false;
            if (channel == null) { side.Sessions.Remove(id); return true; }
            s.Channels.Remove(channel.Value);
            if (s.Channels.Count == 0) side.Sessions.Remove(id);
            return true;
        }
    }

    private static long SessionInfo(bool gs, IntPtr identity, IntPtr info)
    {
        var id = NetStructs.ReadIdentity(identity);
        bool accepted;
        lock (Gate) { if (id == 0 || !Of(gs).Sessions.TryGetValue(id, out var s)) return Net.None; accepted = s.Accepted; }
        var state = accepted ? Net.Connected : Net.Connecting;
        if (info != IntPtr.Zero) Marshal.Copy(NetStructs.Info(new NetConn { RemoteId = id, State = state, Pair = true, Gs = gs }), 0, info, NetStructs.InfoSize);
        return state;
    }
}
