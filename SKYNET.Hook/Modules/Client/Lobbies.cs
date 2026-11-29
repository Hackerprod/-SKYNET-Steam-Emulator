using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamMatchmaking 009, the method set Farm Together and Spacewar use to host, find, join and start a game. Follows the logic of the legacy
/// steam_api SteamMatchmaking (tag legacy-steam-api) against the same server endpoints and payloads:
///  - SetLobbyData with lobby id 0 is buffered (the game sets its session properties before CreateLobby) and sent as the initial
///    LobbyData of POST api/lobbies; with a real id the cached lobby changes, LobbyDataUpdate_t (505) is posted, PUT api/lobbies/{id}/data
///    runs on the worker thread and the lobby is re-read (GET api/lobbies/{id}) which posts 505 again.
///  - CreateLobby returns a SteamAPICall_t at once; the worker POSTs api/lobbies, caches the lobby, posts LobbyEnter_t (504) and
///    LobbyDataUpdate_t (505) and then completes the call result LobbyCreated_t (513) (Fail/0 when the server did not answer).
///  - SetLobbyJoinable: cache + 505, PUT api/lobbies/{id}/settings {Joinable}, re-read.
///  - Owner/member/limit getters read the cache (a miss queues a GET refresh), like the legacy lobby cache.
///  - Search/join: RequestLobbyList posts the filters set since the last search to POST api/lobbies/query (200 ms completion delay)
///    and completes LobbyMatchList_t (510) with the count; GetLobbyByIndex/GetLobbyData* read the cache; JoinLobby POSTs api/lobbies/{id}/join
///    and completes LobbyEnter_t (504, Success=1 / Error=5), then posts 505 and LobbyChatUpdate_t (506, Entered); RequestLobbyData re-reads
///    the lobby and posts 505; LeaveLobby drops the cache entry, posts 506 (Left) and 505 (failed) and POSTs api/lobbies/{id}/leave.
///  - GetLobbyMemberData reads the cached member data ("" on a miss, never NULL); SetLobbyMemberData (cached lobby, self a member) writes the
///    cache, posts 505 (member = self) and PUTs api/lobbies/{id}/member-data; SetLobbyGameServer caches, posts 505 and PUTs
///    api/lobbies/{id}/gameserver, the server's lobby_game_created event then posts LobbyGameCreated_t (509) to every member.
///  - OnEvent applies the server lobby_* events like the legacy EventPump (cache upsert, 506 for joins/leaves, 505 for data).
/// Differences from legacy: one worker thread instead of 5 with key coalescing; the call result is not mirrored as a plain callback
/// (the game registers no callback for 513); no offline/local lobby branch.
/// r[0] = this; CSteamID by value = one register; a CSteamID return is a hidden pointer in r[1] and the arguments shift by one;
/// bool arguments are the low byte only.
/// </summary>
internal static class Lobbies
{
    private sealed class Lobby
    {
        public ulong Id, Owner;
        public int Max;
        public bool Joinable;
        public Dictionary<string, string> Data = new Dictionary<string, string>();
        public List<ulong> Members = new List<ulong>();
        public Dictionary<ulong, Dictionary<string, string>> MemberData = new Dictionary<ulong, Dictionary<string, string>>();   // member -> key -> value
        public ulong GsId; public uint GsIp; public uint GsPort;
    }

