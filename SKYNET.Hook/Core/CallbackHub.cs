using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// The two callback queues behind the fake steamclient's Steam_BGetCallback (client pipes and the game-server pipe) and the result store behind
/// Steam_GetAPICallResult / ISteamUtils::GetAPICallResult. Registration, dispatch and call-result matching are done by the original steam_api64.dll
/// (CCallbackMgr): modules only Post callbacks and Complete calls.
/// </summary>
internal static class Hub
{
    public sealed class Pending { public int Id; public byte[] Data = null!; }

    private static readonly ConcurrentQueue<Pending> ClientQ = new ConcurrentQueue<Pending>();
    private static readonly ConcurrentQueue<Pending> GsQ = new ConcurrentQueue<Pending>();
    private static int _cn, _gn;                                 // queue depths (ConcurrentQueue.Count is O(n))
    private const int Cap = 4096, CapNoPipe = 64;

    /// <summary>Set by the ISteamClient overrides when the game creates its pipes. A queue nobody ever drains (the client queue of a dedicated process) keeps only a few entries.</summary>
    public static volatile bool ClientPipe, GsPipe;
    /// <summary>The user handle ConnectToGlobalUser handed out (ISteamUser::GetHSteamUser and CallbackMsg_t.m_hSteamUser return it).</summary>
    public static volatile int ClientUser = 1;
    public static long QMax, QDrop, QNoReader;

    private const int CallCompleted = 703;

    /// <summary>Queues a plain callback for the game (client queue, or the game-server queue with gs = true).</summary>
    public static void Post(int id, byte[] data, bool gs = false) => Enqueue(id, data, gs, false);

    private static void Enqueue(int id, byte[] data, bool gs, bool force)
    {
        var pipe = gs ? GsPipe : ClientPipe;
        var depth = gs ? Interlocked.Increment(ref _gn) : Interlocked.Increment(ref _cn);
        if (!force && depth > (pipe ? Cap : CapNoPipe))
        {
            if (gs) Interlocked.Decrement(ref _gn); else Interlocked.Decrement(ref _cn);
            if (pipe) { if (Interlocked.Increment(ref QDrop) == 1) Log.W("SHIM-WARN callback queue full (" + (gs ? "GS" : "client") + "), dropping the newest (id " + id + ")"); }
            else Interlocked.Increment(ref QNoReader);
            return;
        }
        if (depth > QMax) QMax = depth;
        (gs ? GsQ : ClientQ).Enqueue(new Pending { Id = id, Data = data });
    }

    public static bool TryDequeue(bool gs, out Pending p)
    {
        if ((gs ? GsQ : ClientQ).TryDequeue(out p!)) { if (gs) Interlocked.Decrement(ref _gn); else Interlocked.Decrement(ref _cn); return true; }
        return false;
    }

    /// <summary>Drops everything queued for the game-server pipe (the game released it: a later local game server starts clean). Returns the number dropped.</summary>
    public static int ClearGs() { var n = 0; while (GsQ.TryDequeue(out _)) { Interlocked.Decrement(ref _gn); n++; } return n; }

    // ---- SteamAPICall_t results (CCallResult delivery through 703 + Steam_GetAPICallResult, and ISteamUtils polling) ----
    private sealed class Done { public int Id; public byte[] Data = null!; public int Tick = Environment.TickCount; }
    private static readonly object L = new object();
    private static readonly Dictionary<ulong, Done> Completed = new Dictionary<ulong, Done>();
    private static long _call = 0x5A00000000L;
    private const ulong GsCallBit = 1UL << 40;

    /// <summary>A new call handle; the game-server bit routes its completion to the game-server queue (Valve's CCallbackMgr dispatches 703 only to registrations of the same side).</summary>
    public static ulong NewCall(bool gs = false) => (ulong)Interlocked.Increment(ref _call) | (gs ? GsCallBit : 0);

    /// <summary>Complete an async call: its result becomes fetchable and SteamAPICallCompleted_t is queued; the original dispatcher matches it to the game's CCallResult and calls Steam_GetAPICallResult.</summary>
    public static void CompleteCall(ulong call, int id, byte[] data)
    {
        lock (L)
        {
            Completed[call] = new Done { Id = id, Data = data };
            if (Completed.Count > 256)   // results are read right after completion: drop the ones nobody asked for in 10 minutes
            {
                var now = Environment.TickCount;
                foreach (var k in Completed.Where(c => unchecked(now - c.Value.Tick) > 600000).Select(c => c.Key).ToList()) Completed.Remove(k);
            }
        }
        var b = new byte[16];   // SteamAPICallCompleted_t { u64 m_hAsyncCall; i32 m_iCallback; u32 m_cubParam }
        BitConverter.GetBytes(call).CopyTo(b, 0); BitConverter.GetBytes(id).CopyTo(b, 8); BitConverter.GetBytes((uint)data.Length).CopyTo(b, 12);
        Enqueue(CallCompleted, b, (call & GsCallBit) != 0, true);
    }

    public static bool IsCallCompleted(ulong call, out bool failed) { failed = false; lock (L) return Completed.ContainsKey(call); }

    public static bool GetCallResult(ulong call, IntPtr buf, int size, int expected, out bool failed)
    {
        failed = false;
        lock (L)
        {
            if (!Completed.TryGetValue(call, out var d)) return false;
            if (expected != 0 && expected != d.Id) { Log.W("GetAPICallResult: expected " + expected + " but call has " + d.Id); return false; }
            var n = Math.Min(size, d.Data.Length);
            if (buf != IntPtr.Zero && n > 0) Marshal.Copy(d.Data, 0, buf, n);
            if (buf != IntPtr.Zero) for (var i = n; i < size; i++) Marshal.WriteByte(buf, i, 0);   // a result struct larger than what was posted reads zeros
            return true;
        }
    }

