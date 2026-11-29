using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// ISteamMatchmaking 009, host-alone method set (the create-game path of Farm Together). Follows the logic of the legacy
/// steam_api SteamMatchmaking (tag legacy-steam-api) against the same server endpoints and payloads:
///  - SetLobbyData with lobby id 0 is buffered (the game sets its session properties before CreateLobby) and sent as the initial
///    LobbyData of POST api/lobbies; with a real id the cached lobby changes, LobbyDataUpdate_t (505) is posted, PUT api/lobbies/{id}/data
///    runs on the worker thread and the lobby is re-read (GET api/lobbies/{id}) which posts 505 again.
///  - CreateLobby returns a SteamAPICall_t at once; the worker POSTs api/lobbies, caches the lobby, posts LobbyEnter_t (504) and
///    LobbyDataUpdate_t (505) and then completes the call result LobbyCreated_t (513) (Fail/0 when the server did not answer).
///  - SetLobbyJoinable: cache + 505, PUT api/lobbies/{id}/settings {Joinable}, re-read.
///  - Owner/member/limit getters read the cache (a miss queues a GET refresh), like the legacy lobby cache.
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
    }

    private static readonly ConcurrentDictionary<ulong, Lobby> Cache = new ConcurrentDictionary<ulong, Lobby>();
    private static readonly ConcurrentDictionary<string, string> DataAwaiting = new ConcurrentDictionary<string, string>();
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Work = new System.Collections.Concurrent.BlockingCollection<Action>();
    private static readonly ConcurrentDictionary<string, int> Counts = new ConcurrentDictionary<string, int>();
    private static int _started;

    public static Func<IfaceObj, long[], long>? Find(string method)
    {
        switch (method)
        {
            case "CreateLobby": return (o, r) => (long)CreateLobby((int)r[1], (int)r[2]);
            case "SetLobbyData": return (o, r) => SetLobbyData((ulong)r[1], N.ReadStr(r[2]), N.ReadStr(r[3])) ? 1 : 0;
            case "SetLobbyJoinable": return (o, r) => SetLobbyJoinable((ulong)r[1], (byte)r[2] != 0) ? 1 : 0;
            case "GetLobbyOwner": return (o, r) => Id(r[1], Get((ulong)r[2])?.Owner ?? 0);
            case "GetNumLobbyMembers": return (o, r) => Get((ulong)r[1])?.Members.Count ?? 0;
            case "GetLobbyMemberByIndex": return (o, r) => { var l = Get((ulong)r[2]); var i = (int)r[3]; return Id(r[1], l != null && i >= 0 && i < l.Members.Count ? l.Members[i] : 0); };
            case "GetLobbyMemberLimit": return (o, r) => Get((ulong)r[1])?.Max ?? 0;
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
            Hub.Post(504, Struct(24, b => { W64(b, 0, l.Id); b[16] = 1; }));   // LobbyEnter_t: chat permissions 0, not locked, response Success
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

    private static bool SetLobbyJoinable(ulong id, bool joinable)
    {
        Note("SetLobbyJoinable", "SetLobbyJoinable lobby=" + id + " " + joinable);
        if (Get(id) is Lobby l) { l.Joinable = joinable; PostDataUpdate(id, id); }
        Enqueue(() => { if (Api("PUT", "api/lobbies/" + id + "/settings", new Dictionary<string, object> { ["Joinable"] = joinable }) != null) Refresh(id); });
        return true;
    }

    /// <summary>Cache read; a miss queues a refresh from the server.</summary>
    private static Lobby? Get(ulong id)
    {
        if (Cache.TryGetValue(id, out var l)) return l;
        if (id != 0) Enqueue(() => Refresh(id, false));
        return null;
    }

    private static void Refresh(ulong id, bool notify = true)
    {
        var l = ParseLobby(Api("GET", "api/lobbies/" + id, null));
        if (l == null) return;
        Cache[l.Id] = l;
        if (notify) PostDataUpdate(id, id);
    }

    // The lobby id doubles as the member id for lobby metadata changes (Steam semantics).
    private static void PostDataUpdate(ulong lobby, ulong member) => Hub.Post(505, Struct(24, b => { W64(b, 0, lobby); W64(b, 8, member); b[16] = 1; }));

    private static void Complete(ulong call, int result, ulong lobby)
    {
        Note("Complete", "LobbyCreated_t call=" + call + " result=" + result + " lobby=" + lobby);
        Hub.CompleteCall(call, 513, Struct(16, b => { BitConverter.GetBytes(result).CopyTo(b, 0); W64(b, 8, lobby); }));   // 1 = k_EResultOK, 0 = failure
    }

    private static byte[] Struct(int size, Action<byte[]> fill) { var b = new byte[size]; fill(b); return b; }
    private static void W64(byte[] b, int at, ulong v) => BitConverter.GetBytes(v).CopyTo(b, at);

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Lobby] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-lobby" }.Start();
        Work.Add(work);
    }

    /// <summary>One server call; on 401 the session is re-established once and the call retried (like the legacy client). Timeout 4 s: below the game's own 10 s wait on LobbyCreated_t.</summary>
    private static object? Api(string method, string path, object? body, bool retry = true)
    {
        Srv.EnsureSession(3000);
        var t = Srv.Send(method, path, body, 4000, out var st);
        if (st == 401) { Log.W("[Lobby] " + method + " " + path + " -> 401, session reset"); Srv.HasSession = false; Srv.Token = ""; return retry ? Api(method, path, body, false) : null; }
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
        foreach (var m in J.L(o, "Members")) l.Members.Add(J.U64(m, "SteamId"));
        return l;
    }
}
