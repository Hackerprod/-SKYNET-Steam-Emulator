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
    public static string Depth => Volatile.Read(ref _cn) + "/" + Volatile.Read(ref _gn);   // client/GS queue depth now
    private const int HardCap = 16384;                        // 703 (call completed) is never dropped by the normal cap, only by this ceiling

    private const int CallCompleted = 703;

    /// <summary>Queues a plain callback for the game (client queue, or the game-server queue with gs = true).</summary>
    public static void Post(int id, byte[] data, bool gs = false) { if (UgcTrace.On) UgcTrace.Callback("callback", id, data?.Length ?? 0); Enqueue(id, data, gs, false); }

    private static void Enqueue(int id, byte[] data, bool gs, bool force)
    {
        // The small cap applies only to a queue that provably has no reader: the OTHER pipe exists and this one does not (the client queue of a dedicated
        // process; the GS queue of a client without a local game). Before any pipe exists (Session.Start runs from CreateInterface, before CreateSteamPipe) the normal cap holds.
        var pipe = gs ? (GsPipe || !ClientPipe) : (ClientPipe || !GsPipe);
        var depth = gs ? Interlocked.Increment(ref _gn) : Interlocked.Increment(ref _cn);
        if (force ? depth > HardCap : depth > (pipe ? Cap : CapNoPipe))
        {
            if (gs) Interlocked.Decrement(ref _gn); else Interlocked.Decrement(ref _cn);
            if (pipe) { if (Interlocked.Increment(ref QDrop) == 1) Log.W(DiagMarkers.ShimWarn + " callback queue full (" + (gs ? "GS" : "client") + "), dropping the newest (id " + id + ")"); }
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
        if (UgcTrace.On) UgcTrace.Callback("call result", id, data?.Length ?? 0, call);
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

    public static byte[] Persona(ulong id, int flags)
    {
        var b = new byte[16];
        BitConverter.GetBytes(id).CopyTo(b, 0);
        BitConverter.GetBytes(flags).CopyTo(b, 8);
        return b;
    }
}
