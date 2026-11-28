using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.OrigSpike;

internal sealed class SUser
{
    public ulong Id; public string Name = ""; public int State, Rel; public bool HasFriend; public uint App, GsIp; public ulong Lobby, GsId; public ushort GsPort;
    public Dictionary<string, string> Rich = new Dictionary<string, string>();

    public static SUser From(object? o)
    {
        var u = new SUser
        {
            Id = J.U64(o, "SteamId"), Name = J.S(o, "PersonaName"), State = J.I(o, "PersonaState"), Rel = J.I(o, "FriendRelationship"),
            HasFriend = J.B(o, "HasFriend"), App = (uint)J.U64(o, "AppId"), Lobby = J.U64(o, "LobbyId"), GsId = J.U64(o, "GameServerSteamId"),
            GsIp = (uint)J.U64(o, "GameServerIp"), GsPort = (ushort)J.U64(o, "GameServerPort"),
        };
        if (u.Id == 0) { var a = J.U64(o, "AccountId"); if (a != 0) u.Id = 76561197960265728UL + a; }
        if (J.Get(o, "RichPresence") is IDictionary<string, object> rp) foreach (var kv in rp) u.Rich[kv.Key] = kv.Value?.ToString() ?? "";
        return u;
    }

    /// <summary>Same rule as SteamFriends.GetFriendRelationship (before the dev-only outgoing-as-friend remap).</summary>
    public int Relationship => Rel == 0 ? (HasFriend ? 3 : 0) : Rel;
}

/// <summary>Friends model fed by GET api/friends, answering like steam_api\Steamworks\Implementation\SteamFriends.cs.</summary>
internal static class Social
{
    private static volatile Dictionary<ulong, SUser> _by = new Dictionary<ulong, SUser>();
    private static volatile List<SUser> _sorted = new List<SUser>();
    private static readonly ConcurrentDictionary<ulong, SUser> Strangers = new ConcurrentDictionary<ulong, SUser>();
    private static readonly ConcurrentDictionary<ulong, byte> Fetching = new ConcurrentDictionary<ulong, byte>();
    private static int _refreshing;
    private static long _lastRefreshTick;
    public static int FriendTotal => _sorted.Count;
    public static int Refreshes;
    public static readonly ConcurrentDictionary<ulong, long> LastQueryTick = new ConcurrentDictionary<ulong, long>();
    private static readonly object Gate = new object();

    public static List<SUser> Friends => _sorted;

    /// <summary>Fetch api/friends and (emit) post PersonaStateChange_t for every difference, the way StateCache.Emit does.</summary>
    public static bool Refresh(bool emit)
    {
        lock (Gate)
        {
            var raw = Srv.FriendsRaw();
            if (raw == null) return false;
            var old = _by;
            var by = new Dictionary<ulong, SUser>();
            foreach (var o in raw) { var u = SUser.From(o); if (u.Id != 0) by[u.Id] = u; }
            _by = by;
            _sorted = by.Values.OrderBy(u => u.Name ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id).ToList();
            Refreshes++;
            _lastRefreshTick = Environment.TickCount;
            if (emit)
                foreach (var kv in by)
                {
                    old.TryGetValue(kv.Key, out var o);
                    var f = Diff(o, kv.Value);
                    if (f != 0) { Hub.Post(304, Hub_Persona(kv.Key, f)); Log.W("persona diff id=" + kv.Key + " flags=0x" + f.ToString("X")); }
                }
            if (emit)
                foreach (var kv in old)
                    if (!by.ContainsKey(kv.Key)) { Hub.Post(304, Hub_Persona(kv.Key, 0x200)); }
            return true;
        }
    }

    private static byte[] Hub_Persona(ulong id, int flags) => Hub.Persona(id, flags);

    public static int Diff(SUser? o, SUser n)
    {
        var f = 0;
        if ((o?.Relationship ?? 0) != n.Relationship) f |= 0x200;
        if (!string.Equals(o?.Name ?? "", n.Name ?? "", StringComparison.Ordinal)) f |= 0x01;
        var os = o?.State ?? 0;
        if (os != n.State) { f |= 0x02; if (os == 0) f |= 0x04; else if (n.State == 0) f |= 0x08; }
        if ((o?.App ?? 0) != n.App || (o?.Lobby ?? 0) != n.Lobby || !SameRich(o?.Rich, n.Rich)) f |= 0x10;
        if ((o?.GsId ?? 0) != n.GsId || (o?.GsIp ?? 0) != n.GsIp || (o?.GsPort ?? 0) != n.GsPort) f |= 0x20;
        if (o == null) f |= 0x40;
        return f;
    }

    private static bool SameRich(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        if (a == null || b == null) return true;
        foreach (var kv in a) if (!b.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
        return true;
    }

    public static void QueueRefresh()
    {
        if (!Srv.HasSession) return;
        if (Environment.TickCount - _lastRefreshTick < 2000) return;
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ => { try { Refresh(true); } catch (Exception ex) { Log.W("refresh: " + ex.Message); } finally { _refreshing = 0; } });
    }

