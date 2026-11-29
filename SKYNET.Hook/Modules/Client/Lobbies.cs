using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamMatchmaking (001..009), the lobby calls: host, find, join, chat, invite and start a game. Bound by method name for every version; the spec row says where the
/// shape differs: CreateLobby (void with a bool / an ELobbyType, or SteamAPICall_t with or without the member limit), RequestLobbyList and JoinLobby (void: the result
/// is a plain callback; SteamAPICall_t: a call result), favorites with or without the query port. Old forms follow the legacy per-version wrappers (private = type 0,
/// public = type 2, member limit 250; a game-id argument is ignored). Client side only (a game server has no matchmaking interface). Follows the logic of the legacy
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
///  - Filters: numerical, string (the two-argument form is an Equal comparison), near value, slots available, distance and result count apply to one search;
///    the compatible-members filter is accepted without effect (legacy).
///  - SendLobbyChatMsg POSTs api/lobbies/{id}/chat on the worker (no local echo); the server fans the message out as a lobby_chat event, which fills the lobby chat
///    buffer and posts LobbyChatMsg_t (507); GetLobbyChatEntry reads the buffer. A lobby_invite event posts LobbyInvite_t (503). InviteUserToLobby POSTs
///    api/lobbies/{id}/invites on the worker. SetLobbyMemberLimit / SetLobbyOwner / DeleteLobbyData change the cache, post 505 and PUT/POST the server.
///  - Favorites are a list kept in a file next to the hook's other files. GetLobbyGameServer reads the cached game server; RequestFriendsLobbies, SetLobbyVoiceEnabled
///    and GetLobbyDistance (0) answer like the legacy.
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
    private static readonly List<Dictionary<string, object>> NumFilters = new List<Dictionary<string, object>>(), StrFilters = new List<Dictionary<string, object>>(), NearFilters = new List<Dictionary<string, object>>();
    private static int _slots, _distance, _maxResults;
    private const int LegacyMaxMembers = 250, LegacyPrivate = 0, LegacyPublic = 2;   // what the pre-SteamAPICall_t CreateLobby forms mean
    private sealed class Chat { public ulong From; public byte[] Data = null!; public byte Type; }
    private static readonly ConcurrentDictionary<ulong, List<Chat>> ChatLog = new ConcurrentDictionary<ulong, List<Chat>>();
    private static readonly Lazy<List<ulong[]>> FavoriteList = new Lazy<List<ulong[]>>(LoadFavorites);   // { app, ip, connPort, queryPort, flags, time }; read from its file at first use
    private static List<ulong[]> Favorites => FavoriteList.Value;
    private static int _pending;
    private static List<ulong> _found = new List<ulong>();
    private static readonly ConcurrentDictionary<string, int> Counts = new ConcurrentDictionary<string, int>();
    private static int _started;

    /// <summary>Test seam: the server calls (method, path, body) -> parsed JSON; replaceable by a test (no server).</summary>
    internal static Func<string, string, object?, object?> Transport = ServerCall;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // client-side interface: its callbacks and call results go to the client queue
        var n = row.ParamTypes.Length;
        string P(int i) => i < n ? row.ParamTypes[i] : "";
        var plain = row.Ret == "void";   // the pre-SteamAPICall_t shapes: the result arrives as a plain callback
        switch (row.Name)
        {
            case "CreateLobby":
                if (!plain) return n > 1 ? (Func<IfaceObj, long[], long>)((o, r) => (long)CreateLobby((int)r[1], (int)r[2], false)) : (o, r) => (long)CreateLobby((int)r[1], LegacyMaxMembers, false);
                if (P(0) == "uint64") return (o, r) => { CreateLobby((byte)r[2] != 0 ? LegacyPrivate : LegacyPublic, LegacyMaxMembers, true); return 0; };   // 001: (game id, bPrivate)
                return (o, r) => { CreateLobby((byte)r[1] != 0 ? LegacyPrivate : LegacyPublic, LegacyMaxMembers, true); return 0; };                          // 002-004: (bPrivate)
            case "CreateLobby_OLD": return (o, r) => { CreateLobby((int)r[1], LegacyMaxMembers, true); return 0; };   // 005: (ELobbyType)
            case "SetLobbyData": return (o, r) => SetLobbyData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])) ? 1 : 0;
            case "DeleteLobbyData": return (o, r) => DeleteLobbyData((ulong)r[1], N.ReadStr(r[2])) ? 1 : 0;
            case "SetLobbyJoinable": return (o, r) => SetLobbyJoinable((ulong)r[1], (byte)r[2] != 0) ? 1 : 0;
            case "GetLobbyOwner": return (o, r) => Id(r[1], Get((ulong)r[2])?.Owner ?? 0);
            case "SetLobbyOwner": return (o, r) => SetLobbyOwner((ulong)r[1], (ulong)r[2]) ? 1 : 0;
            case "GetNumLobbyMembers": return (o, r) => Get((ulong)r[1])?.Members.Count ?? 0;
            case "GetLobbyMemberByIndex": return (o, r) => { var l = Get((ulong)r[2]); var i = (int)r[3]; return Id(r[1], l != null && i >= 0 && i < l.Members.Count ? l.Members[i] : 0); };
            case "GetLobbyMemberLimit": return (o, r) => Get((ulong)r[1])?.Max ?? 0;
            case "SetLobbyMemberLimit": return (o, r) => SetLobbyMemberLimit((ulong)r[1], (int)r[2]) ? 1 : 0;
            case "AddRequestLobbyListNumericalFilter": return (o, r) => { lock (NumFilters) NumFilters.Add(new Dictionary<string, object> { ["KeyToMatch"] = N.ReadStr(r[1]), ["ValueToMatch"] = (int)r[2], ["ComparisonType"] = (int)r[3] }); return 0; };
            case "AddRequestLobbyListStringFilter": return (o, r) => { AddString(N.ReadStr(r[1]), N.ReadStr(r[2]), (int)r[3]); return 0; };
            case "AddRequestLobbyListFilter": return (o, r) => { AddString(N.ReadStr(r[1]), N.ReadStr(r[2]), 0); return 0; };   // 003-006: Equal
            case "AddRequestLobbyListNearValueFilter": return (o, r) => { lock (NearFilters) NearFilters.Add(new Dictionary<string, object> { ["KeyToMatch"] = N.ReadStr(r[1]), ["ValueToBeCloseTo"] = (int)r[2] }); return 0; };
            case "AddRequestLobbyListFilterSlotsAvailable": return (o, r) => { _slots = (int)r[1]; return 0; };
            case "AddRequestLobbyListSlotsAvailableFilter": return (o, r) => { _slots = 1; return 0; };   // 003-005: no argument, one free slot
            case "AddRequestLobbyListDistanceFilter": return (o, r) => { _distance = (int)r[1]; return 0; };
            case "AddRequestLobbyListResultCountFilter": return (o, r) => { _maxResults = (int)r[1]; return 0; };
            case "RequestLobbyList":
                if (!plain) return (o, r) => (long)RequestLobbyList(false);
                return (o, r) => { AddPairs((IntPtr)r[2], (uint)r[3]); RequestLobbyList(true); return 0; };   // 001: (game id, filter pairs, count)
            case "RequestLobbyList_OLD": return (o, r) => { RequestLobbyList(true); return 0; };
            case "GetLobbyByIndex": return (o, r) => { var f = _found; var i = (int)r[2]; return Id(r[1], i >= 0 && i < f.Count ? f[i] : 0); };
            case "GetLobbyData": return (o, r) => (long)N.Str(Get((ulong)r[1]) is Lobby l && l.Data.TryGetValue(N.ReadStr(r[2]), out var v) ? v : "");
            case "GetLobbyDataCount": return (o, r) => Get((ulong)r[1])?.Data.Count ?? 0;
            case "GetLobbyDataByIndex": return (o, r) => GetLobbyDataByIndex((ulong)r[1], (int)r[2], r[3], (int)r[4], r[5], (int)r[6]) ? 1 : 0;
            case "RequestLobbyData": return (o, r) => RequestLobbyData((ulong)r[1]) ? 1 : 0;
            case "JoinLobby": return (o, r) => (long)JoinLobby((ulong)r[1], false);
            case "JoinLobby_OLD": return (o, r) => { JoinLobby((ulong)r[1], true); return 0; };
            case "LeaveLobby": return (o, r) => { LeaveLobby((ulong)r[1]); return 0; };
            case "GetLobbyMemberData": return (o, r) => (long)N.Str(GetMemberData((ulong)r[1], (ulong)r[2], N.ReadStr(r[3])));
            case "SetLobbyMemberData": return (o, r) => { SetMemberData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])); return 0; };
            case "SetLobbyMemberData_OLD": return (o, r) => { SetMemberData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])); return 1; };   // 001: the same call, answering true
            case "SetLobbyGameServer": return (o, r) => { SetLobbyGameServer((ulong)r[1], (uint)r[2], (ushort)r[3], (ulong)r[4]); return 0; };
            case "GetLobbyGameServer": return (o, r) => GetLobbyGameServer((ulong)r[1], r[2], r[3], r[4]) ? 1 : 0;
            case "SetLobbyType": return (o, r) => SetLobbyType((ulong)r[1], (int)r[2]) ? 1 : 0;
            case "SetLinkedLobby": return (o, r) => 1;
            case "InviteUserToLobby": return (o, r) => InviteUserToLobby((ulong)r[1], (ulong)r[2]) ? 1 : 0;
            case "SendLobbyChatMsg": return (o, r) => SendChat((ulong)r[1], (IntPtr)r[2], (int)r[3]) ? 1 : 0;
            case "GetLobbyChatEntry": return (o, r) => GetChatEntry((ulong)r[1], (int)r[2], r[3], (IntPtr)r[4], (int)r[5], r[6]);
            case "GetLobbyDistance": return (o, r) => 0;   // float 0: the lobby is "near"
            case "GetFavoriteGameCount": return (o, r) => { lock (Favorites) return Favorites.Count; };
            case "GetFavoriteGame":
            case "GetFavoriteGame2": return (o, r) => GetFavorite((int)r[1], n == 7, r) ? 1 : 0;
            case "AddFavoriteGame":
            case "AddFavoriteGame2": return (o, r) => AddFavorite(n == 6, r);
            case "RemoveFavoriteGame":
            case "RemoveFavoriteGame2": return (o, r) => RemoveFavorite(r);
        }
        return null;
    }

    private static void AddString(string key, string value, int comparison)
    {
        lock (StrFilters) StrFilters.Add(new Dictionary<string, object> { ["KeyToMatch"] = key, ["ValueToMatch"] = value, ["ComparisonType"] = comparison });
    }

    /// <summary>001 RequestLobbyList: the filters are an array of MatchMakingKeyValuePair_t (two 256-byte strings, key and value), each an Equal string filter (at most 256).</summary>
    private static void AddPairs(IntPtr pairs, uint count)
    {
        if (pairs == IntPtr.Zero) return;
        for (var i = 0; i < Math.Min(count, 256u); i++)
        {
            var e = pairs + i * 512;
            AddString(Fixed(e, 256), Fixed(e + 256, 256), 0);
        }
    }

    private static string Fixed(IntPtr p, int max)
    {
        var b = new byte[max]; Marshal.Copy(p, b, 0, max);
        var z = Array.IndexOf(b, (byte)0);
        return System.Text.Encoding.UTF8.GetString(b, 0, z < 0 ? max : z);
    }

    private static long Id(long hidden, ulong id) { Marshal.WriteInt64((IntPtr)hidden, (long)id); return hidden; }

    /// <summary>Log line, rate-limited like Factory.Dispatch (n &lt;= 2 or a power of two per key).</summary>
    private static void Note(string key, string msg)
    {
        var n = Counts.AddOrUpdate(key, 1, (_, c) => c + 1);
        if (n <= 2 || (n & (n - 1)) == 0) Log.W("[Lobby] " + msg + (n > 2 ? " (#" + n + ")" : ""));
    }

    private static ulong CreateLobby(int type, int max, bool plain)
    {
        Note("CreateLobby", "CreateLobby type=" + type + " limit " + max + " members");
        var data = DataAwaiting.ToDictionary(k => k.Key, v => v.Value);
        DataAwaiting.Clear();
        var call = plain ? 0 : Hub.NewCall();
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

    private static ulong RequestLobbyList(bool plain)
    {
        List<Dictionary<string, object>> nums, strs, near;
        lock (NumFilters) { nums = NumFilters.ToList(); NumFilters.Clear(); }
        lock (StrFilters) { strs = StrFilters.ToList(); StrFilters.Clear(); }
        lock (NearFilters) { near = NearFilters.ToList(); NearFilters.Clear(); }
        var body = new Dictionary<string, object> { ["AppId"] = Srv.C.AppId, ["Distance"] = _distance, ["SlotsAvailable"] = _slots, ["ResultCount"] = _maxResults, ["NumericalFilters"] = nums, ["StringFilters"] = strs, ["NearValueFilters"] = near };
        _slots = _distance = _maxResults = 0;   // the filters apply to one search, like legacy
        Note("RequestLobbyList", "RequestLobbyList slots=" + body["SlotsAvailable"] + " max=" + body["ResultCount"] + " filters=" + J.Dump(nums) + J.Dump(strs) + J.Dump(near));
        var call = plain ? 0 : Hub.NewCall();
        Enqueue(() =>
        {
            var found = new List<ulong>();
            if (Api("POST", "api/lobbies/query", body) is System.Collections.IEnumerable list)
                foreach (var o in list) if (ParseLobby(o) is Lobby l) { Cache[l.Id] = l; found.Add(l.Id); }
            _found = found;
            Note("RequestLobbyList result", "LobbyMatchList_t " + found.Count + " lobbies");
            Thread.Sleep(200);   // legacy completion delay
            var count = BitConverter.GetBytes((uint)found.Count);   // LobbyMatchList_t
            if (plain) Hub.Post(510, count); else Hub.CompleteCall(call, 510, count);
        });
        return call;
    }

    private static bool DeleteLobbyData(ulong id, string key)
    {
        Note("DeleteLobbyData", "DeleteLobbyData lobby=" + id + " " + key);
        if (Get(id) is Lobby l) { lock (l) l.Data.Remove(key); PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("POST", "api/lobbies/" + id + "/data/delete", new Dictionary<string, object> { ["Key"] = key }) != null) Refresh(id); });
        return true;
    }

    private static bool SetLobbyMemberLimit(ulong id, int max)
    {
        Note("SetLobbyMemberLimit", "SetLobbyMemberLimit lobby=" + id + " " + max);
        if (Get(id) is Lobby l) { l.Max = max; PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/settings", new Dictionary<string, object> { ["MaxMembers"] = max }) != null) Refresh(id); });
        return true;
    }

    private static bool SetLobbyOwner(ulong id, ulong owner)
    {
        Note("SetLobbyOwner", "SetLobbyOwner lobby=" + id + " " + owner);
        if (Get(id) is Lobby l) { l.Owner = owner; PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/settings", new Dictionary<string, object> { ["OwnerSteamId"] = owner }) != null) Refresh(id); });
        return true;
    }

    /// <summary>The server delivers the invite (a lobby_invite event to the invitee); the call returns true once it is queued.</summary>
    private static bool InviteUserToLobby(ulong id, ulong invitee)
    {
        if (id == 0 || invitee == 0) return false;
        Note("InviteUserToLobby", "InviteUserToLobby lobby=" + id + " invitee=" + invitee);
        Enqueue(() => Api("POST", "api/lobbies/" + id + "/invites", new Dictionary<string, object> { ["InviteeSteamId"] = invitee }));
        return true;
    }

    /// <summary>The cached game server of a lobby (written to the three out parameters); false when none is set.</summary>
    private static bool GetLobbyGameServer(ulong id, long pIp, long pPort, long pId)
    {
        var l = Get(id);
        ulong gs = 0; uint ip = 0, port = 0;
        if (l != null) lock (l) { gs = l.GsId; ip = l.GsIp; port = l.GsPort; }
        if (pIp != 0) Marshal.WriteInt32((IntPtr)pIp, unchecked((int)ip));
        if (pPort != 0) Marshal.WriteInt16((IntPtr)pPort, unchecked((short)port));
        if (pId != 0) Marshal.WriteInt64((IntPtr)pId, (long)gs);
        return l != null && (gs != 0 || ip != 0 || port != 0);
    }

    // ---------------------------------------------------------------- chat

    private static bool SendChat(ulong id, IntPtr body, int cb)
    {
        if (body == IntPtr.Zero || cb <= 0) return false;
        var bytes = new byte[cb]; Marshal.Copy(body, bytes, 0, cb);
        Note("SendLobbyChatMsg", "SendLobbyChatMsg lobby=" + id + " " + cb + " bytes");
        Enqueue(() => Api("POST", "api/lobbies/" + id + "/chat", new Dictionary<string, object> { ["MessageBase64"] = Convert.ToBase64String(bytes) }));   // the server echoes it to every member, the sender included
        return true;
    }

    /// <summary>lobby_chat event: appends to the lobby chat buffer (the index is the chat id) and posts LobbyChatMsg_t (507).</summary>
    private static void OnChat(object e, ulong from)
    {
        var lobby = J.U64(e, "LobbyId"); if (lobby == 0) lobby = J.U64(J.Get(e, "Lobby"), "SteamId");
        if (lobby == 0) return;
        byte[] data;
        try { var b64 = J.S(e, "PayloadBase64"); data = b64.Length == 0 ? new byte[0] : Convert.FromBase64String(b64); } catch { return; }
        var log = ChatLog.GetOrAdd(lobby, _ => new List<Chat>());
        int index;
        lock (log) { log.Add(new Chat { From = from, Data = data, Type = 1 }); index = log.Count - 1; }   // EChatEntryType ChatMsg
        Hub.Post(507, N.Struct(24, b => { N.W64(b, 0, lobby); N.W64(b, 8, from); b[16] = 1; N.W32(b, 20, index); }));
    }

    private static long GetChatEntry(ulong id, int chatId, long pUser, IntPtr buf, int cb, long pType)
    {
        Chat? c = null;
        if (ChatLog.TryGetValue(id, out var log)) lock (log) if (chatId >= 0 && chatId < log.Count) c = log[chatId];
        if (pUser != 0) Marshal.WriteInt64((IntPtr)pUser, c == null ? 0 : (long)c.From);
        if (pType != 0) Marshal.WriteInt32((IntPtr)pType, c == null ? 0 : c.Type);
        if (c == null) return 0;
        var n = Math.Min(cb, c.Data.Length);
        if (buf != IntPtr.Zero && n > 0) Marshal.Copy(c.Data, 0, buf, n);
        return n;
    }

    // ---------------------------------------------------------------- favorites

    private static string FavoritesPath => N.DataPath("favorite_games.json");

    private static List<ulong[]> LoadFavorites()
    {
        var l = new List<ulong[]>();
        try
        {
            if (N.DataDir.Length > 0 && File.Exists(FavoritesPath))
                foreach (var o in (J.Parse(File.ReadAllText(FavoritesPath)) as System.Collections.IEnumerable) ?? new object[0])
                    if (o is System.Collections.IEnumerable f) { var v = f.Cast<object>().Select(x => Convert.ToUInt64(x)).ToArray(); if (v.Length == 6) l.Add(v); }
        }
        catch { }
        return l;
    }

    private static void SaveFavorites()
    {
        try { if (N.DataDir.Length > 0) File.WriteAllText(FavoritesPath, J.Dump(Favorites)); } catch { }
    }

    /// <summary>GetFavoriteGame: app id, ip, connection port, [query port,] flags, last played time to the out parameters (r[2..]); the 001 shape has no query port.</summary>
    private static bool GetFavorite(int i, bool query, long[] r)
    {
        ulong[] f;
        lock (Favorites) { if (i < 0 || i >= Favorites.Count) return false; f = Favorites[i]; }
        void W32(long p, ulong v) { if (p != 0) Marshal.WriteInt32((IntPtr)p, unchecked((int)(uint)v)); }
        void W16(long p, ulong v) { if (p != 0) Marshal.WriteInt16((IntPtr)p, unchecked((short)(ushort)v)); }
        W32(r[2], f[0]); W32(r[3], f[1]); W16(r[4], f[2]);
        if (query) { W16(r[5], f[3]); W32(r[6], f[4]); W32(r[7], f[5]); } else { W32(r[5], f[4]); W32(r[6], f[5]); }
        return true;
    }

    /// <summary>AddFavoriteGame: (app, ip, connPort, [queryPort,] flags, time); the 001 shape has no query port (0).</summary>
    private static long AddFavorite(bool query, long[] r)
    {
        var f = new ulong[] { (uint)r[1], (uint)r[2], (ushort)r[3], query ? (ushort)r[4] : 0UL, query ? (uint)r[5] : (uint)r[4], query ? (uint)r[6] : (uint)r[5] };
        lock (Favorites) { Favorites.Add(f); SaveFavorites(); }
        return 1;
    }

    private static long RemoveFavorite(long[] r)
    {
        lock (Favorites)
        {
            var g = Favorites.FirstOrDefault(f => f[0] == (uint)r[1] && f[1] == (uint)r[2] && f[2] == (ushort)r[3]);
            if (g != null) { Favorites.Remove(g); SaveFavorites(); }
        }
        return 1;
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

    private static ulong JoinLobby(ulong id, bool plain)
    {
        Note("JoinLobby", "JoinLobby lobby=" + id);
        var call = plain ? 0 : Hub.NewCall();
        Enqueue(() =>
        {
            var l = ParseLobby(Api("POST", "api/lobbies/" + id + "/join", null));
            if (l != null) Cache[id] = l;
            Note("JoinLobby result", "LobbyEnter_t lobby=" + id + " " + (l != null ? "Success" : "Error"));
            var enter = N.Struct(24, b => { N.W64(b, 0, id); b[16] = (byte)(l != null ? 1 : 5); });   // LobbyEnter_t: k_EChatRoomEnterResponseSuccess / Error
            if (plain) Hub.Post(504, enter); else Hub.CompleteCall(call, 504, enter);
            if (l == null) return;
            PostDataUpdate(id, id);
            PostChatUpdate(id, Srv.SelfId, 1);
        });
        return call;
    }

    private static void LeaveLobby(ulong id)
    {
        Note("LeaveLobby", "LeaveLobby lobby=" + id + (id == 0 ? " (invalid id, nothing to leave)" : ""));
        if (id == 0) return;   // a game may call it with an invalid id when the lobby was never entered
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
        if (type == "lobby_chat") { OnChat(e, steam); return; }
        if (type == "lobby_invite")
        {
            var inv = J.U64(e, "LobbyId");
            if (inv != 0 && steam != 0) Hub.Post(503, N.Struct(24, b => { N.W64(b, 0, steam); N.W64(b, 8, inv); N.W64(b, 16, (J.U64(e, "AppId") & 0xFFFFFF) | (1UL << 24)); }));   // LobbyInvite_t: inviter, lobby, game id (app | game-app type)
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

    /// <summary>LobbyCreated_t: completes the call result, or (call 0: the pre-SteamAPICall_t CreateLobby) is posted as a plain callback.</summary>
    private static void Complete(ulong call, int result, ulong lobby)
    {
        Note("Complete", "LobbyCreated_t call=" + call + " result=" + result + " lobby=" + lobby);
        var b = N.Struct(16, x => { BitConverter.GetBytes(result).CopyTo(x, 0); N.W64(x, 8, lobby); });   // 1 = k_EResultOK, 0 = failure
        if (call == 0) Hub.Post(513, b); else Hub.CompleteCall(call, 513, b);
    }


    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Lobby] work failed: " + ex.Message); } finally { Interlocked.Decrement(ref _pending); } } }) { IsBackground = true, Name = "skynet-lobby" }.Start();
        Interlocked.Increment(ref _pending);
        Work.Add(work);
    }

    /// <summary>Test seam: waits until the worker has run everything queued so far.</summary>
    internal static bool Drained(int timeoutMs)
    {
        var end = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < end) { if (Volatile.Read(ref _pending) == 0) return true; Thread.Sleep(5); }
        return false;
    }

    /// <summary>One server call; on 401 the session is re-established once and the call retried (like the legacy client). Timeout 4 s: below the game's own 10 s wait on LobbyCreated_t.</summary>
    private static object? Api(string method, string path, object? body) => Transport(method, path, body);

    private static object? ServerCall(string method, string path, object? body)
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
