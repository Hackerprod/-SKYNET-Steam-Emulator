using SKYNET.Iface;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

internal sealed class SUser : ICloneable
{
    public ulong Id; public string Name = ""; public int State, Rel; public bool HasFriend; public uint App, GsIp; public ulong Lobby, GsId; public ushort GsPort;
    public int Level; public Dictionary<string, string> Rich = new Dictionary<string, string>();

    public static SUser From(object? o)
    {
        var u = new SUser
        {
            Id = J.U64(o, "SteamId"), Name = J.S(o, "PersonaName"), State = J.I(o, "PersonaState"), Rel = J.I(o, "FriendRelationship"),
            HasFriend = J.B(o, "HasFriend"), App = (uint)J.U64(o, "AppId"), Lobby = J.U64(o, "LobbyId"), GsId = J.U64(o, "GameServerSteamId"),
            GsIp = (uint)J.U64(o, "GameServerIp"), GsPort = (ushort)J.U64(o, "GameServerPort"), Level = J.I(o, "PlayerLevel"),
        };
        if (u.Id == 0) { var a = J.U64(o, "AccountId"); if (a != 0) u.Id = 76561197960265728UL + a; }
        if (J.Get(o, "RichPresence") is IDictionary<string, object> rp) foreach (var kv in rp) u.Rich[kv.Key] = kv.Value?.ToString() ?? "";
        return u;
    }

    public object Clone() { var u = (SUser)MemberwiseClone(); u.Rich = new Dictionary<string, string>(Rich); return u; }

    /// <summary>Relationship of a user as the game sees it.</summary>
    public int Relationship => Rel == 0 ? (HasFriend ? 3 : 0) : Rel;
}

