using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// ISteamUserStats (every version 003-013): own stats and achievements, following the legacy steam_api SteamUserStats + APIClient
/// (tag legacy-steam-api) against the same server endpoints: GET api/stats/me (own), GET api/stats/users/{id} (others) and
/// PUT api/stats/me (whole document: { SteamId, Stats [{Name, Data uint32}], Achievements [{Name, Earned, Date, Progress, MaxProgress}] }).
///  - Values live in memory per user; floats are stored as their IEEE-754 bits in the uint32 Data (as legacy). Reads and writes never
///    touch the network: RequestUserStats/RequestCurrentStats/StoreStats queue the HTTP on one worker thread.
///  - RequestUserStats returns a call completed with UserStatsReceived_t (1101); RequestCurrentStats posts it as a callback.
///    StoreStats posts UserStatsStored_t (1102) and, for every achievement unlocked since the last store, UserAchievementStored_t (1103).
///  - The server replaces the whole document on PUT, so a store first loads the server copy when this process never did (local
///    changes win over the loaded values) and nothing is sent when nothing changed.
///  - Stat defaults and achievement names/texts come from the session (StatDefinitions, AchievementDefinitions); with no definitions
///    any achievement name is accepted (legacy IsKnownOrUnconfigured).
/// Not implemented (no game call seen): UpdateAvgRateStat, GetUserStat*, ResetAllStats, icons, leaderboards, global stats and percentages.
/// r[0] = this; CSteamID by value = one register; bool results are the low byte; a float argument arrives as its bits in the register.
/// </summary>
internal static class SteamUserStats
{
    private sealed class Ach { public bool Earned; public DateTime Date; public uint Prog, Max; }
    private sealed class User
    {
        public bool Loaded; public long Ver;
        public Dictionary<string, uint> Stats = new Dictionary<string, uint>(StringComparer.Ordinal);
        public Dictionary<string, Ach> Achs = new Dictionary<string, Ach>(StringComparer.Ordinal);
        public HashSet<string> DirtyStats = new HashSet<string>(), DirtyAchs = new HashSet<string>();
    }
    private sealed class AchDef { public string Name = "", Display = "", Desc = ""; public bool Hidden; }

    private static readonly object L = new object();
    private static readonly Dictionary<ulong, User> Users = new Dictionary<ulong, User>();
    private static Dictionary<string, KeyValuePair<bool, uint>> _statDef = new Dictionary<string, KeyValuePair<bool, uint>>();   // name -> (isFloat, default bits)
    private static List<AchDef> _achDef = new List<AchDef>();
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static int _started;

