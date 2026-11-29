using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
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
///  - A client prefetches its own document right after the first login (one GET, on the worker; none for a dedicated server), and the
///    first read of own stats waits for it at most 2.5 s: a game that never calls RequestCurrentStats must not start from zeros
///    and overwrite the server copy at its first StoreStats.
///  - UpdateAvgRateStat accumulates the hidden float stats "__skynet_avg_count::NAME" and "__skynet_avg_duration::NAME" and sets NAME = count / duration (legacy).
///  - GetAchievementIcon registers the definition icon (or a generated 64x64 check / padlock) in the Images registry, one handle per (name, achieved).
///  - Leaderboards go through api/leaderboards (find-or-create, entries, score), each a call result completed on the worker:
///    LeaderboardFindResult_t (1104), LeaderboardScoresDownloaded_t (1105), LeaderboardScoreUploaded_t (1106). The leaderboard handle is the server id; the
///    entries of a download are kept under their own handle (last 256 downloads) for GetDownloadedLeaderboardEntry. The names of the users in a download are
///    fetched (Social.Prefetch) before the call completes, as the game reads them once. A failed or invalid request completes with a zero struct.
///  - Other users' stats (GetUserStat*) read what RequestUserStats loaded; ResetAllStats resets every own stat (and achievement) to its default and marks it for the next store;
///    FindLeaderboard is a find-or-create of a descending numeric board; the entry count, sort and display type of a board come from the last server answer for it;
///    GetNumberOfCurrentPlayers completes NumberOfCurrentPlayers_t (1107) with the server's CurrentPlayers (at least 1), RequestGlobalStats completes GlobalStatsReceived_t (1112, 16 bytes);
///    the most-achieved iterators end at once (-1), as the legacy.
/// Not implemented (default slots, as the legacy): global achievement percentages and global stat values/histories, leaderboard UGC attachments.
/// r[0] = this; CSteamID by value = one register; bool results are the low byte; a float argument arrives as its bits in the register
/// (UpdateAvgRateStat: the float bits in r[2], the double bits in r[3]).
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
    private sealed class AchDef { public string Name = "", Display = "", Desc = "", Icon = "", IconLocked = ""; public bool Hidden; }
    private sealed class Ent { public ulong Id; public int Rank, Score; public int[] Details = new int[0]; public ulong Ugc; }

    private static readonly object L = new object();
    private static readonly Dictionary<ulong, User> Users = new Dictionary<ulong, User>();
    private static Dictionary<string, KeyValuePair<bool, uint>> _statDef = new Dictionary<string, KeyValuePair<bool, uint>>();   // name -> (isFloat, default bits)
    private static List<AchDef> _achDef = new List<AchDef>();
    private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
    private static int _started, _prefetched;
    private static ManualResetEventSlim? _selfLoaded;                                         // set while the first prefetch of own stats is in flight
    private static readonly Dictionary<string, int> Icons = new Dictionary<string, int>();   // "name|achieved" -> image handle
    private static readonly ConcurrentDictionary<ulong, int[]> LbInfos = new ConcurrentDictionary<ulong, int[]>();   // leaderboard handle -> entry count, sort method, display type
    private static readonly ConcurrentDictionary<ulong, string> LbNames = new ConcurrentDictionary<ulong, string>();   // leaderboard handle -> name
    private static readonly ConcurrentDictionary<ulong, Ent[]> Downloads = new ConcurrentDictionary<ulong, Ent[]>();   // entries handle -> entries
    private static readonly ConcurrentQueue<ulong> DownloadOrder = new ConcurrentQueue<ulong>();
    private static long _downloadNext;

    private static ulong Self => Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        var f = row.ParamTypes.Length > 1 && row.ParamTypes[1].Contains("float");   // GetStat/SetStat overloads of the old versions
        var fu = row.ParamTypes.Length > 2 && row.ParamTypes[2].Contains("float");   // GetUserStat overloads: the value pointer is parameter 2
        switch (row.Name)
        {
            case "RequestCurrentStats": return (o, r) => { Request(Self, false); return 1; };
            case "RequestUserStats": return (o, r) => (long)Request((ulong)r[1], true);
            case "GetStat": case "GetStatInt32": case "GetStatFloat": return (o, r) => { WaitSelfLoaded(); return GetStat(Self, N.ReadStr(r[1]), f, (IntPtr)r[2]) ? 1 : 0; };
            case "SetStat": case "SetStatInt32": case "SetStatFloat": return (o, r) => SetStat(N.ReadStr(r[1]), (uint)r[2], f) ? 1 : 0;
            case "UpdateAvgRateStat": return (o, r) => UpdateAvgRate(N.ReadStr(r[1]), BitConverter.ToSingle(BitConverter.GetBytes((int)r[2]), 0), BitConverter.Int64BitsToDouble(r[3])) ? 1 : 0;
            case "GetAchievement": return (o, r) => { WaitSelfLoaded(); return GetAch(Self, N.ReadStr(r[1]), (IntPtr)r[2], IntPtr.Zero) ? 1 : 0; };
            case "GetUserAchievement": return (o, r) => GetAch((ulong)r[1], N.ReadStr(r[2]), (IntPtr)r[3], IntPtr.Zero) ? 1 : 0;
            case "GetAchievementAndUnlockTime": return (o, r) => GetAch(Self, N.ReadStr(r[1]), (IntPtr)r[2], (IntPtr)r[3]) ? 1 : 0;
            case "SetAchievement": return (o, r) => SetAch(N.ReadStr(r[1]), true) ? 1 : 0;
            case "ClearAchievement": return (o, r) => SetAch(N.ReadStr(r[1]), false) ? 1 : 0;
            case "IndicateAchievementProgress": return (o, r) => Progress(N.ReadStr(r[1]), (uint)r[2], (uint)r[3]) ? 1 : 0;
            case "StoreStats": return (o, r) => { Enqueue(Store); return 1; };
            case "GetAchievementIcon": return (o, r) => Icon(N.ReadStr(r[1]));
            case "FindOrCreateLeaderboard": return (o, r) => (long)FindLeaderboard(N.ReadStr(r[1]), (int)r[2], (int)r[3]);
            case "GetLeaderboardName": return (o, r) => (long)N.Str(LbNames.TryGetValue((ulong)r[1], out var n) ? n : "");
            case "DownloadLeaderboardEntries": return (o, r) => (long)DownloadEntries((ulong)r[1], (int)r[2], (int)r[3], (int)r[4]);
            case "GetDownloadedLeaderboardEntry": return (o, r) => GetEntry((ulong)r[1], (int)r[2], (IntPtr)r[3], (IntPtr)r[4], (int)r[5]) ? 1 : 0;
            case "UploadLeaderboardScore": return (o, r) => (long)UploadScore((ulong)r[1], (int)r[2], (int)r[3], (IntPtr)r[4], (int)r[5]);
            case "GetUserStat": case "GetUserStatFloat": case "GetUserStatInt32": return (o, r) => GetUserStat((ulong)r[1], N.ReadStr(r[2]), fu, (IntPtr)r[3]) ? 1 : 0;
            case "GetUserAchievementAndUnlockTime": return (o, r) => GetAch((ulong)r[1], N.ReadStr(r[2]), (IntPtr)r[3], (IntPtr)r[4]) ? 1 : 0;
            case "ResetAllStats": return (o, r) => ResetAll((r[1] & 0xFF) != 0);
            case "FindLeaderboard": return (o, r) => (long)FindLeaderboard(N.ReadStr(r[1]), 2, 1);   // descending, numeric
            case "GetLeaderboardEntryCount": return (o, r) => LbInfo((ulong)r[1], 0);
            case "GetLeaderboardSortMethod": return (o, r) => LbInfo((ulong)r[1], 1);
            case "GetLeaderboardDisplayType": return (o, r) => LbInfo((ulong)r[1], 2);
            case "DownloadLeaderboardEntriesForUsers": return (o, r) => (long)DownloadForUsers((ulong)r[1], (IntPtr)r[2], (int)r[3]);
            case "GetNumberOfCurrentPlayers": return (o, r) => (long)CurrentPlayers();
            case "RequestGlobalStats": return (o, r) => (long)Completed(1112, N.Struct(16, b => { N.W64(b, 0, Srv.C.ReportedAppId); N.W32(b, 8, 1); }));   // GlobalStatsReceived_t
            case "GetMostAchievedAchievementInfo": return (o, r) => { Iterator(r[1], (uint)r[2], r[3], r[4]); return -1; };
            case "GetNextMostAchievedAchievementInfo": return (o, r) => { Iterator(r[2], (uint)r[3], r[4], r[5]); return -1; };
            case "GetNumAchievements": return (o, r) => { WaitSelfLoaded(); lock (L) return _achDef.Count > 0 ? _achDef.Count : Users.TryGetValue(Self, out var u) ? u.Achs.Count : 0; };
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
            achs.Add(new AchDef { Name = name, Display = J.S(d, "DisplayName"), Desc = J.S(d, "Description"), Hidden = J.B(d, "Hidden"), Icon = J.S(d, "IconBase64"), IconLocked = J.S(d, "LockedIconBase64") });
        }
        lock (L) { _statDef = stats; _achDef = achs; Icons.Clear(); }
        Log.W("[Stats] definitions: " + stats.Count + " stats, " + achs.Count + " achievements");
        Prefetch();
    }

    /// <summary>First login of a client: queue one read of the own document (called inside the session lock, so nothing is sent from here).</summary>
    private static void Prefetch()
    {
        if (Srv.Dedicated || Interlocked.Exchange(ref _prefetched, 1) == 1) return;
        var done = new ManualResetEventSlim(false);
        _selfLoaded = done;
        Enqueue(() => { try { Fetch(Self); } finally { done.Set(); } });
    }

    /// <summary>The first read of own stats waits (once, at most 2.5 s) for the prefetch; afterwards, or when none is in flight, it returns at once.</summary>
    private static void WaitSelfLoaded()
    {
        var e = _selfLoaded;
        if (e == null) return;
        _selfLoaded = null;
        e.Wait(2500);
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

    private static string AvgName(string name, string part) => "__skynet_avg_" + part + "::" + name;

    private static float ReadFloat(string name) { lock (L) return Users.TryGetValue(Self, out var u) && u.Stats.TryGetValue(name, out var v) ? Unbits(v) : 0f; }

    private static bool UpdateAvgRate(string name, float count, double seconds)
    {
        if (name.Trim().Length == 0 || float.IsNaN(count) || float.IsInfinity(count) || double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return false;
        var totalCount = ReadFloat(AvgName(name, "count")) + (double)count;
        var totalSeconds = ReadFloat(AvgName(name, "duration")) + seconds;
        if (totalSeconds <= 0 || totalCount < float.MinValue || totalCount > float.MaxValue || totalSeconds > float.MaxValue) return false;
        return SetStat(AvgName(name, "count"), Bits((float)totalCount), true) && SetStat(AvgName(name, "duration"), Bits((float)totalSeconds), true)
            && SetStat(name, Bits((float)(totalCount / totalSeconds)), true);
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

    // ---- achievement icons (game thread: one decode per icon, then cached) ----

    /// <summary>int GetAchievementIcon(const char* name): the image handle of the unlocked or locked icon; 0 for a name without a definition.</summary>
    private static long Icon(string name)
    {
        AchDef? d; bool achieved;
        lock (L)
        {
            d = _achDef.Find(a => a.Name == name);
            achieved = Users.TryGetValue(Self, out var u) && u.Achs.TryGetValue(name, out var a) && a.Earned;
        }
        if (d == null) return 0;
        var key = name + "|" + achieved;
        lock (Icons)
        {
            if (Icons.TryGetValue(key, out var h)) return h;
            var src = achieved ? d.Icon : d.IconLocked;
            byte[]? rgba = null; int w = 0, ht = 0;
            try
            {
                if (!string.IsNullOrWhiteSpace(src))
                    using (var img = Image.FromStream(new MemoryStream(Convert.FromBase64String(src)), false, true))
                    {
                        var k = Math.Min(1.0, 256.0 / Math.Max(img.Width, img.Height));   // at most 256 px, aspect kept
                        w = Math.Max(1, (int)(img.Width * k)); ht = Math.Max(1, (int)(img.Height * k));
                        rgba = Avatars.ToRgba(img, w, ht);
                    }
            }
            catch { rgba = null; }
            var fallback = rgba == null;
            if (rgba == null) { w = ht = 64; using (var fb = Fallback(achieved)) rgba = Avatars.ToRgba(fb, 64, 64); }
            h = Images.Alloc(w, ht, rgba);
            Icons[key] = h;
            Log.W("[Stats] GetAchievementIcon " + name + " achieved=" + achieved + " -> handle " + h + " (" + (fallback ? "fallback" : "server") + ")");
            return h;
        }
    }

    /// <summary>The legacy 64x64 stand-in: a green check (unlocked) or a grey padlock (locked) on a dark square.</summary>
    private static Bitmap Fallback(bool achieved)
    {
        var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        using (var border = new Pen(achieved ? Color.FromArgb(75, 225, 145) : Color.FromArgb(155, 165, 180), 4))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(24, 27, 32));
            g.DrawRectangle(border, 5, 5, 53, 53);
            if (achieved)
                using (var check = new Pen(Color.FromArgb(75, 225, 145), 7) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawLines(check, new[] { new Point(17, 33), new Point(28, 44), new Point(48, 20) });
            else
                using (var pen = new Pen(Color.FromArgb(155, 165, 180), 5))
                using (var fill = new SolidBrush(Color.FromArgb(68, 74, 85)))
                {
                    g.DrawArc(pen, 20, 13, 24, 28, 180, -180);
                    g.FillRectangle(fill, 16, 29, 32, 22);
                }
        }
        return bmp;
    }

    // ---- leaderboards (call results completed on the worker) ----


    private static ulong Completed(int id, byte[] data) { var c = Hub.NewCall(); Hub.CompleteCall(c, id, data); return c; }

    /// <summary>SteamAPICall_t FindOrCreateLeaderboard(name, sort 1 asc / 2 desc, display 0..3) -> LeaderboardFindResult_t { handle, found }.</summary>
    private static ulong FindLeaderboard(string name, int sort, int display)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > 128 || (sort != 1 && sort != 2) || display < 0 || display > 3) return Completed(1104, new byte[16]);
        var c = Hub.NewCall();
        Enqueue(() =>
        {
            var o = Api("POST", "api/leaderboards", new Dictionary<string, object> { ["Name"] = name, ["SortMethod"] = sort, ["DisplayType"] = display });
            var id = J.U64(o, "Id");
            var d = new byte[16];
            if (id != 0) { LbNames[id] = J.S(o, "Name"); LbInfos[id] = new[] { J.I(o, "EntryCount"), J.I(o, "SortMethod"), J.I(o, "DisplayType") }; N.W64(d, 0, id); d[8] = 1; }
            Log.W("[Stats] FindOrCreateLeaderboard " + name + " -> " + (id != 0 ? "id " + id : "not found"));
            Hub.CompleteCall(c, 1104, d);
        });
        return c;
    }

    /// <summary>SteamAPICall_t DownloadLeaderboardEntries(handle, request 0 global / 1 around user / 2 friends, start, end) -> LeaderboardScoresDownloaded_t { handle, entries, count }.</summary>
    private static ulong DownloadEntries(ulong handle, int request, int start, int end, List<ulong>? users = null)
    {
        if (handle == 0 || request < 0 || request > 3) return Completed(1105, new byte[24]);
        var c = Hub.NewCall();
        Enqueue(() =>
        {
            var o = Api("POST", "api/leaderboards/" + handle + "/entries", new Dictionary<string, object> { ["DataRequest"] = request, ["RangeStart"] = start, ["RangeEnd"] = end, ["Users"] = users ?? new List<ulong>() });
            var d = new byte[24];
            if (o != null)
            {
                var lb = J.Get(o, "Leaderboard");
                if (lb != null) LbInfos[handle] = new[] { J.I(lb, "EntryCount"), J.I(lb, "SortMethod"), J.I(lb, "DisplayType") };
                var list = J.L(o, "Entries").Select(e => new Ent
                {
                    Id = J.U64(e, "SteamId"), Rank = J.I(e, "GlobalRank"), Score = J.I(e, "Score"), Ugc = J.U64(e, "UgcHandle"),
                    Details = J.L(e, "Details").Select(x => Convert.ToInt32(x, CultureInfo.InvariantCulture)).ToArray(),
                }).ToArray();
                Social.Prefetch(list.Select(e => e.Id).Take(50));   // the game reads the persona names once, when this call completes
                var eh = (ulong)Interlocked.Increment(ref _downloadNext);
                Downloads[eh] = list; DownloadOrder.Enqueue(eh);
                while (DownloadOrder.Count > 256 && DownloadOrder.TryDequeue(out var old)) Downloads.TryRemove(old, out _);
                N.W64(d, 0, handle); N.W64(d, 8, eh); N.W32(d, 16, list.Length);
                Log.W("[Stats] DownloadLeaderboardEntries " + handle + " request=" + request + " [" + start + "," + end + "] -> " + list.Length + " entries");
            }
            Hub.CompleteCall(c, 1105, d);
        });
        return c;
    }

    /// <summary>SteamAPICall_t DownloadLeaderboardEntriesForUsers(handle, CSteamID* users, int count): the "users" request over the listed ids (up to 1000); an invalid list completes with an empty result.</summary>
    private static ulong DownloadForUsers(ulong handle, IntPtr users, int count)
    {
        if (count < 0 || count > 1000 || (count > 0 && users == IntPtr.Zero)) return Completed(1105, new byte[24]);
        var ids = new List<ulong>();
        for (var i = 0; i < count; i++) ids.Add((ulong)Marshal.ReadInt64(users, i * 8));
        return DownloadEntries(handle, 2, 0, Math.Max(0, count - 1), ids);
    }

    private static long LbInfo(ulong handle, int field) => LbInfos.TryGetValue(handle, out var i) ? i[field] : 0;

    /// <summary>SteamAPICall_t GetNumberOfCurrentPlayers(): NumberOfCurrentPlayers_t (1107) { bool success; int32 players } from the server's count (at least 1).</summary>
    private static ulong CurrentPlayers()
    {
        var c = Hub.NewCall();
        Enqueue(() =>
        {
            var o = Api("GET", "api/stats/me", null);
            Hub.CompleteCall(c, 1107, N.Struct(8, b => { if (o != null) { b[0] = 1; N.W32(b, 4, Math.Max(1, J.I(o, "CurrentPlayers"))); } }));
        });
        return c;
    }

    /// <summary>The "most achieved" iterators: an empty name, 0 percent, not achieved, and -1 = the end of the iteration.</summary>
    private static void Iterator(long name, long nameLen, long percent, long achieved)
    {
        if (name != 0 && nameLen > 0) Marshal.WriteByte((IntPtr)name, 0, 0);
        if (percent != 0) Marshal.WriteInt32((IntPtr)percent, 0);
        if (achieved != 0) Marshal.WriteByte((IntPtr)achieved, 0);
    }

    /// <summary>bool GetUserStat*(CSteamID user, name, float*|int32* out): the own stats as GetStat; another user's stats only after RequestUserStats loaded them (0 for a stat that is not there).</summary>
    private static bool GetUserStat(ulong id, string name, bool isFloat, IntPtr dest)
    {
        if (id == Self || id == 65535) { WaitSelfLoaded(); return GetStat(Self, name, isFloat, dest); }
        uint v = 0; bool known;
        lock (L)
        {
            known = Users.TryGetValue(id, out var u) && u.Loaded;
            if (known) u!.Stats.TryGetValue(name, out v);
        }
        if (!known) return false;
        if (dest != IntPtr.Zero) Marshal.WriteInt32(dest, isFloat ? (int)Bits(Unbits(v)) : (int)v);
        return true;
    }

    /// <summary>bool ResetAllStats(bool achievementsToo): every own stat goes back to its default (0 without a definition), the achievements are cleared when asked; all of it is stored by the next StoreStats.</summary>
    private static long ResetAll(bool achievements)
    {
        lock (L)
        {
            var u = U(Self);
            foreach (var n in u.Stats.Keys.ToList()) { u.Stats[n] = _statDef.TryGetValue(n, out var d) ? d.Value : 0; u.DirtyStats.Add(n); }
            if (achievements)
                foreach (var kv in u.Achs) { kv.Value.Earned = false; kv.Value.Date = default; kv.Value.Prog = 0; u.DirtyAchs.Add(kv.Key); }
            u.Ver++;
        }
        return 1;
    }

    /// <summary>bool GetDownloadedLeaderboardEntry(entries, index, LeaderboardEntry_t* out, int32* details, int detailsMax): { steamId, rank, score, cDetails, ugc @24 } = 32 bytes.</summary>
    private static bool GetEntry(ulong entries, int index, IntPtr dest, IntPtr details, int detailsMax)
    {
        if (!Downloads.TryGetValue(entries, out var list) || index < 0 || index >= list.Length || dest == IntPtr.Zero) return false;
        var e = list[index];
        var b = new byte[32];
        N.W64(b, 0, e.Id); N.W32(b, 8, e.Rank); N.W32(b, 12, e.Score); N.W32(b, 16, e.Details.Length); N.W64(b, 24, e.Ugc);
        Marshal.Copy(b, 0, dest, 32);
        if (details != IntPtr.Zero && detailsMax > 0 && e.Details.Length > 0) Marshal.Copy(e.Details, 0, details, Math.Min(detailsMax, e.Details.Length));
        return true;
    }

    /// <summary>SteamAPICall_t UploadLeaderboardScore(handle, method 1 keep best / 2 force, score, details*, count) -> LeaderboardScoreUploaded_t { success, handle, score, changed, rankNew, rankPrevious }.</summary>
    private static ulong UploadScore(ulong handle, int method, int score, IntPtr details, int count)
    {
        if (handle == 0 || (method != 1 && method != 2) || count < 0 || count > 64 || (count > 0 && details == IntPtr.Zero)) return Completed(1106, new byte[32]);
        var det = new int[count];
        if (count > 0) Marshal.Copy(details, det, 0, count);
        var c = Hub.NewCall();
        Enqueue(() =>
        {
            var o = Api("PUT", "api/leaderboards/" + handle + "/score", new Dictionary<string, object> { ["UploadMethod"] = method, ["Score"] = score, ["Details"] = det.ToList() });
            var d = new byte[32];
            if (o != null && J.B(o, "Success"))
            {
                d[0] = 1; N.W64(d, 8, handle); N.W32(d, 16, J.I(o, "Score")); d[20] = (byte)(J.B(o, "ScoreChanged") ? 1 : 0); N.W32(d, 24, J.I(o, "GlobalRankNew")); N.W32(d, 28, J.I(o, "GlobalRankPrevious"));
            }
            Log.W("[Stats] UploadLeaderboardScore " + handle + " score=" + score + " -> " + (d[0] == 1 ? "ok rank " + J.I(o, "GlobalRankNew") + (d[20] == 1 ? " (changed)" : " (kept)") : "failed"));
            Hub.CompleteCall(c, 1106, d);
        });
        return c;
    }

    // ---- server (worker thread) ----

    private static void Enqueue(Action work)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(() => { foreach (var w in Work.GetConsumingEnumerable()) { try { w(); } catch (Exception ex) { Log.W("[Stats] work failed: " + ex.Message); } } }) { IsBackground = true, Name = "skynet-stats" }.Start();
        Work.Add(work);
    }

    /// <summary>One server call; on 401 the session is re-established once and the call retried (like Lobbies.Api).</summary>
    private static object? Api(string method, string path, object? body)
    {
        var t = Srv.Call(method, path, body, 8000, out var st);
        if (t == null || st / 100 != 2) { Log.W("[Stats] " + method + " " + path + " -> HTTP " + st); return null; }
        return J.Parse(t) ?? new Dictionary<string, object>();
    }


    private static byte[] AchStored(string name, uint cur, uint max) => N.Struct(152, b =>   // UserAchievementStored_t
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
            var d = N.Struct(24, b =>   // UserStatsReceived_t { gameId, result, steamId }
            {
                BitConverter.GetBytes((ulong)Srv.C.ReportedAppId).CopyTo(b, 0);
                BitConverter.GetBytes(ok ? 1 : 2).CopyTo(b, 8);
                BitConverter.GetBytes(id).CopyTo(b, 16);   // pack 8: the CSteamID is 8-aligned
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
        Hub.Post(1102, N.Struct(16, b => { BitConverter.GetBytes((ulong)Srv.C.ReportedAppId).CopyTo(b, 0); BitConverter.GetBytes(ok ? 1 : 2).CopyTo(b, 8); }));   // UserStatsStored_t
        if (ok) foreach (var n in unlocked) Hub.Post(1103, AchStored(n, 0, 0));
    }
}
