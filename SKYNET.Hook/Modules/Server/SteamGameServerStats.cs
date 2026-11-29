using System.Globalization;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamGameServerStats (SteamGameServerStats001), following the legacy SteamGameServerStats (tag legacy-steam-api): a game server reads and writes the stats and
/// achievements of the users connected to it, through the unauthenticated server endpoints GET / PUT api/gameservers/stats/users/{steamId} (one document per user,
/// shared with the client-side stats; the PUT replaces the whole document).
///  - Values live in memory per user. Floats are stored as their IEEE-754 bits in the uint32 Data, exactly like the client module reads them (a numeric cast would
///    corrupt the shared document). UpdateUserAvgRateStat stores count / seconds of this session only (no hidden accumulators, as the legacy).
///  - RequestUserStats / StoreUserStats are call results on the game-server queue: GSStatsReceived_t (1800) and GSStatsStored_t (1801), 12 bytes with pack 4
///    (eResult i32 @0, steamID u64 @4); eResult OK, or Fail when the server call failed. The HTTP runs on one worker thread.
///  - A store first loads the server copy of a user this process never loaded (the PUT replaces the whole document) and puts the local changes on top.
/// r[0] = this; CSteamID by value = one register; a float argument is its IEEE bits in r[3], the double of UpdateUserAvgRateStat its bits in r[4].
/// </summary>
internal static class SteamGameServerStats
{
    private sealed class Ach { public bool Earned; public DateTime Date; public uint Prog, Max; }
    private sealed class User
    {
        public bool Loaded;
        public Dictionary<string, uint> Stats = new Dictionary<string, uint>(StringComparer.Ordinal);
        public Dictionary<string, Ach> Achs = new Dictionary<string, Ach>(StringComparer.Ordinal);
        public HashSet<string> DirtyStats = new HashSet<string>(), DirtyAchs = new HashSet<string>();
    }

    private static readonly object L = new object();
    private static readonly Dictionary<ulong, User> Users = new Dictionary<ulong, User>();
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Work = new System.Collections.Concurrent.BlockingCollection<Action>();
    private static int _started;

    /// <summary>The server round trip (method, path, body -> parsed JSON or null); a self-test replaces it.</summary>
    internal static Func<string, string, object?, object?> Server = (method, path, body) =>
    {
        var t = Srv.Send(method, path, body, 8000, out var st);
        if (t == null || st / 100 != 2) { Log.W("[GSStats] " + method + " " + path + " -> HTTP " + st); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    };

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (!gs) return null;   // server-side stats: the call results complete on the game-server queue
        switch (row.Name)
        {
            case "RequestUserStats": return (o, r) => Request((ulong)r[1]);
            case "GetUserStatFloat": return (o, r) => GetStat((ulong)r[1], N.ReadStr(r[2]), true, (IntPtr)r[3]) ? 1 : 0;
            case "GetUserStatInt32": return (o, r) => GetStat((ulong)r[1], N.ReadStr(r[2]), false, (IntPtr)r[3]) ? 1 : 0;
            case "GetUserAchievement": return (o, r) => GetAch((ulong)r[1], N.ReadStr(r[2]), (IntPtr)r[3]);
            case "SetUserStatFloat": return (o, r) => SetFloat((ulong)r[1], N.ReadStr(r[2]), BitConverter.ToSingle(BitConverter.GetBytes((int)r[3]), 0)) ? 1 : 0;
            case "SetUserStatInt32": return (o, r) => Set((ulong)r[1], N.ReadStr(r[2]), (uint)Math.Max(0, (int)r[3])) ? 1 : 0;
            case "UpdateUserAvgRateStat": return (o, r) => AvgRate((ulong)r[1], N.ReadStr(r[2]), BitConverter.ToSingle(BitConverter.GetBytes((int)r[3]), 0), BitConverter.Int64BitsToDouble(r[4])) ? 1 : 0;
            case "SetUserAchievement": return (o, r) => SetAch((ulong)r[1], N.ReadStr(r[2]), true);
            case "ClearUserAchievement": return (o, r) => SetAch((ulong)r[1], N.ReadStr(r[2]), false);
            case "StoreUserStats": return (o, r) => Store((ulong)r[1]);
        }
        return null;
    }