/// <summary>Friends model fed by GET api/friends, answering the ISteamFriends calls.</summary>
internal static class Social
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "GetPersonaName": return (o, r) => GetPersonaName(r);
            case "GetPersonaState": return (o, r) => GetPersonaState(r);
            // v001 has no flags parameter on these three: it means the friends
            case "GetFriendCount": return row.ParamNames.Length == 0 ? (o, r) => GetFriendCount(new long[] { r[0], Friends }) : (o, r) => GetFriendCount(r);
            case "GetFriendByIndex": return row.ParamNames.Length == 1 ? (o, r) => GetFriendByIndex(new long[] { r[0], r[1], r[2], Friends }) : (o, r) => GetFriendByIndex(r);
            case "GetFriendRelationship": return (o, r) => GetFriendRelationship(r);
            case "GetFriendPersonaState": return (o, r) => GetFriendPersonaState(r);
            case "GetFriendPersonaName": return (o, r) => GetFriendPersonaName(r);
            case "HasFriend": return row.ParamNames.Length == 1 ? (o, r) => HasFriend(new long[] { r[0], r[1], Friends }) : (o, r) => HasFriend(r);
            case "GetFriendRichPresence": return (o, r) => GetFriendRichPresence(r);
            case "GetFriendGamePlayed": return row.ParamNames.Length == 2 ? (o, r) => GetFriendGamePlayed(r) : null;   // v001..004 have separate out pointers instead of FriendGameInfo_t: left default
            case "SetRichPresence": return (o, r) => SetRichPresence(r);
            case "RequestUserInformation": return (o, r) => RequestUserInformation(r);
            case "IsUserInSource": return (o, r) => IsUserInSource(r);
            case "GetSmallFriendAvatar": return (o, r) => GetSmallFriendAvatar(r);
            case "GetMediumFriendAvatar": return (o, r) => GetMediumFriendAvatar(r);
            case "GetLargeFriendAvatar": return (o, r) => GetLargeFriendAvatar(r);
            case "ActivateGameOverlay": return (o, r) => ActivateGameOverlay(r);
            case "ActivateGameOverlayToUser": return (o, r) => ActivateGameOverlayToUser(r);
            case "ActivateGameOverlayToWebPage": return (o, r) => ActivateGameOverlayToWebPage(r);
            case "ActivateGameOverlayToStore": return (o, r) => ActivateGameOverlayToStore(r);
            case "ActivateGameOverlayInviteDialog": case "ActivateGameOverlayRemotePlayTogetherInviteDialog": return (o, r) => ActivateGameOverlayInviteDialog(r);
            case "ActivateGameOverlayInviteDialogConnectString": return (o, r) => ActivateGameOverlayInviteDialogConnectString(r);
            case "GetFriendRichPresenceKeyCount": return (o, r) => RichOf((ulong)r[1]).Count;
            case "GetFriendRichPresenceKeyByIndex": return (o, r) => { var rp = RichOf((ulong)r[1]); var i = (int)r[2]; return (long)N.Str(i >= 0 && i < rp.Count ? rp.Keys.ElementAt(i) : ""); };
            case "GetFriendCountFromSource": return (o, r) => Lobbies.VisibleMembers((ulong)r[1]).Count;
            case "GetFriendFromSourceByIndex": return (o, r) => { var m = Lobbies.VisibleMembers((ulong)r[2]); var i = (int)r[3]; Marshal.WriteInt64((IntPtr)r[1], (long)(i >= 0 && i < m.Count ? m[i] : 0)); return r[1]; };
            case "GetFriendSteamLevel": return (o, r) => FriendLevel((ulong)r[1]);
            case "GetPlayerNickname": return (o, r) => 0;   // NULL: no nickname set (an empty string would read as a nickname)
            case "SetListenForFriendsMessages": return (o, r) => 1;
            case "GetFriendsGroupIDByIndex": return (o, r) => -1;   // k_FriendsGroupID_Invalid: there are no groups
            case "InviteUserToGame": return (o, r) => InviteUserToGame((ulong)r[1], N.ReadStr(r[2]));
            case "SetPersonaName": return (o, r) => SetPersonaName(o, N.ReadStr(r[1]), true);
            case "SetPersonaName_old": return (o, r) => SetPersonaName(o, N.ReadStr(r[1]), false);
            // clan chat: there are no clans; joining completes with "does not exist", leaving and closing succeed, the history is empty
            case "JoinClanChatRoom": return (o, r) => { var c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, 342, N.Struct(12, b => { N.W64(b, 0, (ulong)r[1]); N.W32(b, 8, 2); })); return (long)c; };   // JoinClanChatRoomCompletionResult_t: DoesntExist
            case "LeaveClanChatRoom": case "CloseClanChatWindowInSteam": return (o, r) => 1;
            case "GetClanChatMessage": return (o, r) => { if (r[5] != 0) Marshal.WriteInt32((IntPtr)r[5], 1); if (r[6] != 0) Marshal.WriteInt64((IntPtr)r[6], 0); return 0; };   // EChatEntryType ChatMsg, no chatter
            case "GetClanActivityCounts": return (o, r) => { for (var i = 2; i <= 4; i++) if (r[i] != 0) Marshal.WriteInt32((IntPtr)r[i], 0); return 0; };
        }
        return null;
    }

    private const long Friends = 0x04;   // EFriendFlags immediate

    private static Dictionary<string, string> RichOf(ulong id) => id == Srv.SelfId ? new Dictionary<string, string>(OwnRich) : Find(id)?.Rich ?? new Dictionary<string, string>();

    private static long FriendLevel(ulong id)
    {
        QueueRefresh();
        return Math.Max(0, id == Srv.SelfId ? Srv.PlayerLevel : Find(id)?.Level ?? 0);
    }

    /// <summary>bool InviteUserToGame(CSteamID friend, const char* connectString): POST api/game-invites on a worker, answered true at once (the game thread never waits for the server).</summary>
    private static long InviteUserToGame(ulong friend, string connect)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Srv.Call("POST", "api/game-invites", new Dictionary<string, object> { ["InviteeSteamId"] = friend, ["ConnectString"] = connect ?? "" }, 5000, out var st);
            Log.W("InviteUserToGame friend=" + friend + " status=" + st);
        });
        return 1;
    }

    /// <summary>SetPersonaName(name): the local name changes at once, SetPersonaNameResponse_t (347) completes the call (versions that return one) and the server is told on a worker.</summary>
    private static long SetPersonaName(IfaceObj o, string name, bool call)
    {
        var ok = !string.IsNullOrWhiteSpace(name);
        ulong c = 0;
        if (call) { c = Hub.NewCall(o.Gs); Hub.CompleteCall(c, 347, N.Struct(8, b => { b[0] = (byte)(ok ? 1 : 0); b[1] = (byte)(ok ? 1 : 0); N.W32(b, 4, ok ? 1 : 2); })); }
        if (!ok) return (long)c;
        Srv.SelfName = name;
        Hub.Post(304, Hub.Persona(Srv.SelfId, 0x01));
        ThreadPool.QueueUserWorkItem(_ => { Srv.Call("PATCH", "api/users/me/persona", new Dictionary<string, object> { ["PersonaName"] = name }, 5000, out var st); Log.W("SetPersonaName status=" + st); });
        return (long)c;
    }

    private static volatile Dictionary<ulong, SUser> _by = new Dictionary<ulong, SUser>();
    private static volatile List<SUser> _sorted = new List<SUser>();
    private static readonly ConcurrentDictionary<ulong, SUser> Strangers = new ConcurrentDictionary<ulong, SUser>();
    private static readonly ConcurrentDictionary<ulong, byte> Fetching = new ConcurrentDictionary<ulong, byte>();
    private static int _refreshing;
    private static long _lastRefreshTick;
    private static readonly object Gate = new object();

    private static readonly object FetchGate = new object();
    private static int _actSeq;

    /// <summary>Fetch api/friends and (emit) post PersonaStateChange_t for every difference, one per changed user. Users with a friend action in flight keep their optimistic relationship; a snapshot that began before an action resolved is dropped (the resync that follows re-reads).</summary>
    public static bool Refresh(bool emit)
    {
        lock (FetchGate)
        {
            var seq = Volatile.Read(ref _actSeq);
            var raw = Srv.FriendsRaw();
            if (raw == null) return false;
            lock (Gate)
            {
                if (seq != _actSeq) { Log.W("friends snapshot dropped: an action resolved meanwhile"); return false; }
                var old = _by;
                var by = new Dictionary<ulong, SUser>();
                foreach (var o in raw) { var u = SUser.From(o); if (u.Id != 0) by[u.Id] = u; }
                foreach (var kv in Pending) by[kv.Key] = WithRel(by.TryGetValue(kv.Key, out var cur) ? cur : old.TryGetValue(kv.Key, out var prev) ? prev : null, kv.Key, kv.Value.LocalRel);
                Apply(old, by, emit);
                _lastRefreshTick = Environment.TickCount;
                return true;
            }
        }
    }

    /// <summary>Install a new model and post one PersonaStateChange_t per difference (a user that disappeared reports a relationship change). Caller holds Gate.</summary>
    private static void Apply(Dictionary<ulong, SUser> old, Dictionary<ulong, SUser> by, bool emit)
    {
        _by = by;
        _sorted = by.Values.OrderBy(u => u.Name ?? "", StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Id).ToList();
        if (!emit) return;
        foreach (var kv in by)
        {
            old.TryGetValue(kv.Key, out var o);
            var f = Diff(o, kv.Value);
            if (f != 0) { Hub.Post(304, Hub_Persona(kv.Key, f)); Log.W("persona diff id=" + kv.Key + " flags=0x" + f.ToString("X")); }
            // a game re-reads rich presence keys such as "lobby" only on FriendRichPresenceUpdate_t (336), never on PersonaStateChange_t; Steam sends 336 whenever a friend's rich presence changes
            if (!SameRich(o?.Rich, kv.Value.Rich)) { var b = new byte[16]; BitConverter.GetBytes(kv.Key).CopyTo(b, 0); BitConverter.GetBytes(Srv.C.ReportedAppId).CopyTo(b, 8); Hub.Post(336, b); }
        }
        foreach (var kv in old)
            if (!by.ContainsKey(kv.Key)) Hub.Post(304, Hub_Persona(kv.Key, 0x200));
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
                try { if (FetchStranger(id)) Hub.Post(304, Hub.Persona(id, 0x01)); }   // games that built a list with the placeholder name rebuild it on this
                finally { Fetching.TryRemove(id, out var _x); }
            });
        return new SUser { Id = id, Name = "Player " + (uint)(id & 0xFFFFFFFF), Rel = 0 };
    }

    private static bool FetchStranger(ulong id)
    {
        var o = Srv.UserRaw(id);
        if (o == null) return false;
        Strangers[id] = SUser.From(o);
        return true;
    }

    /// <summary>Synchronous: make the names of these users resolvable (fetched in parallel, 2 s in total) for a caller that reads them once, e.g. a leaderboard list built when its call result arrives.</summary>
    public static void Prefetch(IEnumerable<ulong> ids)
    {
        if (!Srv.HasSession) return;
        var todo = ids.Where(i => i != 0 && i != Srv.SelfId && !_by.ContainsKey(i) && !Strangers.ContainsKey(i)).Distinct().ToList();
        if (todo.Count == 0) return;
        var tasks = todo.Select(i => Task.Run(() => { try { FetchStranger(i); } catch (Exception ex) { Log.W("prefetch " + i + ": " + ex.Message); } })).ToArray();
        Task.WaitAll(tasks, 2000);
    }

    /// <summary>bool IsUserInSource(CSteamID steamIDUser, CSteamID steamIDSource): the sources a game asks about are lobbies.</summary>
    public static long IsUserInSource(long[] r) => Lobbies.IsMember((ulong)r[2], (ulong)r[1]) ? 1 : 0;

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

    public static long GetPersonaName(long[] r) { var s = Srv.SelfName; return (long)N.Str(s); }
    public static long GetPersonaState(long[] r) { return 1; }

    public static long GetFriendCount(long[] r)
    {
        var flags = (int)r[1];
        QueueRefresh();
        var n = flags == 0 ? 0 : Matching(flags).Count;
        return n;
    }

    public static long GetFriendByIndex(long[] r)
    {
        var hidden = (IntPtr)r[1]; var i = (int)r[2]; var flags = (int)r[3];
        var list = Matching(flags);
        ulong id = i >= 0 && i < list.Count ? list[i].Id : 0;
        Marshal.WriteInt64(hidden, (long)id);
        return (long)hidden;
    }

    public static long GetFriendRelationship(long[] r)
    {
        var id = (ulong)r[1]; var u = Find(id); var rel = u == null ? 0 : u.Relationship;
        // UI accommodation (kept from the legacy default FriendOutgoingAsFriend=true): an outgoing request (4) is reported as friend (3), so a profile page
        // offers cancel/remove for it and "add" only for strangers; enumerations and flags keep the real 4.
        return rel == 4 ? 3 : rel;
    }

    public static long GetFriendPersonaState(long[] r)
    {
        var id = (ulong)r[1]; var st = id == Srv.SelfId ? 1 : (Find(id)?.State ?? 0);
        return st;
    }

    public static long GetFriendPersonaName(long[] r)
    {
        var id = (ulong)r[1]; var u = Find(id);
        var name = id == Srv.SelfId ? Srv.SelfName : (string.IsNullOrWhiteSpace(u?.Name) ? "Player " + (uint)(id & 0xFFFFFFFF) : u!.Name);
        return (long)N.Str(name);
    }

    public static long GetSmallFriendAvatar(long[] r) => Avatars.Handle((ulong)r[1], 0);
    public static long GetMediumFriendAvatar(long[] r) => Avatars.Handle((ulong)r[1], 1);
    public static long GetLargeFriendAvatar(long[] r) => Avatars.Handle((ulong)r[1], 2);

    public static long HasFriend(long[] r)
    {
        var id = (ulong)r[1]; var flags = (int)r[2];
        var u = Find(id); var ok = u != null && Matches(u, flags);
        return ok ? 1 : 0;
    }

    public static long GetFriendRichPresence(long[] r)
    {
        var id = (ulong)r[1]; var key = N.ReadStr(r[2]); var u = Find(id);
        var v = u != null && u.Rich.TryGetValue(key, out var x) ? x : "";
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
                var app = self ? Srv.C.ReportedAppId : u!.App;
                Marshal.WriteInt64(p, 0, (long)(((ulong)app & 0xFFFFFF) | (1UL << 24)));
                if (!self) { Marshal.WriteInt32(p, 8, (int)u!.GsIp); Marshal.WriteInt16(p, 12, (short)u.GsPort); Marshal.WriteInt16(p, 14, (short)u.GsPort); Marshal.WriteInt64(p, 16, (long)u.Lobby); }
            }
        }
        return ok ? 1 : 0;
    }

    // ---- own rich presence: queued and sent to PUT api/presence ----

    private static readonly ConcurrentDictionary<string, string> PendingPresence = new ConcurrentDictionary<string, string>();
    private static readonly AutoResetEvent PresenceSignal = new AutoResetEvent(false);
    private static int _presenceStarted;
    public static readonly ConcurrentDictionary<string, string> OwnRich = new ConcurrentDictionary<string, string>();

    public static long SetRichPresence(long[] r)
    {
        var key = N.ReadStr(r[1]); var val = N.ReadStr(r[2]);
        if (string.IsNullOrEmpty(key)) return 0;
        OwnRich[key] = val ?? "";
        PendingPresence[key] = val ?? "";
        Log.W("SetRichPresence " + key + "=" + (val ?? ""));
        if (Interlocked.Exchange(ref _presenceStarted, 1) == 0) new Thread(PresenceLoop) { IsBackground = true, Name = "skynet-presence" }.Start();
        PresenceSignal.Set();
        return 1;
    }

    private static void PresenceLoop()
    {
        while (true)
        {
            PresenceSignal.WaitOne(250);
            if (PendingPresence.IsEmpty) continue;
            if (!Srv.HasSession) { Thread.Sleep(200); continue; }
            foreach (var key in PendingPresence.Keys.ToList())
            {
                if (!PendingPresence.TryRemove(key, out var value)) continue;
                Srv.Send("PUT", "api/presence", new Dictionary<string, object> { ["Key"] = key, ["Value"] = value }, 5000, out var st);
                Log.W("PUT api/presence " + key + "=" + value + " status=" + st);
            }
            if (PendingPresence.IsEmpty)
            {
                var me = Srv.UserRaw(Srv.SelfId);
                var rp = J.Get(me, "RichPresence") as IDictionary<string, object>;
                Log.W("server rich presence of self: keys=" + (rp?.Count ?? -1) + " status=" + (rp != null && rp.TryGetValue("status", out var sv) ? sv : "<none>") + " lobby=" + (rp != null && rp.TryGetValue("lobby", out var lv) ? lv : "<none>"));
            }
        }
    }

    /// <summary>False when we already have the user, true while it is being fetched.</summary>
    public static long RequestUserInformation(long[] r)
    {
        var id = (ulong)r[1];
        if (id == Srv.SelfId) { return 0; }
        var known = _by.ContainsKey(id) || Strangers.ContainsKey(id);
        if (!known) Find(id);
        return known ? 0 : 1;
    }

    /// <summary>void ActivateGameOverlayToUser(const char* pchDialog, CSteamID steamID)</summary>
    public static long ActivateGameOverlayToUser(long[] r)
    {
        var dialog = N.ReadStr(r[1]).Trim().ToLowerInvariant(); var id = (ulong)r[2];
        Log.W("ActivateGameOverlayToUser dialog=" + dialog + " id=" + id);
        if (!FriendDialog(dialog, id)) OverlayHost.UserDialog(dialog, id);   // steamid, chat, jointrade, stats, achievements, anything else: the profile window
        return 0;
    }

    // ---- overlay dialogs (windows drawn by OverlayHost) ----

    /// <summary>void ActivateGameOverlay(const char* pchDialog)</summary>
    public static long ActivateGameOverlay(long[] r) { var d = N.ReadStr(r[1]); Log.W("ActivateGameOverlay dialog=" + d); OverlayHost.Dialog(d); return 0; }

    /// <summary>void ActivateGameOverlayToWebPage(const char* pchURL[, mode])</summary>
    public static long ActivateGameOverlayToWebPage(long[] r) { var u = N.ReadStr(r[1]); Log.W("ActivateGameOverlayToWebPage " + u); OverlayHost.ShowWebPage(u); return 0; }

    /// <summary>void ActivateGameOverlayToStore(AppId_t nAppID[, flag])</summary>
    public static long ActivateGameOverlayToStore(long[] r) { Log.W("ActivateGameOverlayToStore app=" + (uint)r[1]); OverlayHost.ShowStore((uint)r[1]); return 0; }

    /// <summary>ActivateGameOverlayInviteDialog / ...RemotePlayTogetherInviteDialog(CSteamID steamIDLobby)</summary>
    public static long ActivateGameOverlayInviteDialog(long[] r) { Log.W("ActivateGameOverlayInviteDialog lobby=" + (ulong)r[1]); OverlayHost.ShowInvite((ulong)r[1], null); return 0; }

    /// <summary>void ActivateGameOverlayInviteDialogConnectString(const char* pchConnectString)</summary>
    public static long ActivateGameOverlayInviteDialogConnectString(long[] r) { var c = N.ReadStr(r[1]); Log.W("ActivateGameOverlayInviteDialogConnectString " + c); OverlayHost.ShowInvite(0, c); return 0; }

    public static List<SUser> All() => _sorted;

    // ---- ActivateGameOverlayToUser friend dialogs: friendadd / friendremove / friendrequestaccept / friendrequestignore ----
    // Port of the legacy FriendActions + StateCache.BeginLocal/ResolveAction: optimistic relationship in the model (+ PersonaStateChange_t
    // 0x200), one FIFO thread POSTs api/friends/*, a failure restores the confirmed entry, then the model is re-read from the server.

    private enum FKind { Add, Remove, Accept, Ignore }
    private sealed class FItem { public ulong Id; public FKind Kind; public int Desired, Epoch, Resolved; }
    private sealed class Pend { public int Epoch, Count, LocalRel, Created; public bool Failed; public SUser? Confirmed; }
    private static readonly Dictionary<ulong, Pend> Pending = new Dictionary<ulong, Pend>();
    private static readonly BlockingCollection<FItem> Queue = new BlockingCollection<FItem>();
    private static int _epoch, _executor, _resyncRunning, _resyncWanted;

    private static string Dialog(FKind k) => k == FKind.Add ? "friendadd" : k == FKind.Accept ? "friendrequestaccept" : k == FKind.Ignore ? "friendrequestignore" : "friendremove";

    /// <summary>Copy of a user (or a nameless placeholder) carrying the given relationship.</summary>
    private static SUser WithRel(SUser? src, ulong id, int rel)
    {
        var u = src == null ? new SUser { Id = id } : (SUser)src.Clone();
        u.Rel = rel; u.HasFriend = rel == 3;
        return u;
    }

    private static void Put(Dictionary<ulong, SUser> copy, ulong id, SUser? u) { if (u == null) copy.Remove(id); else copy[id] = u; }

    /// <summary>0 = optimistic, 1 = unoptimistic, 2 = skip + resync. A stale model must not make a button dead: a press the model
    /// contradicts still POSTs (the server decides) and a resync repairs the model.</summary>
    private static int Plan(FKind k, int rel, out int desired)
    {
        desired = 0;
        switch (k)
        {
            case FKind.Add:
                if (rel == 0) { desired = 4; return 0; }
                if (rel == 2) { desired = 3; return 0; }   // the server accepts the reverse request
                return 2;
            case FKind.Accept: if (rel == 2) { desired = 3; return 0; } return 1;
            case FKind.Ignore: if (rel == 2) { desired = 0; return 0; } return 1;
            default: if (rel == 3 || rel == 4 || rel == 2) { desired = 0; return 0; } return 1;   // unfriend / cancel / decline
        }
    }

    /// <summary>ISteamFriends::ActivateGameOverlayToUser(dialog, steamID) for the friend dialogs (the game thread). False = not a friend dialog.</summary>
    public static bool FriendDialog(string dialog, ulong id)
    {
        FKind kind;
        switch (dialog)
        {
            case "friendadd": kind = FKind.Add; break;
            case "friendremove": kind = FKind.Remove; break;
            case "friendrequestaccept": kind = FKind.Accept; break;
            case "friendrequestignore": kind = FKind.Ignore; break;
            default:
                if (dialog.StartsWith("friend", StringComparison.Ordinal)) { Log.W("[FR] UNKNOWN friend dialog '" + dialog + "' id=" + id); return true; }   // never falls back to the profile
                return false;
        }
        try
        {
            if (id == 0 || id == Srv.SelfId) { Log.W("[FR] dialog=" + dialog + " id=" + id + " ignored (invalid target)"); return true; }
            FItem? item = null; var resync = false; var named = true;
            lock (Gate)
            {
                var copy = new Dictionary<ulong, SUser>(_by);
                copy.TryGetValue(id, out var cached);
                var known = cached ?? (Strangers.TryGetValue(id, out var st) ? st : null);
                Pending.TryGetValue(id, out var p);
                var rel = p != null ? p.LocalRel : (cached?.Relationship ?? 0);
                var plan = Plan(kind, rel, out var desired);
                Log.W("[FR] dialog=" + dialog + " id=" + id + " R=" + rel + " plan=" + (plan == 0 ? "optimistic(" + desired + ")" : plan == 1 ? "unoptimistic" : "skip-resync"));
                if (plan == 2) resync = true;
                else if (plan == 1) item = new FItem { Id = id, Kind = kind };
                else
                {
                    if (p == null) Pending[id] = p = new Pend { Epoch = ++_epoch, Confirmed = cached, Created = Environment.TickCount };
                    p.Count++; p.LocalRel = desired;
                    copy[id] = WithRel(known, id, desired);
                    item = new FItem { Id = id, Kind = kind, Desired = desired, Epoch = p.Epoch };
                    named = !string.IsNullOrWhiteSpace(known?.Name);
                    Apply(_by, copy, true);   // model first, PersonaStateChange_t second
                }
            }
            if (resync) { RequestResync(); return true; }
            if (!named) PreWarm(id);
            StartExecutor();
            Queue.Add(item!);
        }
        catch (Exception ex) { Log.W("[FR] dialog failed: " + ex); }
        return true;
    }

    /// <summary>The placeholder has no name yet: fetch the profile and put it into the model.</summary>
    private static void PreWarm(ulong id) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try
        {
            var o = Srv.UserRaw(id); if (o == null) return;
            var n = SUser.From(o);
            lock (Gate)
            {
                if (!_by.TryGetValue(id, out var cur) || !string.IsNullOrWhiteSpace(cur.Name)) return;
                n.Id = id; n.Rel = cur.Rel; n.HasFriend = cur.HasFriend;
                var copy = new Dictionary<ulong, SUser>(_by) { [id] = n };
                Apply(_by, copy, true);
            }
        }
        catch (Exception ex) { Log.W("[FR] prewarm: " + ex.Message); }
    });

    private static void StartExecutor()
    {
        if (Interlocked.Exchange(ref _executor, 1) == 1) return;
        new Thread(ExecutorLoop) { IsBackground = true, Name = "skynet-friend-actions" }.Start();
    }

    private static void ExecutorLoop()
    {
        while (true)
        {
            FItem? item = null; var outcome = 2;   // 0 ok, 1 already gone, 2 failed, 3 skipped
            try
            {
                if (!Queue.TryTake(out item, 5000)) { Sweep(); continue; }
                if (item.Epoch != 0)
                    lock (Gate) { if (!Pending.TryGetValue(item.Id, out var p) || p.Epoch != item.Epoch) outcome = 3; }   // force-resolved by the watchdog: no POST
                if (outcome != 3) outcome = Post(item);
            }
            catch (Exception ex) { Log.W("[FR] executor item failed: " + ex.Message); }
            finally { try { if (item != null) Resolve(item, outcome); } catch (Exception ex) { Log.W("[FR] resolve failed: " + ex.Message); } }
        }
    }

    private static int Post(FItem item)
    {
        var add = item.Kind == FKind.Add;
        var path = add ? "api/friends/request" : "api/friends/" + item.Id + (item.Kind == FKind.Accept ? "/accept" : "/remove");
        if (!Srv.EnsureSession()) return 2;
        Srv.Call("POST", path, add ? new Dictionary<string, object> { ["SteamId"] = item.Id } : null, 8000, out var st);
        Log.W("[FR] POST " + path + " status=" + st);
        if (st / 100 == 2) return 0;
        if (st == 400 && (item.Kind == FKind.Remove || item.Kind == FKind.Ignore)) return 1;   // nothing to remove: the goal state is reached
        return 2;
    }

    /// <summary>Executor thread, once per item: settle the optimistic entry (restore the confirmed one when an action failed), then resync.</summary>
    private static void Resolve(FItem item, int outcome)
    {
        if (Interlocked.Exchange(ref item.Resolved, 1) == 1) return;
        var resync = false;
        lock (Gate)
        {
            if (item.Epoch == 0) resync = true;   // unoptimistic press: nothing local to settle
            else if (Pending.TryGetValue(item.Id, out var p) && p.Epoch == item.Epoch)
            {
                if (outcome <= 1) p.Confirmed = WithRel(p.Confirmed, item.Id, item.Desired);
                else p.Failed = true;
                p.Count--;
                Log.W("[FR] action=" + Dialog(item.Kind) + " id=" + item.Id + " outcome=" + (outcome == 0 ? "Ok" : outcome == 1 ? "OkAlreadyGone" : outcome == 3 ? "Skipped" : "Failed") + " count=" + p.Count);
                if (p.Count > 0) return;   // later actions were planned on top of this one
                Pending.Remove(item.Id);
                if (p.Failed) { Log.W("[FR] restore id=" + item.Id); var copy = new Dictionary<ulong, SUser>(_by); Put(copy, item.Id, p.Confirmed); Apply(_by, copy, true); }
                resync = true;
            }
            else Log.W("[FR] action=" + Dialog(item.Kind) + " id=" + item.Id + " outcome=" + outcome + " ignored-stale");
            if (resync) Interlocked.Increment(ref _actSeq);
        }
        if (resync) RequestResync();
    }

    /// <summary>Executor idle tick: an entry pending for 120 s is force-resolved as a failure.</summary>
    private static void Sweep()
    {
        var any = false;
        lock (Gate)
            foreach (var id in Pending.Where(kv => Environment.TickCount - kv.Value.Created > 120000).Select(kv => kv.Key).ToList())
            {
                var p = Pending[id]; Pending.Remove(id); Log.W("[FR] pending-watchdog id=" + id);
                var copy = new Dictionary<ulong, SUser>(_by); Put(copy, id, p.Confirmed); Apply(_by, copy, true); any = true;
            }
        if (any) { Interlocked.Increment(ref _actSeq); RequestResync(); }
    }

    /// <summary>Re-read api/friends after local actions (debounced, a second attempt after 3 s, bursts coalesce).</summary>
    private static void RequestResync()
    {
        Volatile.Write(ref _resyncWanted, 1);
        if (Interlocked.CompareExchange(ref _resyncRunning, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                while (Interlocked.Exchange(ref _resyncWanted, 0) == 1)
                {
                    Thread.Sleep(300);
                    foreach (var delay in new[] { 0, 3000 })
                    {
                        if (delay > 0) Thread.Sleep(delay);
                        var ok = false;
                        try { ok = Refresh(true); } catch (Exception ex) { Log.W("[FR] resync: " + ex.Message); }
                        Log.W("[FR] resync result=" + (ok ? "ok" : "fail"));
                        if (ok) break;
                    }
                }
            }
            finally { Volatile.Write(ref _resyncRunning, 0); if (Volatile.Read(ref _resyncWanted) == 1) RequestResync(); }
        });
    }
}