    private static ulong Self => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        var f = row.ParamTypes.Length > 1 && row.ParamTypes[1].Contains("float");   // GetStat/SetStat overloads of the old versions
        switch (row.Name)
        {
            case "RequestCurrentStats": return (o, r) => { Request(Self, false); return 1; };
            case "RequestUserStats": return (o, r) => (long)Request((ulong)r[1], true);
            case "GetStat": case "GetStatInt32": case "GetStatFloat": return (o, r) => GetStat(Self, N.ReadStr(r[1]), f, (IntPtr)r[2]) ? 1 : 0;
            case "SetStat": case "SetStatInt32": case "SetStatFloat": return (o, r) => SetStat(N.ReadStr(r[1]), (uint)r[2], f) ? 1 : 0;
            case "GetAchievement": return (o, r) => GetAch(Self, N.ReadStr(r[1]), (IntPtr)r[2], IntPtr.Zero) ? 1 : 0;
            case "GetUserAchievement": return (o, r) => GetAch((ulong)r[1], N.ReadStr(r[2]), (IntPtr)r[3], IntPtr.Zero) ? 1 : 0;
            case "GetAchievementAndUnlockTime": return (o, r) => GetAch(Self, N.ReadStr(r[1]), (IntPtr)r[2], (IntPtr)r[3]) ? 1 : 0;
            case "SetAchievement": return (o, r) => SetAch(N.ReadStr(r[1]), true) ? 1 : 0;
            case "ClearAchievement": return (o, r) => SetAch(N.ReadStr(r[1]), false) ? 1 : 0;
            case "IndicateAchievementProgress": return (o, r) => Progress(N.ReadStr(r[1]), (uint)r[2], (uint)r[3]) ? 1 : 0;
            case "StoreStats": return (o, r) => { Enqueue(Store); return 1; };
            case "GetNumAchievements": return (o, r) => { lock (L) return _achDef.Count > 0 ? _achDef.Count : Users.TryGetValue(Self, out var u) ? u.Achs.Count : 0; };
            case "GetAchievementName": return (o, r) => (long)N.Str(AchName((int)(uint)r[1]));
            case "GetAchievementDisplayAttribute": return (o, r) => (long)N.Str(Display(N.ReadStr(r[1]), N.ReadStr(r[2])));
        }
        return null;
    }

    /// <summary>Called with the session response: stat defaults and achievement texts of the app.</summary>
    public static void Definitions(object? session)
    {
        var stats = new Dictionary<string, KeyValuePair<bool, uint>>(StringComparer.Ordinal);
        foreach (var d in J.L(session, "StatDefinitions"))
        {
            var name = J.S(d, "Name").Trim(); if (name.Length == 0) continue;
            var type = J.S(d, "Type");
            var isFloat = type.Equals("float", StringComparison.OrdinalIgnoreCase) || type.Equals("avgrate", StringComparison.OrdinalIgnoreCase);
            var def = Convert.ToDouble(J.Get(d, isFloat ? "DefaultFloat" : "DefaultInt") ?? 0, CultureInfo.InvariantCulture);
            stats[name] = new KeyValuePair<bool, uint>(isFloat, isFloat ? Bits((float)def) : unchecked((uint)(int)def));
        }
        var achs = new List<AchDef>();
        foreach (var d in J.L(session, "AchievementDefinitions"))
        {
            var name = J.S(d, "ApiName"); if (name.Length == 0) continue;
            achs.Add(new AchDef { Name = name, Display = J.S(d, "DisplayName"), Desc = J.S(d, "Description"), Hidden = J.B(d, "Hidden") });
        }
        lock (L) { _statDef = stats; _achDef = achs; }
        Log.W("[Stats] definitions: " + stats.Count + " stats, " + achs.Count + " achievements");
    }

    // ---- reads / writes (game thread, memory only) ----

    private static uint Bits(float v) => BitConverter.ToUInt32(BitConverter.GetBytes(v), 0);

    /// <summary>Legacy compatibility: old builds stored a numeric cast (a denormal pattern) instead of the float bits.</summary>
    private static float Unbits(uint v) => v != 0 && (v & 0x7F800000u) == 0 ? v : BitConverter.ToSingle(BitConverter.GetBytes(v), 0);

    private static User U(ulong id) { if (!Users.TryGetValue(id, out var u)) Users[id] = u = new User(); return u; }

    private static bool GetStat(ulong id, string name, bool isFloat, IntPtr dest)
    {
        uint v = 0; var ok = false;
        lock (L)
        {
            if (Users.TryGetValue(id, out var u) && u.Stats.TryGetValue(name, out v)) ok = true;
            else if (_statDef.TryGetValue(name, out var d) && d.Key == isFloat) { v = d.Value; ok = true; }
        }
        if (dest != IntPtr.Zero) Marshal.WriteInt32(dest, isFloat ? (int)Bits(Unbits(v)) : (int)v);
        return ok;
    }

    private static bool SetStat(string name, uint v, bool isFloat)
    {
        if (name.Length == 0 || (isFloat && (float.IsNaN(Unbits(v)) || float.IsInfinity(Unbits(v))))) return false;
        lock (L)
        {
            var u = U(Self);
            if (u.Stats.TryGetValue(name, out var old) && old == v) return true;
            u.Stats[name] = v; u.DirtyStats.Add(name); u.Ver++;
        }
        return true;
    }

    private static bool Known(string name) { lock (L) return name.Length > 0 && (_achDef.Count == 0 || _achDef.Exists(a => a.Name == name)); }

    private static bool GetAch(ulong id, string name, IntPtr achieved, IntPtr unlock)
    {
        bool earned = false, ok; uint time = 0;
        lock (L)
        {
            if (Users.TryGetValue(id, out var u) && u.Achs.TryGetValue(name, out var a))
            {
                earned = a.Earned; ok = true;
                if (earned) time = (uint)new DateTimeOffset(DateTime.SpecifyKind(a.Date, DateTimeKind.Utc)).ToUnixTimeSeconds();
            }
            else ok = id == Self && _achDef.Exists(d => d.Name == name);
        }
        if (achieved != IntPtr.Zero) Marshal.WriteByte(achieved, (byte)(earned ? 1 : 0));
        if (unlock != IntPtr.Zero) Marshal.WriteInt32(unlock, (int)time);
        return ok;
    }

    private static bool SetAch(string name, bool earned)
    {
        if (!Known(name)) return false;
        lock (L)
        {
            var u = U(Self);
            if (!u.Achs.TryGetValue(name, out var a)) { if (!earned) return true; u.Achs[name] = a = new Ach(); }
            if (a.Earned == earned) return true;
            a.Earned = earned; a.Date = earned ? DateTime.UtcNow : default; if (!earned) a.Prog = 0;
            u.DirtyAchs.Add(name); u.Ver++;
        }
        if (earned) Log.W("[Stats] SetAchievement " + name);
        return true;
    }

    private static bool Progress(string name, uint cur, uint max)
    {
        if (max == 0 || cur > max || !Known(name)) return false;
        lock (L)
        {
            var u = U(Self);
            if (!u.Achs.TryGetValue(name, out var a)) u.Achs[name] = a = new Ach();
            a.Prog = cur; a.Max = max; u.DirtyAchs.Add(name); u.Ver++;
        }
        Hub.Post(1103, AchStored(name, cur, max));
        return true;
    }

    private static string AchName(int i)
    {
        lock (L)
        {
            if (_achDef.Count > 0) return i >= 0 && i < _achDef.Count ? _achDef[i].Name : "";
            return Users.TryGetValue(Self, out var u) && i >= 0 && i < u.Achs.Count ? u.Achs.Keys.ElementAt(i) : "";
        }
    }

    private static string Display(string name, string key)
    {
        lock (L)
        {
            var d = _achDef.Find(a => a.Name == name);
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) return d == null ? name : d.Display;
            if (key.Equals("desc", StringComparison.OrdinalIgnoreCase)) return d?.Desc ?? "";
            if (key.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return d != null && d.Hidden ? "1" : "0";
            return "";
        }
    }

    // ---- server (worker thread) ----

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Stats] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-stats" }.Start();
        Work.Add(work);
    }

    /// <summary>One server call; on 401 the session is re-established once and the call retried (like Lobbies.Api).</summary>
    private static object? Api(string method, string path, object? body, bool retry = true)
    {
        Srv.EnsureSession(3000);
        var t = Srv.Send(method, path, body, 8000, out var st);
        if (st == 401) { Log.W("[Stats] " + method + " " + path + " -> 401, session reset"); Srv.HasSession = false; Srv.Token = ""; return retry ? Api(method, path, body, false) : null; }
        if (t == null || st / 100 != 2) { Log.W("[Stats] " + method + " " + path + " -> HTTP " + st); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    }

    private static byte[] Struct(int size, Action<byte[]> fill) { var b = new byte[size]; fill(b); return b; }

    private static byte[] AchStored(string name, uint cur, uint max) => Struct(152, b =>   // UserAchievementStored_t
    {
        BitConverter.GetBytes((ulong)Srv.C.ReportedAppId).CopyTo(b, 0);
        var n = System.Text.Encoding.UTF8.GetBytes(name); Array.Copy(n, 0, b, 9, Math.Min(n.Length, 127));
        BitConverter.GetBytes(cur).CopyTo(b, 140); BitConverter.GetBytes(max).CopyTo(b, 144);
    });

    /// <summary>Queue a read of a user's stats; with call = true the result is a call completed with UserStatsReceived_t, else a posted callback.</summary>
    private static ulong Request(ulong id, bool call)
    {
        if (id == 65535) id = Self;
        var c = call ? Hub.NewCall() : 0;
        Enqueue(() =>
        {
            var ok = Fetch(id);
            var d = Struct(24, b =>   // UserStatsReceived_t { gameId, result, steamId }
            {
                BitConverter.GetBytes((ulong)Srv.C.ReportedAppId).CopyTo(b, 0);
                BitConverter.GetBytes(ok ? 1 : 2).CopyTo(b, 8);
                BitConverter.GetBytes(id).CopyTo(b, 12);
            });
            if (c != 0) Hub.CompleteCall(c, 1101, d); else Hub.Post(1101, d);
        });
        return c;
    }

    private static bool Fetch(ulong id)
    {
        var o = Api("GET", id == Self ? "api/stats/me" : "api/stats/users/" + id, null);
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
        Log.W("[Stats] loaded " + id + ": " + stats.Count + " stats, " + achs.Count + " achievements");
        return true;
    }

    private static void Store()
    {
        var self = Self;
        bool dirty, loaded;
        lock (L) { var u = U(self); dirty = u.DirtyStats.Count + u.DirtyAchs.Count > 0; loaded = u.Loaded; }
        var ok = true;
        var unlocked = new List<string>();
        if (dirty)
        {
            if (!loaded) Fetch(self);   // the PUT replaces the whole document: start from the server copy
            Dictionary<string, object> body; long ver; int nStats, nAchs;
            lock (L)
            {
                var u = U(self); ver = u.Ver; nStats = u.Stats.Count; nAchs = u.Achs.Count;
                foreach (var n in u.DirtyAchs) if (u.Achs.TryGetValue(n, out var a) && a.Earned) unlocked.Add(n);
                body = new Dictionary<string, object>
                {
                    ["SteamId"] = self,
                    ["Stats"] = u.Stats.Select(s => new Dictionary<string, object> { ["Name"] = s.Key, ["Data"] = s.Value }).ToList(),
                    ["Achievements"] = u.Achs.Select(a => new Dictionary<string, object>
                    {
                        ["Name"] = a.Key, ["Earned"] = a.Value.Earned, ["Date"] = DateTime.SpecifyKind(a.Value.Date, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture),
                        ["Progress"] = a.Value.Prog, ["MaxProgress"] = a.Value.Max,
                    }).ToList(),
                };
            }
            ok = Api("PUT", "api/stats/me", body) != null;
            if (ok) lock (L) { var u = U(self); if (u.Ver == ver) { u.DirtyStats.Clear(); u.DirtyAchs.Clear(); } }
            Log.W("[Stats] StoreStats -> " + (ok ? "ok" : "failed") + " (" + nStats + " stats, " + nAchs + " achievements, " + unlocked.Count + " unlocked)");
        }
        Hub.Post(1102, Struct(16, b => { BitConverter.GetBytes((ulong)Srv.C.ReportedAppId).CopyTo(b, 0); BitConverter.GetBytes(ok ? 1 : 2).CopyTo(b, 8); }));   // UserStatsStored_t
        if (ok) foreach (var n in unlocked) Hub.Post(1103, AchStored(n, 0, 0));
    }
}