    private static uint Bits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0);

    /// <summary>The client module's compatibility rule: old documents stored a numeric cast (a denormal pattern) instead of the float bits.</summary>
    private static float Unbits(uint v) => v != 0 && (v & 0x7F800000u) == 0 ? v : BitConverter.ToSingle(BitConverter.GetBytes(v), 0);

    private static User U(ulong id) { if (!Users.TryGetValue(id, out var u)) Users[id] = u = new User(); return u; }

    private static bool GetStat(ulong id, string name, bool isFloat, IntPtr dest)
    {
        uint v = 0; bool ok;
        lock (L) ok = Users.TryGetValue(id, out var u) && u.Stats.TryGetValue(name, out v);
        if (dest != IntPtr.Zero) Marshal.WriteInt32(dest, isFloat ? (int)Bits(Unbits(v)) : (int)v);
        return ok;
    }

    private static bool Set(ulong id, string name, uint v)
    {
        if (name.Length == 0) return false;
        lock (L) { var u = U(id); u.Stats[name] = v; u.DirtyStats.Add(name); }
        return true;
    }

    private static bool SetFloat(ulong id, string name, float v) => !float.IsNaN(v) && !float.IsInfinity(v) && Set(id, name, Bits(v));

    private static bool AvgRate(ulong id, string name, float count, double seconds)
    {
        if (name.Length == 0 || float.IsNaN(count) || float.IsInfinity(count) || double.IsNaN(seconds) || seconds <= 0) return false;
        return SetFloat(id, name, (float)(count / seconds));
    }

    private static long GetAch(ulong id, string name, IntPtr dest)
    {
        bool earned; lock (L) earned = Users.TryGetValue(id, out var u) && u.Achs.TryGetValue(name, out var a) && a.Earned;
        if (dest != IntPtr.Zero) Marshal.WriteByte(dest, (byte)(earned ? 1 : 0));
        return 1;   // the legacy answers true even for an unknown achievement
    }

    private static long SetAch(ulong id, string name, bool earned)
    {
        if (name.Length == 0) return 0;
        lock (L)
        {
            var u = U(id);
            if (!u.Achs.TryGetValue(name, out var a)) u.Achs[name] = a = new Ach();
            a.Earned = earned; a.Date = earned ? DateTime.UtcNow : default;
            u.DirtyAchs.Add(name);
        }
        return 1;
    }

    // ---- server (worker thread) ----

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[GSStats] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-gsstats" }.Start();
        Work.Add(work);
    }

    /// <summary>Blocks until everything queued so far ran (self-test).</summary>
    internal static void Drain() { var done = new ManualResetEventSlim(false); Enqueue(done.Set); done.Wait(5000); }

    private static byte[] Result(int result, ulong id) => N.Struct(12, b => { N.W32(b, 0, result); N.W64(b, 4, id); });   // GSStatsReceived_t / GSStatsStored_t, pack 4

    private static bool Fetch(ulong id)
    {
        var o = Server("GET", "api/gameservers/stats/users/" + id, null);
        if (o == null) return false;
        var stats = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var s in J.L(o, "Stats")) stats[J.S(s, "Name")] = (uint)J.U64(s, "Data");
        var achs = new Dictionary<string, Ach>(StringComparer.Ordinal);
        foreach (var a in J.L(o, "Achievements"))
        {
            DateTime.TryParse(J.S(a, "Date"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date);
            achs[J.S(a, "Name")] = new Ach { Earned = J.B(a, "Earned"), Date = date, Prog = (uint)J.U64(a, "Progress"), Max = (uint)J.U64(a, "MaxProgress") };
        }
        lock (L)
        {
            var u = U(id);
            foreach (var n in u.DirtyStats) if (u.Stats.TryGetValue(n, out var v)) stats[n] = v;   // changes not stored yet win over the server copy
            foreach (var n in u.DirtyAchs) if (u.Achs.TryGetValue(n, out var a)) achs[n] = a;
            u.Stats = stats; u.Achs = achs; u.Loaded = true;
        }
        return true;
    }

    private static long Request(ulong id)
    {
        var c = Hub.NewCall(true);
        Enqueue(() => Hub.CompleteCall(c, 1800, Result(Fetch(id) ? 1 : 2, id)));
        return (long)c;
    }

    private static long Store(ulong id)
    {
        var c = Hub.NewCall(true);
        Enqueue(() =>
        {
            bool loaded; lock (L) loaded = U(id).Loaded;
            if (!loaded) Fetch(id);   // the PUT replaces the whole document: start from the server copy
            Dictionary<string, object> body;
            lock (L)
            {
                var u = U(id);
                body = new Dictionary<string, object>
                {
                    ["SteamId"] = id,
                    ["Stats"] = u.Stats.Select(s => new Dictionary<string, object> { ["Name"] = s.Key, ["Data"] = s.Value }).ToList(),
                    ["Achievements"] = u.Achs.Select(a => new Dictionary<string, object>
                    {
                        ["Name"] = a.Key, ["Earned"] = a.Value.Earned, ["Date"] = DateTime.SpecifyKind(a.Value.Date, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
                        ["Progress"] = a.Value.Prog, ["MaxProgress"] = a.Value.Max,
                    }).ToList(),
                };
            }
            var ok = Server("PUT", "api/gameservers/stats/users/" + id, body) != null;
            if (ok) lock (L) { var u = U(id); u.DirtyStats.Clear(); u.DirtyAchs.Clear(); }
            Hub.CompleteCall(c, 1801, Result(ok ? 1 : 2, id));
        });
        return (long)c;
    }
}
