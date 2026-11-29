using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// ISteamMatchmakingServers (001..003): the server browser. Follows the legacy steam_api SteamMatchMakingServers (tag legacy-steam-api): the list is
/// `GET api/gameservers?appId=` (logged-on, advertised, lease alive) plus the game server of this process, filtered by the game filter terms (and/or/nand/nor groups,
/// map, gamedir, gametype, gamedata*, gametags*, addr, gameaddr, dedicated, notfull, hasplayers, noplayers, linux, other keys = key/values), one gameserveritem_t per
/// server (380 bytes) kept until ReleaseRequest. Bound by method name; the spec row says which layout it is:
///  - 002/003 (HServerListRequest handles): the Internet, LAN, friends, favorites, history and spectator lists (all the same query; the spectator list keeps the servers
///    that report a spectator port), GetServerDetails, ReleaseRequest, CancelQuery, RefreshQuery, IsRefreshing, GetServerCount, RefreshServer;
///  - 001 (an EMatchMakingType instead of a handle, void list requests, ISteamMatchmakingServerListResponse001) is another ABI and not ported (default slots);
///  - the server queries have the same shape in all three: PingServer (ServerResponded(item) / ServerFailedToRespond), PlayerDetails (AddPlayerToList(name, score,
///    seconds) for each player ordered by SteamID, then PlayersRefreshComplete; PlayersFailedToRespond), ServerRules (RulesResponded(rule, value) sorted by rule, then
///    RulesRefreshComplete; RulesFailedToRespond), CancelServerQuery (no response is called afterwards). The server is found by address (query or game port).
/// Responses are C++ objects (vtable): they are called on the game thread, from <see cref="GamePump"/>, never from the worker that fetched the list.
/// Differences from legacy: the `secure` filter term is treated as satisfied (the emulator never reports a VAC-secure server, the legacy evaluated it literally and the
/// Internet list stayed empty); the LAN list is the same list (nothing is broadcast); ServerFriends has no implementation (default slot). Client side only.
/// r[0] = this.
/// </summary>
internal static class SteamMatchmakingServers
{
    private const int ItemSize = 380;   // gameserveritem_t: pack 1 region puts m_steamID at 364, followed by two friend counts
    private const int MaxFilters = 256, FilterSize = 512, FilterField = 256;
    private const int Responded = 0, FailedToRespond = 1, NoServersListed = 2;   // EMatchMakingServerResponse

    private sealed class ListReq
    {
        public IntPtr Handle, Response;
        public string Kind = "internet";
        public bool Released, Canceled, Refreshing;
        public int Generation;
        public uint AppId;
        public List<Term> Filters = new List<Term>();
        public readonly List<IntPtr> Items = new List<IntPtr>();       // the current list, by index
        public readonly List<IntPtr> Allocated = new List<IntPtr>();   // every item given out, freed at ReleaseRequest
        public readonly List<object> Servers = new List<object>();     // the server rows behind Items
    }

    private sealed class Term { public string Key = "", Value = ""; }
    private sealed class Query { public bool Canceled; }

    private static readonly object Gate = new object();
    private static readonly Dictionary<IntPtr, ListReq> Lists = new Dictionary<IntPtr, ListReq>();
    private static readonly Dictionary<int, Query> Queries = new Dictionary<int, Query>();
    private static long _next = 0x1000;
    private static int _query;

    /// <summary>Where the list comes from (replaceable by a test: no server).</summary>
    internal static Func<uint, List<object>?> Source = Srv.ListGameServers;

