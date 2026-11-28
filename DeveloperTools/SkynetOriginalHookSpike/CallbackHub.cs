using System.Runtime.InteropServices;

namespace SKYNET.OrigSpike;

/// <summary>
/// Our own callback registry + queue (the original steam_api64 dispatch needs a live steamclient, so its
/// RegisterCallback/RunCallbacks are replaced). Layout facts as in steam_api\Callback\CallbackBaseInvoker.cs
/// (x64 CCallbackBase: vptr, u8 flags @8, i32 iCallback @12; MSVC vtable: slot0 Run(pv,ioFail,call), slot1 Run(pv), slot2 GetCallbackSizeBytes).
/// </summary>
internal static class Hub
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RunD(IntPtr self, IntPtr pv);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void RunResD(IntPtr self, IntPtr pv, byte ioFail, ulong call);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SizeD(IntPtr self);

    private sealed class Reg { public IntPtr P; public int Id; public bool Gs, Result; public ulong Call; }
    private sealed class Pending { public int Id; public byte[] Data = null!; public bool Gs; }

    private static readonly object L = new object();
    private static readonly List<Reg> Regs = new List<Reg>();
    private static readonly Queue<Pending> Queue = new Queue<Pending>();
    private static readonly Dictionary<IntPtr, Delegate> Cache = new Dictionary<IntPtr, Delegate>();

    public static int RegisteredTotal, UnregisteredTotal, DeliveredTotal, PostedTotal, RunCallbacksCalls, DeliveryFaults;
    public static readonly Dictionary<int, int> Delivered = new Dictionary<int, int>();
    public static readonly Dictionary<int, int> RegisteredById = new Dictionary<int, int>();

    public static void Register(IntPtr p, int id)
    {
        if (p == IntPtr.Zero) return;
        var flags = Marshal.ReadByte(p, 8);
        Marshal.WriteByte(p, 8, (byte)(flags | 0x01));   // k_ECallbackFlagsRegistered
        Marshal.WriteInt32(p, 12, id);
        var gs = (flags & 0x02) != 0;
        lock (L)
        {
            Regs.RemoveAll(r => r.P == p && !r.Result);
            Regs.Add(new Reg { P = p, Id = id, Gs = gs });
            RegisteredTotal++;
            RegisteredById[id] = (RegisteredById.TryGetValue(id, out var n) ? n : 0) + 1;
        }
        Log.W("RegisterCallback id=" + id + (gs ? " [GS]" : " [client]") + " ptr=0x" + ((long)p).ToString("X"));
    }

    public static void RegisterResult(IntPtr p, ulong call)
    {
        if (p == IntPtr.Zero) return;
        var flags = Marshal.ReadByte(p, 8);
        var id = Marshal.ReadInt32(p, 12);
        lock (L) Regs.Add(new Reg { P = p, Id = id, Gs = (flags & 0x02) != 0, Result = true, Call = call });
        Log.W("RegisterCallResult call=" + call + " id=" + id);
    }

    public static void Unregister(IntPtr p)
    {
        if (p == IntPtr.Zero) return;
        try { Marshal.WriteByte(p, 8, (byte)(Marshal.ReadByte(p, 8) & ~0x01)); } catch { }
        lock (L) { UnregisteredTotal += Regs.RemoveAll(r => r.P == p && !r.Result); }
    }

    public static void UnregisterResult(IntPtr p, ulong call)
    {
        lock (L) Regs.RemoveAll(r => r.P == p && r.Result && (call == 0 || r.Call == call));
    }

    // ---- SteamAPICall_t results (ISteamUtils polling and RegisterCallResult delivery) ----
    private sealed class Done { public int Id; public byte[] Data = null!; }
    private static readonly Dictionary<ulong, Done> Completed = new Dictionary<ulong, Done>();
    private static long _call = 0x5A00000000L;

    public static ulong NewCall() => (ulong)Interlocked.Increment(ref _call);

    /// <summary>Complete an async call: it becomes pollable and is handed to the registered call result (delivered on the game thread).</summary>
    public static void CompleteCall(ulong call, int id, byte[] data)
    {
        lock (L) Completed[call] = new Done { Id = id, Data = data };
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
            return true;
        }
    }

    private static void DeliverCallResults(bool gs)
    {
        var todo = new List<Tuple<Reg, Done>>();
        lock (L)
        {
            foreach (var r in Regs.Where(r => r.Result && r.Gs == gs).ToArray())
                if (Completed.TryGetValue(r.Call, out var d)) { todo.Add(Tuple.Create(r, d)); Regs.Remove(r); }
        }
        foreach (var t in todo)
        {
            var r = t.Item1; var d = t.Item2;
            IntPtr buf = IntPtr.Zero;
            try
            {
                var size = Fn<SizeD>(r.P, 2)(r.P);
                var cap = Math.Max(Math.Max(size, d.Data.Length), 64);
                buf = Marshal.AllocHGlobal(cap);
                for (var i = 0; i < cap; i += 8) Marshal.WriteInt64(buf, i, 0);
                Marshal.Copy(d.Data, 0, buf, d.Data.Length);
                Fn<RunResD>(r.P, 0)(r.P, buf, 0, r.Call);
                lock (L) { DeliveredTotal++; Delivered[d.Id] = (Delivered.TryGetValue(d.Id, out var n) ? n : 0) + 1; }
                Log.W("call result delivered call=" + r.Call + " id=" + d.Id);
            }
            catch (Exception ex) { DeliveryFaults++; Log.W("call result delivery call=" + r.Call + " fault: " + ex.Message); }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
        }
    }

    public static bool HasRegistration(int id) { lock (L) return Regs.Any(r => r.Id == id && !r.Result); }

    public static void Post(int id, byte[] data, bool gs = false)
    {
        lock (L) { Queue.Enqueue(new Pending { Id = id, Data = data, Gs = gs }); PostedTotal++; }
    }

    /// <summary>Called from the hooked SteamAPI_RunCallbacks / SteamGameServer_RunCallbacks, i.e. on the game's thread.</summary>
    public static void Run(bool gs)
    {
        if (!gs) RunCallbacksCalls++;
        DeliverCallResults(gs);
        List<Pending> batch;
        lock (L)
        {
            batch = new List<Pending>();
            var keep = new Queue<Pending>();
            while (Queue.Count > 0) { var p = Queue.Dequeue(); if (p.Gs == gs) batch.Add(p); else keep.Enqueue(p); }
            while (keep.Count > 0) Queue.Enqueue(keep.Dequeue());
        }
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
                    buf = Marshal.AllocHGlobal(Math.Max(Math.Max(size, p.Data.Length), 64));
                    for (var i = 0; i < Math.Max(Math.Max(size, p.Data.Length), 64); i += 8) Marshal.WriteInt64(buf, i, 0);
                    Marshal.Copy(p.Data, 0, buf, p.Data.Length);
                    Fn<RunD>(r.P, 1)(r.P, buf);
                    lock (L) { DeliveredTotal++; Delivered[p.Id] = (Delivered.TryGetValue(p.Id, out var n) ? n : 0) + 1; }
                }
                catch (Exception ex) { DeliveryFaults++; Log.W("callback delivery id=" + p.Id + " fault: " + ex.Message); }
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