    public static SUser? Find(ulong id)
    {
        if (id == Srv.SelfId) return new SUser { Id = id, Name = Srv.SelfName, State = 1, HasFriend = true, Rel = 3 };
        if (_by.TryGetValue(id, out var u)) return u;
        if (Strangers.TryGetValue(id, out var s)) return s;
        if (Srv.HasSession && Fetching.TryAdd(id, 0))
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { var o = Srv.UserRaw(id); if (o != null) Strangers[id] = SUser.From(o); }
                finally { Fetching.TryRemove(id, out var _x); }
            });
        return new SUser { Id = id, Name = "Player " + (uint)(id & 0xFFFFFFFF), Rel = 0 };
    }

    public static bool Matches(SUser f, int flags)
    {
        if (f == null || flags == 0) return false;
        var rel = f.Relationship;
        if ((flags & 0xFFFF) == 0xFFFF) return rel != 0;
        if ((flags & 0x04) != 0 && rel == 3) return true;
        if ((flags & 0x02) != 0 && rel == 2) return true;
        if ((flags & 0x80) != 0 && rel == 4) return true;
        return false;
    }

    public static List<SUser> Matching(int flags) => _sorted.Where(f => Matches(f, flags)).ToList();

    // ---- call implementations (iface method bodies); `r` = integer registers, r[0] = this ----

    private static readonly ConcurrentDictionary<string, byte> Seen = new ConcurrentDictionary<string, byte>();
    public static long FriendCalls;

    /// <summary>Evidence of what Dota asked and what we answered (distinct tuples), in a form compare can read.</summary>
    public static void Rec(string method, string[] args, string result, ulong id = 0)
    {
        Interlocked.Increment(ref FriendCalls);
        if (id != 0) LastQueryTick[id] = Environment.TickCount;
        var key = method + "|" + string.Join(",", args) + "|" + result;
        if (Seen.TryAdd(key, 0))
            Log.File2("friends_calls.jsonl", "{\"m\":" + Iface.Json.Str(method) + ",\"a\":" + Iface.Json.Arr(args) + ",\"r\":" + Iface.Json.Str(result) + "}");
    }

    public static long GetPersonaName(long[] r) { var s = Srv.SelfName; Rec("GetPersonaName", new string[0], s); return (long)N.Str(s); }
    public static long GetPersonaState(long[] r) { Rec("GetPersonaState", new string[0], "1"); return 1; }

    public static long GetFriendCount(long[] r)
    {
        var flags = (int)r[1];
        QueueRefresh();
        var n = flags == 0 ? 0 : Matching(flags).Count;
        Rec("GetFriendCount", new[] { "0x" + flags.ToString("X") }, n.ToString());
        return n;
    }

    public static long GetFriendByIndex(long[] r)
    {
        var hidden = (IntPtr)r[1]; var i = (int)r[2]; var flags = (int)r[3];
        var list = Matching(flags);
        ulong id = i >= 0 && i < list.Count ? list[i].Id : 0;
        Marshal.WriteInt64(hidden, (long)id);
        Rec("GetFriendByIndex", new[] { i.ToString(), "0x" + flags.ToString("X") }, id.ToString());
        return (long)hidden;
    }

    public static long GetFriendRelationship(long[] r)
    {
        var id = (ulong)r[1]; var u = Find(id); var rel = u == null ? 0 : u.Relationship;
        Rec("GetFriendRelationship", new[] { id.ToString() }, rel.ToString(), id);
        return rel;
    }

    public static long GetFriendPersonaState(long[] r)
    {
        var id = (ulong)r[1]; var st = id == Srv.SelfId ? 1 : (Find(id)?.State ?? 0);
        Rec("GetFriendPersonaState", new[] { id.ToString() }, st.ToString(), id);
        return st;
    }

    public static long GetFriendPersonaName(long[] r)
    {
        var id = (ulong)r[1]; var u = Find(id);
        var name = id == Srv.SelfId ? Srv.SelfName : (string.IsNullOrWhiteSpace(u?.Name) ? "Player " + (uint)(id & 0xFFFFFFFF) : u!.Name);
        Rec("GetFriendPersonaName", new[] { id.ToString() }, name, id);
        return (long)N.Str(name);
    }

    public static long HasFriend(long[] r)
    {
        var id = (ulong)r[1]; var flags = (int)r[2];
        var u = Find(id); var ok = u != null && Matches(u, flags);
        Rec("HasFriend", new[] { id.ToString() }, "", id);
        return ok ? 1 : 0;
    }

    public static long GetFriendRichPresence(long[] r)
    {
        var id = (ulong)r[1]; var key = N.ReadStr(r[2]); var u = Find(id);
        var v = u != null && u.Rich.TryGetValue(key, out var x) ? x : "";
        Rec("GetFriendRichPresence", new[] { id.ToString(), key }, v, id);
        return (long)N.Str(v);
    }

    public static long GetFriendGamePlayed(long[] r)
    {
        var id = (ulong)r[1]; var p = (IntPtr)r[2];
        var u = Find(id);
        bool self = id == Srv.SelfId;
        bool ok = self || (u != null && u.App != 0);
        if (p != IntPtr.Zero)
        {
            for (var i = 0; i < 24; i += 8) Marshal.WriteInt64(p, i, 0);
            if (ok)
            {
                var app = self ? Srv.C.AppId : u!.App;
                Marshal.WriteInt64(p, 0, (long)(((ulong)app & 0xFFFFFF) | (1UL << 24)));
                if (!self) { Marshal.WriteInt32(p, 8, (int)u!.GsIp); Marshal.WriteInt16(p, 12, (short)u.GsPort); Marshal.WriteInt16(p, 14, (short)u.GsPort); Marshal.WriteInt64(p, 16, (long)u.Lobby); }
            }
        }
        Rec("GetFriendGamePlayed", new[] { id.ToString() }, ok ? "true" : "false", id);
        return ok ? 1 : 0;
    }
}
