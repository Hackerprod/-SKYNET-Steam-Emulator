using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// `mms`: ISteamMatchmakingServers003 through the native vtable with a fake server list: filters (gamedir, secure=1 ignored, a group), the 380-byte gameserveritem_t,
/// the responses called on the thread that pumps (not on the worker), ReleaseRequest, PingServer found / not found, an empty Internet list.
/// </summary>
internal static class MatchmakingServers
{
    private delegate long Native(IntPtr fn, long a, long b, long c, long d, long e, long f, long g, long h);
    private static readonly Native Calli = MakeCalli();

    private static Native MakeCalli()
    {
        var args = new[] { typeof(IntPtr), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) };
        var dm = new System.Reflection.Emit.DynamicMethod("calli", typeof(long), args, typeof(MatchmakingServers).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 1; i < 9; i++) il.Emit(System.Reflection.Emit.OpCodes.Ldarg, i);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, typeof(long), new[] { typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long), typeof(long) });
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Native)dm.CreateDelegate(typeof(Native));
    }

    private static int _bad;
    private static void Check(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("mms FAIL: " + what); } }

    private static long Call(IntPtr obj, int slot, long a = 0, long b = 0, long c = 0, long d = 0) =>
        Calli(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * 8), (long)obj, a, b, c, d, 0, 0, 0);

    private static readonly List<string> Log = new List<string>();
    private static int _listenerThread;
    private static readonly List<Delegate> Keep = new List<Delegate>();

    /// <summary>A C++-looking response object: a vtable of managed thunks that record what the hook calls.</summary>
    private static IntPtr Response(bool ping)
    {
        var vt = Marshal.AllocHGlobal(24);
        var obj = Marshal.AllocHGlobal(8);
        Marshal.WriteIntPtr(obj, vt);
        if (ping)
        {
            var d0 = new SteamMatchmakingServers.V2((self, item) => { Log.Add("ping-ok:" + Marshal.ReadInt16(item, 0) + ":" + (ulong)Marshal.ReadInt64(item, 364)); });
            var d1 = new SteamMatchmakingServers.V1(self => Log.Add("ping-failed"));
            Keep.Add(d0); Keep.Add(d1);
            Marshal.WriteIntPtr(vt, 0, Marshal.GetFunctionPointerForDelegate(d0)); Marshal.WriteIntPtr(vt, 8, Marshal.GetFunctionPointerForDelegate(d1)); Marshal.WriteIntPtr(vt, 16, IntPtr.Zero);
        }
        else
        {
            var d0 = new SteamMatchmakingServers.V3((self, h, i) => { if (Environment.CurrentManagedThreadId != _listenerThread) Log.Add("WRONG-THREAD"); Log.Add("responded:" + i + "@" + (long)h); });
            var d1 = new SteamMatchmakingServers.V3((self, h, i) => Log.Add("failed:" + i));
            var d2 = new SteamMatchmakingServers.V3((self, h, i) => Log.Add("complete:" + i));
            Keep.Add(d0); Keep.Add(d1); Keep.Add(d2);
            Marshal.WriteIntPtr(vt, 0, Marshal.GetFunctionPointerForDelegate(d0)); Marshal.WriteIntPtr(vt, 8, Marshal.GetFunctionPointerForDelegate(d1)); Marshal.WriteIntPtr(vt, 16, Marshal.GetFunctionPointerForDelegate(d2));
        }
        return obj;
    }

    private static void Pair(IntPtr first, int i, string k, string v)
    {
        for (var o = 0; o < 512; o++) Marshal.WriteByte(first, i * 512 + o, 0);
        var kb = Encoding.UTF8.GetBytes(k); var vb = Encoding.UTF8.GetBytes(v);
        Marshal.Copy(kb, 0, first + i * 512, kb.Length); Marshal.Copy(vb, 0, first + i * 512 + 256, vb.Length);
    }

    private static Dictionary<string, object> Server(ulong id, string name, string dir, int players, uint ip, int port) => new Dictionary<string, object>
    {
        ["SteamId"] = id, ["AppId"] = 480, ["IP"] = ip, ["Port"] = port, ["QueryPort"] = port + 1, ["ModDir"] = dir, ["MapName"] = "MilkyWay", ["Description"] = "Spacewar", ["ServerName"] = name,
        ["MaxPlayers"] = 4, ["BotPlayers"] = 0, ["VersionString"] = "1.0.0.0", ["GameTags"] = "", ["Secure"] = 0, ["LoggedOn"] = true, ["AdvertiseActive"] = true,
        ["Players"] = Enumerable.Range(0, players).Select(i => (object)new Dictionary<string, object> { ["SteamId"] = (ulong)(100 + i), ["Name"] = "p" + i }).ToList(),
    };

    private static void WaitFor(Func<bool> done) { var end = Environment.TickCount + 3000; while (!done() && Environment.TickCount < end) Thread.Sleep(5); }

    /// <summary>Pumps (as the game thread does in Steam_BGetCallback) until the response log has n entries.</summary>
    private static void PumpUntil(int n)
    {
        var end = Environment.TickCount + 3000;
        while (Log.Count < n && Environment.TickCount < end) { if (SteamMatchmakingServers.HasWork) SteamMatchmakingServers.Pump(); Thread.Sleep(5); }
    }

    public static int Run()
    {
        _bad = 0; Log.Clear(); _listenerThread = Environment.CurrentManagedThreadId;
        var mms = Factory.Get("SteamMatchMakingServers003", false);
        Check(mms != IntPtr.Zero, "SteamMatchMakingServers003 object");
        var gsA = (1UL << 56) | (3UL << 52) | (1UL << 32) | 0x1111UL; var gsB = gsA + 1; var gsC = gsA + 2;
        var ipA = (10u << 24) | 5; var ipB = (10u << 24) | 6;
        SteamMatchmakingServers.Source = app => new List<object> { Server(gsA, "Zed", "spacewar", 2, ipA, 27015), Server(gsB, "Alpha", "spacewar", 0, ipB, 27015), Server(gsC, "Other", "othergame", 1, ipB, 27020) };

        var filters = Marshal.AllocHGlobal(512 * 2); Pair(filters, 0, "gamedir", "spacewar"); Pair(filters, 1, "secure", "1");
        var ppch = Marshal.AllocHGlobal(8); Marshal.WriteIntPtr(ppch, filters);
        var resp = Response(false);
        var h = Call(mms, 0, 480, (long)ppch, 2, (long)resp);
        Check(h != 0, "RequestInternetServerList returns a handle");
        WaitFor(() => SteamMatchmakingServers.HasWork);
        Check(Log.Count == 0, "nothing is called on the worker thread");
        PumpUntil(3);
        Check(Log.SequenceEqual(new[] { "responded:0@" + h, "responded:1@" + h, "complete:0" }), "two spacewar servers (secure=1 ignored, other game filtered), sorted by name, then RefreshComplete(responded): " + string.Join(",", Log));
        var p0 = (IntPtr)Call(mms, 7, h, 0); var p1 = (IntPtr)Call(mms, 7, h, 1);
        Check(p0 != IntPtr.Zero && p1 != IntPtr.Zero && Call(mms, 7, h, 2) == 0 && Call(mms, 7, 9999, 0) == 0, "GetServerDetails: items 0 and 1, nothing else");
        Check(Encoding.UTF8.GetString(BitConverter.GetBytes(Marshal.ReadInt64(p0, 172)), 0, 5) == "Alpha" && (ulong)Marshal.ReadInt64(p0, 364) == gsB && Marshal.ReadInt16(p0, 0) == 27015 && Marshal.ReadInt32(p0, 4) == (int)ipB && Marshal.ReadInt32(p0, 144) == 480 && Marshal.ReadInt32(p0, 148) == 0 && Marshal.ReadInt32(p0, 152) == 4, "item 0 = Alpha: name @172, steamid @364, port, ip, app, players, max");
        Check(Marshal.ReadInt32(p1, 148) == 2 && Marshal.ReadByte(p1, 14) == (byte)'s' && Marshal.ReadInt32(p1, 372) == 0 && Marshal.ReadInt32(p1, 376) == 0 && Marshal.ReadInt32(p1, 168) == 1000000, "item 1 = Zed: 2 players, gamedir @14, friend counts zero, version 1.0.0.0 -> 1000000");

        Call(mms, 6, h);
        Check(Call(mms, 7, h, 0) == 0, "ReleaseRequest frees the request");
        Log.Clear();

        // LAN: same list, no filters, three servers; the other game is filtered by the game itself
        var h2 = Call(mms, 1, 480, (long)resp);
        PumpUntil(4);
        Check(Log.Count == 4 && Log[3] == "complete:0", "LAN list: three servers + complete: " + string.Join(",", Log));
        Call(mms, 6, h2); Log.Clear();

        // release before the responses run: nothing is called
        var h3 = Call(mms, 1, 480, (long)resp);
        WaitFor(() => SteamMatchmakingServers.HasWork); Call(mms, 6, h3); Thread.Sleep(100); SteamMatchmakingServers.Pump();
        Check(Log.Count == 0, "a released request gets no callbacks");

        // empty Internet list
        SteamMatchmakingServers.Source = app => new List<object>();
        var h4 = Call(mms, 0, 480, 0, 0, (long)resp);
        PumpUntil(1);
        Check(Log.SequenceEqual(new[] { "complete:2" }), "empty Internet list: RefreshComplete(eNoServersListedOnMasterServer): " + string.Join(",", Log));
        Call(mms, 6, h4); Log.Clear();

        // failing server
        SteamMatchmakingServers.Source = app => null;
        var h5 = Call(mms, 0, 480, 0, 0, (long)resp);
        PumpUntil(1);
        Check(Log.SequenceEqual(new[] { "complete:1" }), "list call failed: RefreshComplete(eServerFailedToRespond): " + string.Join(",", Log));
        Call(mms, 6, h5); Log.Clear();

        // ping by game port and by query port, and a miss
        SteamMatchmakingServers.Source = app => new List<object> { Server(gsA, "Zed", "spacewar", 2, ipA, 27015) };
        var pr = Response(true);
        Check(Call(mms, 13, ipA, 27015, (long)pr) > 0, "PingServer returns a query handle");
        PumpUntil(1);
        Check(Log.SequenceEqual(new[] { "ping-ok:27015:" + gsA }), "ping by game port -> ServerResponded with the SteamID: " + string.Join(",", Log));
        Log.Clear();
        Call(mms, 13, ipA, 27016, (long)pr);
        PumpUntil(1);
        Check(Log.SequenceEqual(new[] { "ping-ok:27015:" + gsA }), "ping by query port: " + string.Join(",", Log));
        Log.Clear();
        Call(mms, 13, ipB, 27015, (long)pr);
        PumpUntil(1);
        Check(Log.SequenceEqual(new[] { "ping-failed" }), "ping of an unknown address -> ServerFailedToRespond: " + string.Join(",", Log));
        Check(Net.Endpoints.TryGetValue(gsA, out var ep) && ep.Ip == ipA && ep.Port == 27015, "the browser remembers where the game server is (what GetConnectionInfo reports)");
        Console.WriteLine("mms: server browser through the vtable, " + _bad + " problems");
        return _bad == 0 ? 0 : 1;
    }
}