    private static void ToGame(Action a) => GamePump.Post(a);

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;   // client-side interface
        var handles = row.ParamTypes.Length > 0 && row.ParamTypes[0] == "HServerListRequest";
        var listRet = row.Ret == "HServerListRequest";
        switch (row.Name)
        {
            case "RequestInternetServerList": return listRet ? (o, r) => Request("internet", (uint)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]) : (Func<IfaceObj, long[], long>?)null;
            case "RequestFriendsServerList": return listRet ? (o, r) => Request("friends", (uint)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]) : (Func<IfaceObj, long[], long>?)null;
            case "RequestFavoritesServerList": return listRet ? (o, r) => Request("favorites", (uint)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]) : (Func<IfaceObj, long[], long>?)null;
            case "RequestHistoryServerList": return listRet ? (o, r) => Request("history", (uint)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]) : (Func<IfaceObj, long[], long>?)null;
            case "RequestSpectatorServerList": return listRet ? (o, r) => Request("spectator", (uint)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]) : (Func<IfaceObj, long[], long>?)null;
            case "RequestLANServerList": return listRet ? (o, r) => Request("lan", (uint)r[1], IntPtr.Zero, 0, (IntPtr)r[2]) : (Func<IfaceObj, long[], long>?)null;
            case "GetServerDetails": return handles ? (o, r) => Details((IntPtr)r[1], (int)r[2]) : (Func<IfaceObj, long[], long>?)null;
            case "ReleaseRequest": return (o, r) => { Release((IntPtr)r[1]); return 0; };
            case "CancelQuery": return handles ? (o, r) => { Cancel((IntPtr)r[1]); return 0; } : (Func<IfaceObj, long[], long>?)null;
            case "RefreshQuery": return handles ? (o, r) => { Refresh((IntPtr)r[1]); return 0; } : (Func<IfaceObj, long[], long>?)null;
            case "IsRefreshing": return handles ? (o, r) => IsRefreshing((IntPtr)r[1]) ? 1 : 0 : (Func<IfaceObj, long[], long>?)null;
            case "GetServerCount": return handles ? (o, r) => ServerCount((IntPtr)r[1]) : (Func<IfaceObj, long[], long>?)null;
            case "RefreshServer": return handles ? (o, r) => { RefreshServer((IntPtr)r[1], (int)r[2]); return 0; } : (Func<IfaceObj, long[], long>?)null;
            case "PingServer": return (o, r) => ServerQuery((uint)r[1], (ushort)r[2], (IntPtr)r[3], PingResult);
            case "PlayerDetails": return (o, r) => ServerQuery((uint)r[1], (ushort)r[2], (IntPtr)r[3], PlayersResult);
            case "ServerRules": return (o, r) => ServerQuery((uint)r[1], (ushort)r[2], (IntPtr)r[3], RulesResult);
            case "CancelServerQuery": return (o, r) => { lock (Gate) if (Queries.TryGetValue((int)r[1], out var q)) q.Canceled = true; return 0; };
        }
        return null;
    }

    // ---------------------------------------------------------------- lists

    private static long Request(string kind, uint appId, IntPtr filters, uint count, IntPtr response)
    {
        if (response == IntPtr.Zero) return 0;
        var req = new ListReq { Handle = (IntPtr)Interlocked.Increment(ref _next), Response = response, Kind = kind, AppId = appId, Filters = ReadFilters(filters, count) };
        lock (Gate) Lists[req.Handle] = req;
        Log.W("[MMS] " + kind + " server list " + req.Handle + " app " + appId + " filters " + req.Filters.Count);
        Begin(req);
        return (long)req.Handle;
    }

    /// <summary>Starts (or restarts) the fetch of a list: a new generation, so answers of an earlier fetch are discarded.</summary>
    private static void Begin(ListReq req)
    {
        int gen;
        lock (Gate)
        {
            if (req.Released) return;
            req.Canceled = false; req.Refreshing = true; gen = ++req.Generation;
            req.Items.Clear(); req.Servers.Clear();
        }
        ThreadPool.QueueUserWorkItem(_ => Fetch(req, gen));
    }

    private static bool Valid(ListReq req, int gen) { lock (Gate) return !req.Released && !req.Canceled && req.Generation == gen; }

    private static void Fetch(ListReq req, int gen)
    {
        var sw = Stopwatch.StartNew();
        List<object>? all = null; var ok = true;
        try { all = Servers(req.AppId); ok = all != null; }
        catch (Exception ex) { Log.W("[MMS] list: " + ex.Message); ok = false; }
        var ping = (int)Math.Max(1, sw.ElapsedMilliseconds);
        var shown = ok ? all!.Where(s => (req.Kind != "spectator" || J.I(s, "SpectatorPort") != 0) && (req.Filters.Count == 0 || Matches(req.Filters, s))).OrderBy(s => J.S(s, "ServerName"), StringComparer.OrdinalIgnoreCase).ToList() : new List<object>();
        var indexes = new List<int>();
        lock (Gate)
        {
            if (req.Released || req.Canceled || req.Generation != gen) return;
            foreach (var s in shown) { var item = NewItem(s, ping); req.Allocated.Add(item); req.Items.Add(item); req.Servers.Add(s); indexes.Add(req.Items.Count - 1); }
            req.Refreshing = false;
        }
        Log.W("[MMS] list " + req.Handle + ": " + (ok ? shown.Count + " of " + all!.Count + " servers" : "failed"));
        var result = !ok ? FailedToRespond : indexes.Count == 0 && req.Kind == "internet" ? NoServersListed : Responded;
        foreach (var i in indexes) ToGame(() => { if (Valid(req, gen)) Call3(req.Response, 0, req.Handle, i); });
        ToGame(() => { if (Valid(req, gen)) Call3(req.Response, 2, req.Handle, result); });
    }

    private static long Details(IntPtr h, int i)
    {
        lock (Gate) return Lists.TryGetValue(h, out var req) && i >= 0 && i < req.Items.Count ? (long)req.Items[i] : 0;
    }

    private static void Release(IntPtr h)
    {
        lock (Gate)
        {
            if (!Lists.TryGetValue(h, out var req)) return;
            Lists.Remove(h); req.Released = true; req.Canceled = true; req.Refreshing = false; req.Generation++;
            foreach (var p in req.Allocated) Marshal.FreeHGlobal(p);
            req.Allocated.Clear(); req.Items.Clear(); req.Servers.Clear();
        }
    }

    /// <summary>CancelQuery: the fetch in flight is abandoned (no more responses) until the next RefreshQuery.</summary>
    private static void Cancel(IntPtr h)
    {
        lock (Gate) if (Lists.TryGetValue(h, out var req)) { req.Canceled = true; req.Refreshing = false; req.Generation++; }
    }

    private static void Refresh(IntPtr h)
    {
        ListReq? req;
        lock (Gate) Lists.TryGetValue(h, out req);
        if (req != null) Begin(req);
    }

    private static bool IsRefreshing(IntPtr h) { lock (Gate) return Lists.TryGetValue(h, out var req) && req.Refreshing && !req.Canceled && !req.Released; }

    private static long ServerCount(IntPtr h) { lock (Gate) return Lists.TryGetValue(h, out var req) ? req.Items.Count : 0; }

    /// <summary>RefreshServer: the server at that index is fetched again; ServerResponded with the new item, or ServerFailedToRespond when it is gone.</summary>
    private static void RefreshServer(IntPtr h, int index)
    {
        ListReq? req; object previous; int gen;
        lock (Gate)
        {
            if (!Lists.TryGetValue(h, out req) || req.Released || req.Canceled || index < 0 || index >= req.Servers.Count) return;
            previous = req.Servers[index]; gen = req.Generation;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            object? updated = null;
            try { updated = Servers(req.AppId)?.FirstOrDefault(s => SameServer(s, previous)); } catch (Exception ex) { Log.W("[MMS] refresh: " + ex.Message); }
            var ok = false;
            lock (Gate)
            {
                if (req.Released || req.Canceled || req.Generation != gen || index >= req.Items.Count) return;
                if (updated != null) { var item = NewItem(updated, 1); req.Allocated.Add(item); req.Items[index] = item; req.Servers[index] = updated; ok = true; }
            }
            ToGame(() => { if (Valid(req, gen)) Call3(req.Response, ok ? 0 : 1, req.Handle, index); });
        });
    }

    private static bool SameServer(object a, object b)
    {
        var ia = J.U64(a, "SteamId"); var ib = J.U64(b, "SteamId");
        return ia != 0 && ib != 0 ? ia == ib : J.U64(a, "IP") == J.U64(b, "IP") && J.I(a, "QueryPort") == J.I(b, "QueryPort") && J.I(a, "Port") == J.I(b, "Port");
    }

    /// <summary>The server's list plus the game server of this process (so its host sees it before the first heartbeat), one entry per SteamID.</summary>
    private static List<object>? Servers(uint appId)
    {
        var all = Source(appId);
        var local = Gs.Listed();
        if (all == null && local == null) return null;
        var l = all ?? new List<object>();
        if (local != null && (appId == 0 || J.U64(local, "AppId") == appId) && !l.Any(s => J.U64(s, "SteamId") == J.U64(local, "SteamId"))) l.Add(local);
        foreach (var s in l) { var id = J.U64(s, "SteamId"); if (id != 0) Net.Endpoints[id] = ((uint)J.U64(s, "IP"), (ushort)J.I(s, "Port")); }
        return l;
    }

    // ---------------------------------------------------------------- server queries (ping, players, rules)

    /// <summary>Looks the server up by address on a worker, then runs <paramref name="deliver"/> (server or null, response object, ping ms) on the game thread unless the query was cancelled.</summary>
    private static long ServerQuery(uint ip, ushort port, IntPtr response, Action<object?, IntPtr, int> deliver)
    {
        if (response == IntPtr.Zero) return -1;
        var q = Interlocked.Increment(ref _query);
        var state = new Query();
        lock (Gate) Queries[q] = state;
        Log.W("[MMS] query " + (ip >> 24) + "." + ((ip >> 16) & 255) + "." + ((ip >> 8) & 255) + "." + (ip & 255) + ":" + port + " query " + q);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var sw = Stopwatch.StartNew();
            object? found = null;
            try { found = Servers(0)?.FirstOrDefault(s => (uint)J.U64(s, "IP") == ip && (J.I(s, "QueryPort") == port || J.I(s, "Port") == port)); } catch (Exception ex) { Log.W("[MMS] query: " + ex.Message); }
            var ping = (int)Math.Max(1, sw.ElapsedMilliseconds);
            ToGame(() =>
            {
                try { if (!state.Canceled) deliver(found, response, ping); }
                finally { lock (Gate) Queries.Remove(q); }
            });
        });
        return q;
    }

    private static void PingResult(object? server, IntPtr response, int ping)
    {
        if (server == null) { Call1(response, 1); return; }
        var item = NewItem(server, ping);
        try { Call2(response, 0, item); } finally { Marshal.FreeHGlobal(item); }
    }

    private static void PlayersResult(object? server, IntPtr response, int ping)
    {
        if (server == null) { Call1(response, 1); return; }
        foreach (var p in J.L(server, "Players").OrderBy(x => J.U64(x, "SteamId")))
        {
            var name = Utf8(J.S(p, "Name"));
            float seconds; try { seconds = Convert.ToSingle(J.Get(p, "TimePlayedSeconds") ?? 0); } catch { seconds = 0; }
            try { Marshal.GetDelegateForFunctionPointer<VPlayer>(Slot(response, 0))(response, name, J.I(p, "Score"), seconds); } finally { Marshal.FreeHGlobal(name); }
        }
        Call1(response, 2);
    }

    private static void RulesResult(object? server, IntPtr response, int ping)
    {
        if (server == null) { Call1(response, 1); return; }
        foreach (var kv in Rules(server).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var k = Utf8(kv.Key); var v = Utf8(kv.Value);
            try { Call3p(response, 0, k, v); } finally { Marshal.FreeHGlobal(k); Marshal.FreeHGlobal(v); }
        }
        Call1(response, 2);
    }

    /// <summary>The server's own key/values plus appid, gamedir, gamename, map, maxplayers, players and version.</summary>
    private static Dictionary<string, string> Rules(object s)
    {
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (J.Get(s, "KeyValues") is IDictionary<string, object> kv) foreach (var p in kv) rules[p.Key] = p.Value?.ToString() ?? "";
        void Add(string k, string v) { if (!rules.ContainsKey(k) && !string.IsNullOrWhiteSpace(v)) rules[k] = v; }
        Add("appid", J.U64(s, "AppId").ToString()); Add("gamedir", J.S(s, "ModDir")); Add("gamename", J.S(s, "Description")); Add("map", J.S(s, "MapName"));
        Add("maxplayers", J.I(s, "MaxPlayers").ToString()); Add("players", Count(s).ToString()); Add("version", J.S(s, "VersionString"));
        return rules;
    }

    private static IntPtr Utf8(string s)
    {
        var b = Encoding.UTF8.GetBytes(s ?? "");
        var p = Marshal.AllocHGlobal(b.Length + 1);
        Marshal.Copy(b, 0, p, b.Length); Marshal.WriteByte(p, b.Length, 0);
        return p;
    }

    // ---------------------------------------------------------------- native: gameserveritem_t and the game's response objects

    private static IntPtr NewItem(object s, int ping)
    {
        var p = Marshal.AllocHGlobal(ItemSize);
        for (var i = 0; i < ItemSize; i += 4) Marshal.WriteInt32(p, i, 0);
        Marshal.WriteInt16(p, 0, unchecked((short)Port(J.I(s, "Port"))));          // m_NetAdr: connection port, query port, ip (host order)
        Marshal.WriteInt16(p, 2, unchecked((short)Port(J.I(s, "QueryPort"))));
        Marshal.WriteInt32(p, 4, unchecked((int)(uint)J.U64(s, "IP")));
        Marshal.WriteInt32(p, 8, ping);
        Marshal.WriteByte(p, 12, 1);                                                // m_bHadSuccessfulResponse
        PutText(p, 14, 32, J.S(s, "ModDir")); PutText(p, 46, 32, J.S(s, "MapName")); PutText(p, 78, 64, J.S(s, "Description"));
        Marshal.WriteInt32(p, 144, unchecked((int)(uint)J.U64(s, "AppId")));
        Marshal.WriteInt32(p, 148, Count(s));                                       // m_nPlayers includes the bots
        Marshal.WriteInt32(p, 152, Math.Max(0, J.I(s, "MaxPlayers")));
        Marshal.WriteInt32(p, 156, Math.Max(0, J.I(s, "BotPlayers")));
        Marshal.WriteByte(p, 160, (byte)(J.B(s, "PasswordProtected") ? 1 : 0));
        Marshal.WriteByte(p, 161, (byte)(J.I(s, "Secure") != 0 ? 1 : 0));
        Marshal.WriteInt32(p, 168, ServerVersion(J.S(s, "VersionString")));
        PutText(p, 172, 64, J.S(s, "ServerName")); PutText(p, 236, 128, J.S(s, "GameTags"));
        Marshal.WriteInt64(p, 364, (long)J.U64(s, "SteamId"));
        return p;
    }

    private static int Port(int v) => v <= 0 ? 0 : Math.Min(65535, v);
    private static int Count(object s) => J.L(s, "Players").Count + Math.Max(0, J.I(s, "BotPlayers"));

    private static void PutText(IntPtr p, int off, int cap, string text)
    {
        var b = Encoding.UTF8.GetBytes(text ?? "");
        var n = Math.Min(b.Length, cap - 1);
        if (n > 0) Marshal.Copy(b, 0, p + off, n);
        Marshal.WriteByte(p, off + n, 0);
    }

    private static int ServerVersion(string v)
    {
        if (int.TryParse(v, out var n)) return n;
        return Version.TryParse(v, out var ver) ? Math.Max(0, ver.Major * 1000000 + Math.Max(0, ver.Minor) * 10000 + Math.Max(0, ver.Build) * 100 + Math.Max(0, ver.Revision)) : 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void V3(IntPtr self, IntPtr a, int b);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void V2(IntPtr self, IntPtr a);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void V1(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void V3p(IntPtr self, IntPtr a, IntPtr b);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void VPlayer(IntPtr self, IntPtr name, int score, float seconds);   // ISteamMatchmakingPlayersResponse::AddPlayerToList

    private static IntPtr Slot(IntPtr self, int i) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(self), i * 8);
    /// <summary>ISteamMatchmakingServerListResponse slot i (ServerResponded 0, RefreshComplete 2): (this, hRequest, int).</summary>
    private static void Call3(IntPtr self, int i, IntPtr h, int v) => Marshal.GetDelegateForFunctionPointer<V3>(Slot(self, i))(self, h, v);
    /// <summary>ISteamMatchmakingPingResponse::ServerResponded(gameserveritem_t&amp;).</summary>
    private static void Call2(IntPtr self, int i, IntPtr item) => Marshal.GetDelegateForFunctionPointer<V2>(Slot(self, i))(self, item);
    /// <summary>A response method without arguments: ServerFailedToRespond / PlayersFailedToRespond / PlayersRefreshComplete / RulesFailedToRespond / RulesRefreshComplete (slot 1 or 2).</summary>
    private static void Call1(IntPtr self, int i) => Marshal.GetDelegateForFunctionPointer<V1>(Slot(self, i))(self);
    /// <summary>ISteamMatchmakingRulesResponse::RulesResponded(rule, value).</summary>
    private static void Call3p(IntPtr self, int i, IntPtr a, IntPtr b) => Marshal.GetDelegateForFunctionPointer<V3p>(Slot(self, i))(self, a, b);

    // ---------------------------------------------------------------- filters (MatchMakingKeyValuePair_t = char[256] key, char[256] value; ppchFilters points to the first pair)

    private static List<Term> ReadFilters(IntPtr filters, uint count)
    {
        var l = new List<Term>();
        if (filters == IntPtr.Zero || count == 0 || count > MaxFilters) return l;
        var first = Marshal.ReadIntPtr(filters);
        if (first == IntPtr.Zero) return l;
        for (var i = 0; i < count; i++) l.Add(new Term { Key = Fixed(first + i * FilterSize), Value = Fixed(first + i * FilterSize + FilterField) });
        return l;
    }

    private static string Fixed(IntPtr p)
    {
        var b = new byte[FilterField]; Marshal.Copy(p, b, 0, b.Length);
        var n = Array.IndexOf(b, (byte)0);
        return Encoding.UTF8.GetString(b, 0, n < 0 ? b.Length : n);
    }

    private static bool Matches(List<Term> terms, object s)
    {
        for (var pos = 0; pos < terms.Count;) if (!Eval(terms, s, ref pos, terms.Count)) return false;
        return true;
    }

    private static bool Eval(List<Term> t, object s, ref int pos, int limit)
    {
        if (pos >= limit) return false;
        var term = t[pos++];
        var key = term.Key.Trim().ToLowerInvariant();
        if (key != "and" && key != "or" && key != "nand" && key != "nor") return Atom(key, term.Value, s);
        if (!int.TryParse(term.Value, out var len) || len < 0) return false;
        var end = Math.Min(limit, pos + len);
        var vals = new List<bool>();
        while (pos < end) vals.Add(Eval(t, s, ref pos, end));
        if (vals.Count == 0) return false;
        return key == "and" ? vals.All(v => v) : key == "or" ? vals.Any(v => v) : key == "nand" ? !vals.All(v => v) : !vals.Any(v => v);
    }

    private static bool Atom(string key, string value, object s)
    {
        value = value ?? "";
        var players = Count(s);
        switch (key)
        {
            case "map": return Eq(J.S(s, "MapName"), value);
            case "gamedir": return Eq(J.S(s, "ModDir"), value);
            case "gametype": return Eq(J.S(s, "Product"), value) || Eq(J.S(s, "Description"), value);
            case "gamedataand": return All(J.S(s, "GameData"), value);
            case "gamedataor": return Any(J.S(s, "GameData"), value);
            case "gamedatanor": return !Any(J.S(s, "GameData"), value);
            case "gametagsand": return All(J.S(s, "GameTags"), value);
            case "gametagsnor": return !Any(J.S(s, "GameTags"), value);
            case "addr": return Addr((uint)J.U64(s, "IP"), J.I(s, "QueryPort"), value);
            case "gameaddr": return Addr((uint)J.U64(s, "IP"), J.I(s, "Port"), value);
            case "dedicated": return J.B(s, "Dedicated");
            case "secure": return true;   // deviation from the legacy (see the class comment): the emulator never reports a VAC-secure server
            case "notfull": return J.I(s, "MaxPlayers") > 0 && players < J.I(s, "MaxPlayers");
            case "hasplayers": return players > 0;
            case "noplayers": return players == 0;
            case "linux": { var os = KeyValue(s, "os"); return os != null && (Eq(os, "l") || Eq(os, "linux")); }
            default: { var v = KeyValue(s, key); return v != null && Eq(v, value); }
        }
    }

    private static string? KeyValue(object s, string key)
    {
        if (J.Get(s, "KeyValues") is IDictionary<string, object> kv)
            foreach (var p in kv) if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) return p.Value?.ToString();
        return null;
    }

    private static bool Eq(string a, string b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    private static List<string> Split(string v) => (v ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length != 0).ToList();
    private static bool Has(string src, string v) => (src ?? "").IndexOf(v ?? "", StringComparison.OrdinalIgnoreCase) >= 0;
    private static bool All(string src, string values) { var o = Split(values); return o.Count > 0 && o.All(v => Has(src, v)); }
    private static bool Any(string src, string values) => Split(values).Any(v => Has(src, v));

    private static bool Addr(uint ip, int port, string expected)
    {
        var a = (ip >> 24) + "." + ((ip >> 16) & 255) + "." + ((ip >> 8) & 255) + "." + (ip & 255);
        return Eq(expected, a) || Eq(expected, a + ":" + port);
    }
}