    // ================= legacy registry/dispatch: used only while the export-patch mechanism (Hooks) is active; removed by the switch commit =================
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RunD(IntPtr self, IntPtr pv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RunResD(IntPtr self, IntPtr pv, byte ioFail, ulong call);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SizeD(IntPtr self);
    private sealed class Reg { public IntPtr P; public int Id; public bool Gs, Result; public ulong Call; }
    private static readonly List<Reg> Regs = new List<Reg>();
    private static readonly Dictionary<IntPtr, Delegate> Cache = new Dictionary<IntPtr, Delegate>();

    public static void Register(IntPtr p, int id)
    {
        if (p == IntPtr.Zero) return;
        var flags = Marshal.ReadByte(p, 8);
        Marshal.WriteByte(p, 8, (byte)(flags | 0x01));
        Marshal.WriteInt32(p, 12, id);
        var gs = (flags & 0x02) != 0;
        lock (L) { Regs.RemoveAll(r => r.P == p && !r.Result); Regs.Add(new Reg { P = p, Id = id, Gs = gs }); }
        Log.W("RegisterCallback id=" + id + (gs ? " [GS]" : " [client]") + " ptr=0x" + ((long)p).ToString("X"));
    }

    public static void RegisterResult(IntPtr p, ulong call)
    {
        if (p == IntPtr.Zero) return;
        var flags = Marshal.ReadByte(p, 8); var id = Marshal.ReadInt32(p, 12);
        lock (L) Regs.Add(new Reg { P = p, Id = id, Gs = (flags & 0x02) != 0, Result = true, Call = call });
        Log.W("RegisterCallResult call=" + call + " id=" + id);
    }

    public static void Unregister(IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        try { Marshal.WriteByte(p, 8, (byte)(Marshal.ReadByte(p, 8) & ~0x01)); } catch { }
        lock (L) { Regs.RemoveAll(r => r.P == p && !r.Result); }
    }

    public static void UnregisterResult(IntPtr p, ulong call) { lock (L) Regs.RemoveAll(r => r.P == p && r.Result && (call == 0 || r.Call == call)); }

    private static void DeliverCallResults(bool gs)
    {
        var todo = new List<Tuple<Reg, Done>>();
        lock (L)
            foreach (var r in Regs.Where(r => r.Result && r.Gs == gs).ToArray())
                if (Completed.TryGetValue(r.Call, out var d)) { todo.Add(Tuple.Create(r, d)); Regs.Remove(r); }
        foreach (var t in todo)
        {
            var r = t.Item1; var d = t.Item2; IntPtr buf = IntPtr.Zero;
            try
            {
                var size = Fn<SizeD>(r.P, 2)(r.P);
                var cap = Math.Max(Math.Max(size, d.Data.Length), 64);
                buf = Marshal.AllocHGlobal(cap);
                for (var i = 0; i < cap; i += 8) Marshal.WriteInt64(buf, i, 0);
                Marshal.Copy(d.Data, 0, buf, d.Data.Length);
                Fn<RunResD>(r.P, 0)(r.P, buf, 0, r.Call);
                Log.W("call result delivered call=" + r.Call + " id=" + d.Id);
            }
            catch (Exception ex) { Log.W("call result delivery call=" + r.Call + " fault: " + ex.Message); }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
        }
    }

    /// <summary>Called from the patched SteamAPI_RunCallbacks / SteamGameServer_RunCallbacks, i.e. on the game's thread.</summary>
    public static void Run(bool gs)
    {
        DeliverCallResults(gs);
        var batch = new List<Pending>();
        while (TryDequeue(gs, out var q)) if (q.Id != CallCompleted) batch.Add(q);
        foreach (var p in batch)
        {
            Reg[] targets;
            lock (L) targets = Regs.Where(r => !r.Result && r.Id == p.Id && r.Gs == gs).ToArray();
            foreach (var r in targets)
            {
                IntPtr buf = IntPtr.Zero;
                try
                {
                    var size = Fn<SizeD>(r.P, 2)(r.P);
                    var cap = Math.Max(Math.Max(size, p.Data.Length), 64);
                    buf = Marshal.AllocHGlobal(cap);
                    for (var i = 0; i < cap; i += 8) Marshal.WriteInt64(buf, i, 0);
                    Marshal.Copy(p.Data, 0, buf, p.Data.Length);
                    Fn<RunD>(r.P, 1)(r.P, buf);
                }
                catch (Exception ex) { Log.W("callback delivery id=" + p.Id + " fault: " + ex.Message); }
                finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            }
        }
    }

    private static T Fn<T>(IntPtr obj, int slot) where T : class
    {
        var f = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * 8);
        lock (Cache)
        {
            if (Cache.TryGetValue(f, out var d) && d is T t) return t;
            var nd = Marshal.GetDelegateForFunctionPointer(f, typeof(T));
            Cache[f] = nd;
            return (T)(object)nd;
        }
    }

    public static byte[] Persona(ulong id, int flags)
    {
        var b = new byte[16];
        BitConverter.GetBytes(id).CopyTo(b, 0);
        BitConverter.GetBytes(flags).CopyTo(b, 8);
        return b;
    }
}
