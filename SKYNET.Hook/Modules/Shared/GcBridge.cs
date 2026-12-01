using SKYNET.Capture;
using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamGameCoordinator001 over api/gamecoordinator/exchange (message framing, queues, GCMessageAvailable_t 1701);
/// client-bound pushes arrive via the api/events "gc_message" events.
/// </summary>
internal static class GcBridge
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "SendMessage": return (o, r) => SendMessage(o, (uint)r[1], (IntPtr)r[2], (uint)r[3]);
            case "IsMessageAvailable": return (o, r) => IsMessageAvailable(o, (IntPtr)r[1]);
            case "RetrieveMessage": return (o, r) => RetrieveMessage(o, (IntPtr)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]);
        }
        return null;
    }

    private static Action<string>? _record;
    private static DateTime _recordStart;

    /// <summary>Records every message the game sends to and retrieves from this bridge, in the record format of <see cref="GcTap"/>; each line goes to the sink.</summary>
    public static void StartRecording(Action<string> sink)
    {
        _recordStart = DateTime.UtcNow;
        _record = sink;
        Record("meta", 0, false, null, 0, "hook-loaded");
    }

    private static void Record(string dir, uint type, bool proto, byte[]? bytes, uint size, string? note = null)
    {
        var sink = _record;
        if (sink == null) return;
        try { sink(GcTap.Record((long)(DateTime.UtcNow - _recordStart).TotalMilliseconds, dir, type, proto, bytes, size, note)); } catch { }
    }

    private const uint ProtoMask = 0x80000000u;
    private const ulong InvalidJob = ulong.MaxValue;
    private static readonly Queue<KeyValuePair<uint, byte[]>> ClientQ = new Queue<KeyValuePair<uint, byte[]>>(), GsQ = new Queue<KeyValuePair<uint, byte[]>>();
    private static readonly object L = new object();
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static Thread? _worker;

    private static void EnsureWorker()
    {
        if (_worker != null) return;
        lock (L)
        {
            if (_worker != null) return;
            _worker = new Thread(() => { foreach (var a in Work.GetConsumingEnumerable()) { try { a(); } catch (Exception ex) { Log.W("GC worker: " + ex.Message); } } }) { IsBackground = true, Name = "gc-exchange" };
            _worker.Start();
        }
    }

    public static long SendMessage(IfaceObj o, uint rawType, IntPtr data, uint cub)
    {
        var gsCtx = o.Gs || Srv.Dedicated;
        if (cub > 0 && data == IntPtr.Zero) return 4;   // k_EGCResultInvalidMessage
        var msg = rawType & 0x7FFFFFFF;
        var bytes = new byte[cub];
        if (cub > 0) Marshal.Copy(data, bytes, 0, (int)cub);
        Record("send", msg, (rawType & ProtoMask) != 0, bytes, cub);
        Extract(msg, bytes, out var body, out var job);
        Log.W("GC SendMessage type=" + msg + " size=" + cub + " job=" + (job == InvalidJob ? "-" : job.ToString()) + (gsCtx ? " [GS]" : ""));
        EnsureWorker();
        var gs = gsCtx;
        Work.Add(() =>
        {
            var resp = Srv.GcExchange(msg, body, job, gs, gs ? Gs.SteamId : Srv.SelfId);
            if (resp == null) return;
            foreach (var m in J.L(resp, "Messages"))
            {
                var t = (uint)J.U64(m, "MessageType"); var pl = J.S(m, "PayloadBase64");
                if (t == 0 || pl.Length == 0 && J.Get(m, "PayloadBase64") == null) continue;
                var tj = J.Get(m, "TargetJobId");
                Push(t, Convert.FromBase64String(pl), tj == null ? InvalidJob : J.U64(m, "TargetJobId"), J.B(m, "Protobuf"), gsCtx);
            }
        });
        return 0;   // k_EGCResultOK
    }

    /// <summary>EventPump gc_message: PushServerMessage(type, payload, job, protobuf).</summary>
    public static void PushServerMessage(uint type, byte[] body, ulong job, bool proto) => Push(type, body, job, proto, Srv.Dedicated);

    private static void Push(uint type, byte[] body, ulong job, bool proto, bool gs)
    {
        var wrap = (proto && job == InvalidJob) || job != InvalidJob;
        var payload = wrap ? Build(type, body, job) : body;
        var qType = wrap ? type | ProtoMask : type;
        lock (L) (gs ? GsQ : ClientQ).Enqueue(new KeyValuePair<uint, byte[]>(qType, payload));
        Hub.Post(1701, BitConverter.GetBytes((uint)payload.Length), gs);
    }

    public static long IsMessageAvailable(IfaceObj o, IntPtr pSize)
    {
        lock (L)
        {
            var q = (o.Gs || Srv.Dedicated) ? GsQ : ClientQ;
            if (q.Count > 0) { if (pSize != IntPtr.Zero) Marshal.WriteInt32(pSize, q.Peek().Value.Length); return 1; }
        }
        if (pSize != IntPtr.Zero) Marshal.WriteInt32(pSize, 0);
        return 0;
    }

    public static long RetrieveMessage(IfaceObj o, IntPtr pType, IntPtr dest, uint cubDest, IntPtr pSize)
    {
        long result = 1;   // k_EGCResultNoMessage
        uint size = 0, type = 0;
        lock (L)
        {
            var q = (o.Gs || Srv.Dedicated) ? GsQ : ClientQ;
            if (q.Count > 0)
            {
                var m = q.Peek();
                size = (uint)m.Value.Length; type = m.Key;
                if (cubDest < size || (size > 0 && dest == IntPtr.Zero)) result = 2;   // k_EGCResultBufferTooSmall
                else
                {
                    if (size > 0) Marshal.Copy(m.Value, 0, dest, (int)size);
                    q.Dequeue();
                    result = 0;
                    Record("recv", type & 0x7FFFFFFF, (type & ProtoMask) != 0, m.Value, size);
                    Log.W("GC Retrieve type=" + (type & 0x7FFFFFFF) + " size=" + size);
                }
            }
        }
        if (pSize != IntPtr.Zero) Marshal.WriteInt32(pSize, (int)size);
        if (pType != IntPtr.Zero) Marshal.WriteInt32(pType, (int)type);
        return result;
    }

    private static void Extract(uint expected, byte[] src, out byte[] body, out ulong job)
    {
        job = InvalidJob; body = src;
        if (src.Length < 8) return;
        var emb = BitConverter.ToUInt32(src, 0) & 0x7FFFFFFF;
        var hl = BitConverter.ToUInt32(src, 4);
        var off = 8UL + hl;
        if (emb != expected || off > (ulong)src.Length) return;
        if (hl > 0)
        {
            var hdr = new byte[hl]; Array.Copy(src, 8, hdr, 0, hl);
            ReadFixed64(hdr, 10, out job);
        }
        body = new byte[src.Length - (int)off];
        Array.Copy(src, (int)off, body, 0, body.Length);
    }

    private static byte[] Build(uint type, byte[] body, ulong job)
    {
        var hdr = new List<byte>();
        if (job != InvalidJob) { WVar(hdr, (11UL << 3) | 1UL); hdr.AddRange(BitConverter.GetBytes(job)); }
        var pkt = new byte[8 + hdr.Count + body.Length];
        BitConverter.GetBytes(type | ProtoMask).CopyTo(pkt, 0);
        BitConverter.GetBytes(hdr.Count).CopyTo(pkt, 4);
        hdr.CopyTo(pkt, 8);
        body.CopyTo(pkt, 8 + hdr.Count);
        return pkt;
    }

    private static void WVar(List<byte> d, ulong v) { while (v >= 0x80) { d.Add((byte)(v | 0x80)); v >>= 7; } d.Add((byte)v); }

    private static bool RVar(byte[] s, ref int i, out ulong v)
    {
        v = 0; var sh = 0;
        while (i < s.Length && sh < 64) { var c = s[i++]; v |= (ulong)(c & 0x7F) << sh; if ((c & 0x80) == 0) return true; sh += 7; }
        return false;
    }

    private static bool ReadFixed64(byte[] s, int field, out ulong value)
    {
        value = InvalidJob; var i = 0;
        while (i < s.Length)
        {
            if (!RVar(s, ref i, out var tag)) return false;
            var f = (int)(tag >> 3); var w = (int)(tag & 7);
            if (w == 1) { if (i + 8 > s.Length) return false; var v = BitConverter.ToUInt64(s, i); i += 8; if (f == field) { value = v; return true; } }
            else if (w == 0) { if (!RVar(s, ref i, out _)) return false; }
            else if (w == 2) { if (!RVar(s, ref i, out var len)) return false; i += (int)len; if (i > s.Length) return false; }
            else if (w == 5) { i += 4; if (i > s.Length) return false; }
            else return false;
        }
        return false;
    }
}