    private static readonly ConcurrentDictionary<ulong, Lobby> Cache = new ConcurrentDictionary<ulong, Lobby>();
    private static readonly ConcurrentDictionary<ulong, int> Asked = new ConcurrentDictionary<ulong, int>();   // lobby id -> tick of the last refresh queued for a cache miss
    private static readonly ConcurrentDictionary<string, string> DataAwaiting = new ConcurrentDictionary<string, string>();
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Work = new System.Collections.Concurrent.BlockingCollection<Action>();
    private static readonly List<Dictionary<string, object>> NumFilters = new List<Dictionary<string, object>>();
    private static int _slots, _distance, _maxResults;
    private static List<ulong> _found = new List<ulong>();
    private static readonly ConcurrentDictionary<string, int> Counts = new ConcurrentDictionary<string, int>();
    private static int _started;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var method = row.Name;
        switch (method)
        {
            case "CreateLobby": return (o, r) => (long)CreateLobby((int)r[1], (int)r[2]);
            case "SetLobbyData": return (o, r) => SetLobbyData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])) ? 1 : 0;
            case "SetLobbyJoinable": return (o, r) => SetLobbyJoinable((ulong)r[1], (byte)r[2] != 0) ? 1 : 0;
            case "GetLobbyOwner": return (o, r) => Id(r[1], Get((ulong)r[2])?.Owner ?? 0);
            case "GetNumLobbyMembers": return (o, r) => Get((ulong)r[1])?.Members.Count ?? 0;
            case "GetLobbyMemberByIndex": return (o, r) => { var l = Get((ulong)r[2]); var i = (int)r[3]; return Id(r[1], l != null && i >= 0 && i < l.Members.Count ? l.Members[i] : 0); };
            case "GetLobbyMemberLimit": return (o, r) => Get((ulong)r[1])?.Max ?? 0;
            case "AddRequestLobbyListNumericalFilter": return (o, r) => { lock (NumFilters) NumFilters.Add(new Dictionary<string, object> { ["KeyToMatch"] = N.ReadStr(r[1]), ["ValueToMatch"] = (int)r[2], ["ComparisonType"] = (int)r[3] }); return 0; };
            case "AddRequestLobbyListFilterSlotsAvailable": return (o, r) => { _slots = (int)r[1]; return 0; };
            case "AddRequestLobbyListDistanceFilter": return (o, r) => { _distance = (int)r[1]; return 0; };
            case "AddRequestLobbyListResultCountFilter": return (o, r) => { _maxResults = (int)r[1]; return 0; };
            case "RequestLobbyList": return (o, r) => (long)RequestLobbyList();
            case "GetLobbyByIndex": return (o, r) => { var f = _found; var i = (int)r[2]; return Id(r[1], i >= 0 && i < f.Count ? f[i] : 0); };
            case "GetLobbyData": return (o, r) => (long)N.Str(Get((ulong)r[1]) is Lobby l && l.Data.TryGetValue(N.ReadStr(r[2]), out var v) ? v : "");
            case "GetLobbyDataCount": return (o, r) => Get((ulong)r[1])?.Data.Count ?? 0;
            case "GetLobbyDataByIndex": return (o, r) => GetLobbyDataByIndex((ulong)r[1], (int)r[2], r[3], (int)r[4], r[5], (int)r[6]) ? 1 : 0;
            case "RequestLobbyData": return (o, r) => RequestLobbyData((ulong)r[1]) ? 1 : 0;
            case "JoinLobby": return (o, r) => (long)JoinLobby((ulong)r[1]);
            case "LeaveLobby": return (o, r) => { LeaveLobby((ulong)r[1]); return 0; };
            case "GetLobbyMemberData": return (o, r) => (long)N.Str(GetMemberData((ulong)r[1], (ulong)r[2], N.ReadStr(r[3])));
            case "SetLobbyMemberData": return (o, r) => { SetMemberData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])); return 0; };
            case "SetLobbyGameServer": return (o, r) => { SetLobbyGameServer((ulong)r[1], (uint)r[2], (ushort)r[3], (ulong)r[4]); return 0; };
            case "SetLobbyType": return (o, r) => SetLobbyType((ulong)r[1], (int)r[2]) ? 1 : 0;
        }
        return null;
    }

    private static long Id(long hidden, ulong id) { Marshal.WriteInt64((IntPtr)hidden, (long)id); return hidden; }

    /// <summary>Log line, rate-limited like Factory.Dispatch (n &lt;= 2 or a power of two per key).</summary>
    private static void Note(string key, string msg)
    {
        var n = Counts.AddOrUpdate(key, 1, (_, c) => c + 1);
        if (n <= 2 || (n & (n - 1)) == 0) Log.W("[Lobby] " + msg + (n > 2 ? " (#" + n + ")" : ""));
    }

    private static ulong CreateLobby(int type, int max)
    {
        Note("CreateLobby", "CreateLobby type=" + type + " limit " + max + " members");
        var data = DataAwaiting.ToDictionary(k => k.Key, v => v.Value);
        DataAwaiting.Clear();
        var call = Hub.NewCall();
        Enqueue(() =>
        {
            var l = ParseLobby(Api("POST", "api/lobbies", new Dictionary<string, object>
            {
                ["AppId"] = Srv.C.AppId, ["LobbyType"] = type, ["MaxMembers"] = max, ["LobbyData"] = data,
            }));
            if (l == null) { Complete(call, 0, 0); return; }
            Cache[l.Id] = l;
            Hub.Post(504, N.Struct(24, b => { N.W64(b, 0, l.Id); b[16] = 1; }));   // LobbyEnter_t: chat permissions 0, not locked, response Success
            PostDataUpdate(l.Id, l.Id);
            Complete(call, 1, l.Id);
        });
        return call;
    }

    private static bool SetLobbyData(ulong id, string key, string value)
    {
        if (id == 0) { DataAwaiting[key] = value; return true; }
        Note("SetLobbyData", "SetLobbyData lobby=" + id + " " + key + "=" + value);
        if (Get(id) is Lobby l) { lock (l) l.Data[key] = value; PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/data", new Dictionary<string, object> { ["Key"] = key, ["Value"] = value }) != null) Refresh(id); });
        return true;
    }

    /// <summary>"" when the lobby, the member or the key is unknown, never NULL (the game feeds the result to atoi).</summary>
    private static string GetMemberData(ulong lobby, ulong user, string key)
    {
        if (!(Get(lobby) is Lobby l)) return "";
        lock (l) return l.MemberData.TryGetValue(user, out var d) && d.TryGetValue(key, out var v) ? v : "";
    }

    /// <summary>Only for a cached lobby the user is a member of (real Steam ignores the call otherwise): cache, 505 (member = self), PUT api/lobbies/{id}/member-data, re-read.</summary>
    private static void SetMemberData(ulong id, string key, string value)
    {
        Note("SetLobbyMemberData", "SetLobbyMemberData lobby=" + id + " " + key + "=" + value);
        var self = Srv.SelfId;
        if (!Cache.TryGetValue(id, out var l)) return;
        lock (l)
        {
            if (!l.Members.Contains(self)) return;
            if (!l.MemberData.TryGetValue(self, out var d)) l.MemberData[self] = d = new Dictionary<string, string>();
            d[key] = value;
        }
        PostDataUpdate(id, self);
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/member-data", new Dictionary<string, object> { ["Key"] = key, ["Value"] = value }) != null) Refresh(id); });
    }

    /// <summary>Cache + 505, PUT api/lobbies/{id}/gameserver; every member (the host included) then gets LobbyGameCreated_t from the server event, no local copy.</summary>
    private static void SetLobbyGameServer(ulong id, uint ip, ushort port, ulong gs)
    {
        Note("SetLobbyGameServer", "SetLobbyGameServer lobby=" + id + " ip=" + ip + " port=" + port + " gs=" + gs);
        if (Cache.TryGetValue(id, out var l)) { lock (l) { l.GsId = gs; l.GsIp = ip; l.GsPort = port; } PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/gameserver", new Dictionary<string, object> { ["SteamIdGameServer"] = gs, ["IP"] = ip, ["Port"] = (uint)port }) != null) Refresh(id); });
    }

    private static bool SetLobbyJoinable(ulong id, bool joinable)
    {
        Note("SetLobbyJoinable", "SetLobbyJoinable lobby=" + id + " " + joinable);
        if (Get(id) is Lobby l) { l.Joinable = joinable; PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/settings", new Dictionary<string, object> { ["Joinable"] = joinable }) != null) Refresh(id); });
        return true;
    }

    /// <summary>Whether the cached lobby lists the user as a member (no refresh on a miss).</summary>
    public static bool IsMember(ulong lobby, ulong user) => Cache.TryGetValue(lobby, out var l) && IsListed(l, user);

    private static bool IsListed(Lobby l, ulong user) { lock (l) return l.Members.Contains(user); }

    /// <summary>The members of a cached lobby that the local user may see (empty unless the local user is a member itself): ISteamFriends::GetFriendCountFromSource / GetFriendFromSourceByIndex.</summary>
    public static List<ulong> VisibleMembers(ulong lobby)
    {
        if (!Cache.TryGetValue(lobby, out var l)) return new List<ulong>();
        lock (l) return l.Members.Contains(Srv.SelfId) ? l.Members.Where(m => m != 0).Distinct().ToList() : new List<ulong>();
    }

    /// <summary>Cache read; a miss queues a refresh from the server.</summary>
    private static Lobby? Get(ulong id)
    {
        if (Cache.TryGetValue(id, out var l)) return l;
        if (id != 0)
        {
            var now = Environment.TickCount;
            if (Asked.TryGetValue(id, out var t) && unchecked(now - t) < 3000) return null;   // one refresh per lobby per 3 s, however often the game asks
            Asked[id] = now;
            Enqueue(() => Refresh(id, false));
        }
        return null;
    }

    private static bool Refresh(ulong id, bool notify = true)
    {
        var l = ParseLobby(Api("GET", "api/lobbies/" + id, null));
        if (l == null) return false;
        Cache[l.Id] = l;
        if (notify) PostDataUpdate(id, id);
        return true;
    }

    private static bool SetLobbyType(ulong id, int type)
    {
        Note("SetLobbyType", "SetLobbyType lobby=" + id + " " + type);
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/settings", new Dictionary<string, object> { ["LobbyType"] = type }) != null) Refresh(id); });
        return true;
    }

    private static ulong RequestLobbyList()
    {
        List<Dictionary<string, object>> nums;
        lock (NumFilters) { nums = NumFilters.ToList(); NumFilters.Clear(); }
        var body = new Dictionary<string, object> { ["AppId"] = Srv.C.AppId, ["Distance"] = _distance, ["SlotsAvailable"] = _slots, ["ResultCount"] = _maxResults, ["NumericalFilters"] = nums };
        _slots = _distance = _maxResults = 0;   // the filters apply to one search, like legacy
        Note("RequestLobbyList", "RequestLobbyList slots=" + body["SlotsAvailable"] + " max=" + body["ResultCount"] + " filters=" + J.Dump(nums));
        var call = Hub.NewCall();
        Enqueue(() =>
        {
            var found = new List<ulong>();
            if (Api("POST", "api/lobbies/query", body) is System.Collections.IEnumerable list)
                foreach (var o in list) if (ParseLobby(o) is Lobby l) { Cache[l.Id] = l; found.Add(l.Id); }
            _found = found;
            Note("RequestLobbyList result", "LobbyMatchList_t " + found.Count + " lobbies");
            Thread.Sleep(200);   // legacy completion delay
            Hub.CompleteCall(call, 510, BitConverter.GetBytes((uint)found.Count));
        });
        return call;
    }

    private static bool GetLobbyDataByIndex(ulong id, int index, long keyBuf, int keyMax, long valBuf, int valMax)
    {
        if (!(Get(id) is Lobby l)) return false;
        KeyValuePair<string, string> kv;
        lock (l) { if (index < 0 || index >= l.Data.Count) return false; kv = l.Data.ElementAt(index); }
        PutStr(keyBuf, keyMax, kv.Key); PutStr(valBuf, valMax, kv.Value);
        return true;
    }

    private static void PutStr(long buf, int max, string s)
    {
        if (buf == 0 || max <= 0) return;
        var b = System.Text.Encoding.UTF8.GetBytes(s);
        var n = Math.Min(b.Length, max - 1);
        Marshal.Copy(b, 0, (IntPtr)buf, n);
        Marshal.WriteByte((IntPtr)buf, n, 0);
    }

    private static bool RequestLobbyData(ulong id)
    {
        Note("RequestLobbyData", "RequestLobbyData lobby=" + id);
        Enqueue(() => { var ok = Refresh(id, false); Hub.Post(505, N.Struct(24, b => { N.W64(b, 0, id); N.W64(b, 8, id); b[16] = (byte)(ok ? 1 : 0); })); });
        return true;
    }

    private static ulong JoinLobby(ulong id)
    {
        Note("JoinLobby", "JoinLobby lobby=" + id);
        var call = Hub.NewCall();
        Enqueue(() =>
        {
            var l = ParseLobby(Api("POST", "api/lobbies/" + id + "/join", null));
            if (l != null) Cache[id] = l;
            Note("JoinLobby result", "LobbyEnter_t lobby=" + id + " " + (l != null ? "Success" : "Error"));
            Hub.CompleteCall(call, 504, N.Struct(24, b => { N.W64(b, 0, id); b[16] = (byte)(l != null ? 1 : 5); }));   // k_EChatRoomEnterResponseSuccess / Error
            if (l == null) return;
            PostDataUpdate(id, id);
            PostChatUpdate(id, Srv.SelfId, 1);
        });
        return call;
    }

    private static void LeaveLobby(ulong id)
    {
        Note("LeaveLobby", "LeaveLobby lobby=" + id + (id == 0 ? " (invalid id, nothing to leave)" : ""));
        if (id == 0) return;   // Spacewar calls it with an invalid id when the lobby was never entered
        Cache.TryRemove(id, out _);
        PostChatUpdate(id, Srv.SelfId, 2);
        Hub.Post(505, N.Struct(24, b => { N.W64(b, 0, id); N.W64(b, 8, id); }));   // success = false
        Enqueue(() => Api("POST", "api/lobbies/" + id + "/leave", null));
    }

    /// <summary>LobbyChatUpdate_t: change 1 = Entered, 2 = Left.</summary>
    private static void PostChatUpdate(ulong lobby, ulong user, uint change) =>
        Hub.Post(506, N.Struct(32, b => { N.W64(b, 0, lobby); N.W64(b, 8, user); N.W64(b, 16, user); BitConverter.GetBytes(change).CopyTo(b, 24); }));

    /// <summary>Server lobby_* event (never from the replay batch), same handling as the legacy EventPump ApplyLobby/RemoveLobby.</summary>
    public static void OnEvent(string type, object e)
    {
        var steam = J.U64(e, "SteamId");
        if (type == "lobby_removed")
        {
            var rid = J.U64(J.Get(e, "Lobby"), "SteamId"); if (rid == 0) rid = J.U64(e, "LobbyId");
            if (rid == 0) return;
            if (Cache.TryRemove(rid, out _)) Hub.Post(505, N.Struct(24, b => { N.W64(b, 0, rid); N.W64(b, 8, steam); }));   // only a lobby the game knew
            return;
        }
        var l = ParseLobby(J.Get(e, "Lobby"));
        if (l == null) return;
        Cache[l.Id] = l;
        Note("event " + type, "event " + type + " lobby=" + l.Id + " user=" + steam + " members=" + l.Members.Count);
        if (steam != 0 && (type == "lobby_joined" || type == "lobby_left")) PostChatUpdate(l.Id, steam, type == "lobby_joined" ? 1u : 2u);
        if (type == "lobby_game_created" && (l.GsId != 0 || l.GsIp != 0 || l.GsPort != 0))
            Hub.Post(509, N.Struct(24, b => { N.W64(b, 0, l.Id); N.W64(b, 8, l.GsId); BitConverter.GetBytes(l.GsIp).CopyTo(b, 16); BitConverter.GetBytes((ushort)l.GsPort).CopyTo(b, 20); }));   // LobbyGameCreated_t
        PostDataUpdate(l.Id, type == "lobby_member_updated" && steam != 0 ? steam : l.Id);
    }

    // The lobby id doubles as the member id for lobby metadata changes (Steam semantics).
    private static void PostDataUpdate(ulong lobby, ulong member) => Hub.Post(505, N.Struct(24, b => { N.W64(b, 0, lobby); N.W64(b, 8, member); b[16] = 1; }));

    private static void Complete(ulong call, int result, ulong lobby)
    {
        Note("Complete", "LobbyCreated_t call=" + call + " result=" + result + " lobby=" + lobby);
        Hub.CompleteCall(call, 513, N.Struct(16, b => { BitConverter.GetBytes(result).CopyTo(b, 0); N.W64(b, 8, lobby); }));   // 1 = k_EResultOK, 0 = failure
    }


    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Lobby] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-lobby" }.Start();
        Work.Add(work);
    }

    /// <summary>One server call; on 401 the session is re-established once and the call retried (like the legacy client). Timeout 4 s: below the game's own 10 s wait on LobbyCreated_t.</summary>
    private static object? Api(string method, string path, object? body)
    {
        var t = Srv.Call(method, path, body, 4000, out var st);
        if (method != "GET") Note("api " + method, method + " " + path + " -> " + st);
        if (t == null || st / 100 != 2) { if (t != null) Log.W("[Lobby] " + method + " " + path + " -> HTTP " + st + " " + (t.Length > 200 ? t.Substring(0, 200) : t)); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    }

    private static Lobby? ParseLobby(object? o)
    {
        var id = J.U64(o, "SteamId");
        if (id == 0) return null;
        var l = new Lobby { Id = id, Owner = J.U64(o, "OwnerSteamId"), Max = J.I(o, "MaxMembers"), Joinable = J.B(o, "Joinable") };
        if (J.Get(o, "LobbyData") is IDictionary<string, object> d) foreach (var kv in d) l.Data[kv.Key] = kv.Value?.ToString() ?? "";
        foreach (var m in J.L(o, "Members"))
        {
            var mid = J.U64(m, "SteamId");
            l.Members.Add(mid);
            var md = new Dictionary<string, string>();
            foreach (var kv in J.L(m, "Data")) md[J.S(kv, "Key")] = J.S(kv, "Value");
            l.MemberData[mid] = md;
        }
        var gs = J.Get(o, "GameServer");
        if (gs != null) { l.GsId = J.U64(gs, "SteamId"); l.GsIp = (uint)J.U64(gs, "IP"); l.GsPort = (uint)J.U64(gs, "Port"); }
        return l;
    }
}
