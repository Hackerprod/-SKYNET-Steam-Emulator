using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// Offline checks of the content interfaces, through the real native vtables the Factory builds (no server, no game):
///  - ISteamUGC in every spec version: bind coverage, subscriptions, item state / install info, queries and the SteamUGCDetails_t layout and per-version prefix, details, subscribe / unsubscribe,
///    playtime calls (the server is replaced by a stub);
///  - ISteamGameServerStats: stats / achievements round trip, float bits, average rate, call results 1800 / 1801, load before store;
///  - the gap ports of SteamUser, SteamUtils, SteamApps, SteamFriends, SteamRemoteStorage, SteamInventory, SteamUserStats and SteamGameServer: bind coverage in every version of the family
///    plus the behaviours that can run without a server.
/// </summary>
internal static class ContentChecks
{
    private delegate long Native12(IntPtr fn, long a0, long a1, long a2, long a3, long a4, long a5, long a6, long a7, long a8, long a9, long a10, long a11);
    private static readonly Native12 Calli12 = MakeCalli();

    private static Native12 MakeCalli()
    {
        var all = new[] { typeof(IntPtr) }.Concat(Enumerable.Repeat(typeof(long), 12)).ToArray();
        var dm = new System.Reflection.Emit.DynamicMethod("calli12", typeof(long), all, typeof(ContentChecks).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 1; i < all.Length; i++) il.Emit(System.Reflection.Emit.OpCodes.Ldarg, (short)i);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, typeof(long), Enumerable.Repeat(typeof(long), 12).ToArray());
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (Native12)dm.CreateDelegate(typeof(Native12));
    }

    private static int _bad, _checks;
    private static void Check(bool ok, string what) { _checks++; if (!ok) { _bad++; Console.WriteLine("content FAIL: " + what); } }

    private static IfaceObj Obj(string spec, bool gs = false) => Factory.ByPtr(Factory.Get(spec, gs))!;

    private static IntPtr Fn(IfaceObj o, string method)
    {
        var s = o.Slots.FirstOrDefault(x => x != null && (x.Row.Name == method || x.Row.Name == method + "_old"));
        return s == null ? IntPtr.Zero : Marshal.ReadIntPtr(o.Vtable, s.Row.Index * 8);
    }

    private static long Call(IfaceObj o, string method, long a = 0, long b = 0, long c = 0, long d = 0, long e = 0, long f = 0, long g = 0, long h = 0, long i = 0)
    {
        var fn = Fn(o, method);
        if (fn == IntPtr.Zero) { _bad++; Console.WriteLine("content FAIL: " + o.Spec + " has no " + method); return 0; }
        return Calli12(fn, (long)o.Ptr, a, b, c, d, e, f, g, h, i, 0, 0);
    }

    private static IntPtr Buf(int n, byte fill = 0xFF) { var p = Marshal.AllocHGlobal(n); for (var i = 0; i < n; i++) Marshal.WriteByte(p, i, fill); return p; }
    private static IntPtr Str(string s) => Marshal.StringToHGlobalAnsi(s);
    private static string Ansi(IntPtr p) => Marshal.PtrToStringAnsi(p) ?? "";
    private static bool Untouched(IntPtr p, int from, int to) { for (var i = from; i < to; i++) if (Marshal.ReadByte(p, i) != 0xFF) return false; return true; }

    /// <summary>Everything the hook queued for the game since the last drain (the 703 entries give the size of each completed call).</summary>
    private static List<Hub.Pending> Drain(bool gs) { var l = new List<Hub.Pending>(); while (Hub.TryDequeue(gs, out var p)) l.Add(p); return l; }

    private static byte[]? Result(ulong call, int id, int size = 12000)
    {
        var p = Buf(size, 0);
        try
        {
            if (!Hub.GetCallResult(call, p, size, id, out _)) return null;
            var b = new byte[size]; Marshal.Copy(p, b, 0, size); return b;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    /// <summary>Every row named like one of the methods, in every spec version of the family, must be bound.</summary>
    private static void Bound(string family, bool gs, params string[] methods)
    {
        var n = 0;
        foreach (var name in SpecStore.Names().Where(x => Regex.IsMatch(x, family)))
        {
            var o = Obj(name, gs);
            foreach (var s in o.Slots.Where(x => x != null && methods.Contains(x.Row.Name.EndsWith("_old") ? x.Row.Name.Substring(0, x.Row.Name.Length - 4) : x.Row.Name)))
            {
                n++;
                if (s.Impl == null) { _bad++; Console.WriteLine("content FAIL: " + (gs ? "GS " : "") + name + "." + s.Row.Name + " is not bound"); }
            }
        }
        Check(n > 0, family + ": no row of " + string.Join(",", methods) + " found");
    }

    public static int Run()
    {
        _bad = 0; _checks = 0;
        var oldCfg = Srv.C; var oldSelf = Srv.SelfId; var oldDir = N.DataDir;
        var tmp = Path.Combine(Path.GetTempPath(), "skynet-content-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmp);
        try
        {
            Srv.C = new Cfg { AppId = 480, ReportedAppId = 480, AccountId = 1000, Language = "english" };
            Srv.SelfId = 76561197960266728UL;
            N.DataDir = tmp;
            Drain(false); Drain(true);
            Ugc(tmp);
            GameServerStats();
            Gaps(tmp);
        }
        finally { Srv.C = oldCfg; Srv.SelfId = oldSelf; N.DataDir = oldDir; try { Directory.Delete(tmp, true); } catch { } }
        Console.WriteLine("selftest content: UGC, game server stats and the gap ports, " + _checks + " checks" + (_bad == 0 ? " ok" : " FAIL"));
        return _bad;
    }

    // ---------------------------------------------------------------- ISteamUGC ----------------------------------------------------------------

    private static void Ugc(string tmp)
    {
        var game = Path.Combine(tmp, "game");
        foreach (var id in new[] { 111, 555 }) Directory.CreateDirectory(Path.Combine(game, "workshop", "content", "480", id.ToString()));
        SteamApps.GameDir = game;
        var title = new string('T', 200);
        string Sub(int id, string at, bool disabled, int app) => "{\"PublishedFileId\":" + id + ",\"SubscribedAtUtc\":\"" + at + "\",\"DisabledLocally\":" + (disabled ? "true" : "false") + ",\"Item\":{\"PublishedFileId\":" + id + ",\"CreatorAppId\":480,\"ConsumerAppId\":" + app +
            ",\"OwnerSteamId\":76561198000000000,\"FileType\":0,\"Title\":\"" + (id == 111 ? title : "item" + id) + "\",\"Description\":\"desc\",\"Tags\":\"a,b\",\"FileName\":\"f.bin\",\"PreviewUrl\":\"http://x/y\",\"Visibility\":0,\"TimeCreated\":100,\"TimeUpdated\":200,\"FileSize\":1000,\"TotalFilesSize\":5000,\"VotesUp\":3,\"VotesDown\":1,\"Score\":0.75}}";
        SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub(222, "2024-02-01T00:00:00Z", false, 480) + "," + Sub(111, "2024-01-01T00:00:00Z", false, 480) + "," + Sub(333, "2024-03-01T00:00:00Z", true, 480) + "," + Sub(444, "2024-04-01T00:00:00Z", false, 999) + "]}"));

        Bound(@"^STEAMUGC_INTERFACE_VERSION\d+$", false, "CreateQueryUserUGCRequest", "CreateQueryAllUGCRequest", "CreateQueryAllUGCRequestPage", "CreateQueryAllUGCRequestCursor", "CreateQueryUGCDetailsRequest", "SendQueryUGCRequest",
            "GetQueryUGCResult", "ReleaseQueryUGCRequest", "RequestUGCDetails", "SubscribeItem", "UnsubscribeItem", "GetNumSubscribedItems", "GetSubscribedItems", "GetItemState", "GetItemInstallInfo",
            "StartPlaytimeTracking", "StopPlaytimeTracking", "StopPlaytimeTrackingForAllItems", "AddRequiredTag", "AddRequiredTagGroup", "AddExcludedTag", "AddRequiredKeyValueTag", "SetReturnOnlyIDs", "SetReturnKeyValueTags",
            "SetReturnLongDescription", "SetReturnMetadata", "SetReturnChildren", "SetReturnAdditionalPreviews", "SetReturnTotalOnly", "SetReturnPlaytimeStats", "SetLanguage", "SetAllowCachedResponse", "SetAdminQuery",
            "SetCloudFileNameFilter", "SetMatchAnyTag", "SetSearchText", "SetRankedByTrendDays", "SetTimeCreatedDateRange", "SetTimeUpdatedDateRange");
        Check(Obj("STEAMUGC_INTERFACE_VERSION021", true).Slots.All(s => s == null || s.Impl == null), "the game-server UGC object must stay all default");

        // per-version prefix of SteamUGCDetails_t
        Check(SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION021", false) == 9784 && SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION020", false) == 9772 && SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION009", false) == 9772
            && SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION008", false) == 9756 && SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION003", false) == 9756 && SteamUGC.DetailsEnd("STEAMUGC_INTERFACE_VERSION011", true) == 9756, "DetailsEnd per version");
        Check(SteamUGC.DetailsSize(9784) == 9784 && SteamUGC.DetailsSize(9772) == 9776 && SteamUGC.DetailsSize(9756) == 9760, "DetailsSize");

        foreach (var name in SpecStore.Names().Where(x => Regex.IsMatch(x, @"^STEAMUGC_INTERFACE_VERSION\d+$")))
        {
            var o = Obj(name);
            var rows = o.Slots.Where(s => s != null).Select(s => s.Row).ToList();
            var has = new Func<string, bool>(m => rows.Any(r => r.Name == m));
            if (has("GetNumSubscribedItems"))
            {
                var flag = rows.First(r => r.Name == "GetNumSubscribedItems").ParamNames.Length == 1;
                Check(Call(o, "GetNumSubscribedItems", 0) == 2 && (!flag || Call(o, "GetNumSubscribedItems", 1) == 3), name + " GetNumSubscribedItems");
                var ids = Buf(64);
                var n = Call(o, "GetSubscribedItems", (long)ids, 8, 1);   // the flag only exists in 021, where it adds the disabled item (the extra argument is ignored elsewhere)
                var want = flag ? 3 : 2;
                Check(n == want, name + " GetSubscribedItems returned " + n);
                Check(Marshal.ReadInt64(ids, 0) == 111 && Marshal.ReadInt64(ids, 8) == 222 && (!flag || Marshal.ReadInt64(ids, 16) == 333) && Untouched(ids, want * 8, 64), name + " GetSubscribedItems ids/order/overrun");
                Check(Call(o, "GetSubscribedItems", 0, 8) == 0 && Call(o, "GetSubscribedItems", (long)ids, 0) == 0, name + " GetSubscribedItems with NULL / 0");
            }
            if (has("GetItemState"))
                Check(Call(o, "GetItemState", 111) == 5 && Call(o, "GetItemState", 222) == 9 && Call(o, "GetItemState", 333) == 1 && Call(o, "GetItemState", 999) == 0, name + " GetItemState");
            if (has("GetItemInstallInfo"))
            {
                var row = rows.First(r => r.Name == "GetItemInstallInfo");
                var size = Buf(16); var folder = Buf(520); var extra = Buf(16);
                var ok = Call(o, "GetItemInstallInfo", 111, (long)size, (long)folder, 512, row.ParamNames.Length > 4 ? (long)extra : 0);
                Check(ok == 1 && Marshal.ReadInt64(size) == 5000 && Ansi(folder).EndsWith(Path.Combine("workshop", "content", "480", "111"), StringComparison.OrdinalIgnoreCase) && Untouched(size, 8, 16), name + " GetItemInstallInfo size/folder");
                if (row.ParamNames.Length > 4)
                {
                    var stamp = row.ParamNames[4] == "punTimeStamp";
                    Check(stamp ? Marshal.ReadInt32(extra) != -1 && Untouched(extra, 4, 16) : Marshal.ReadByte(extra) == 0 && Untouched(extra, 1, 16), name + " GetItemInstallInfo 5th pointer (" + row.ParamNames[4] + ") written with its own width");
                }
                Check(Call(o, "GetItemInstallInfo", 111, (long)size, (long)folder, 5) == 0 && Call(o, "GetItemInstallInfo", 222, (long)size, (long)folder, 512) == 0 && Call(o, "GetItemInstallInfo", 111, (long)size, 0, 512) == 0, name + " GetItemInstallInfo failures");
            }
            if (has("CreateQueryUserUGCRequest") && has("SendQueryUGCRequest"))
            {
                var h = (ulong)Call(o, "CreateQueryUserUGCRequest", 0, 6, 0, 0, 480, 480, 1);
                Check(h != 0 && h != ulong.MaxValue, name + " query handle " + h);
                Drain(false);
                var c = (ulong)Call(o, "SendQueryUGCRequest", (long)h);
                var q = Result(c, 3401);
                Check(q != null && BitConverter.ToUInt64(q, 0) == h && BitConverter.ToInt32(q, 8) == 1 && BitConverter.ToUInt32(q, 12) == 2 && BitConverter.ToUInt32(q, 16) == 2, name + " SendQueryUGCRequest result");
                Check(Drain(false).Any(p => p.Id == 703 && BitConverter.ToUInt32(p.Data, 12) == 280), name + " 3401 callback size");
                var end = SteamUGC.DetailsEnd(name, rows.Any(r => r.Name == "GetQueryUGCResult_old"));
                var det = Buf(9784 + 16);
                Check(Call(o, "GetQueryUGCResult", (long)h, 0, (long)det) == 1, name + " GetQueryUGCResult");
                Check(Marshal.ReadInt64(det, 0) == 111 && Marshal.ReadInt32(det, 8) == 1 && Marshal.ReadInt32(det, 20) == 480 && Marshal.ReadByte(det, 24 + 128) == 0 && Marshal.ReadByte(det, 24 + 127) == (byte)'T' && Marshal.ReadByte(det, 24) == (byte)'T'
                    && Ansi(det + 153) == "desc" && Marshal.ReadInt64(det, 8160) == 76561198000000000L && Ansi(det + 8187) == "a,b" && Ansi(det + 9232) == "f.bin" && Marshal.ReadInt32(det, 9492) == 1000 && Ansi(det + 9500) == "http://x/y", name + " details fields");
                Check(Untouched(det, end, 9784 + 16), name + " details wrote past its prefix (" + end + ")");
                if (end >= 9772) Check(Marshal.ReadInt32(det, 9756) == 3 && Marshal.ReadInt32(det, 9760) == 1 && BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(det, 9764)), 0) == 0.75f, name + " details votes/score");
                if (end >= 9784) Check(Marshal.ReadInt64(det, 9776) == 5000, name + " details total size");
                Check(Call(o, "GetQueryUGCResult", (long)h, 2, (long)det) == 0 && Call(o, "GetQueryUGCResult", 777, 0, (long)det) == 0, name + " GetQueryUGCResult out of range / unknown handle");
                Check(Call(o, "ReleaseQueryUGCRequest", (long)h) == 1 && Call(o, "ReleaseQueryUGCRequest", (long)h) == 0, name + " ReleaseQueryUGCRequest");
            }
            if (has("CreateQueryUGCDetailsRequest"))
            {
                Check(Call(o, "CreateQueryUGCDetailsRequest", 0, 0) == -1, name + " CreateQueryUGCDetailsRequest(NULL, 0)");
                var ids = Buf(16); Marshal.WriteInt64(ids, 0, 999); Marshal.WriteInt64(ids, 8, 111);
                var h = (ulong)Call(o, "CreateQueryUGCDetailsRequest", (long)ids, 2);
                var q = Result((ulong)Call(o, "SendQueryUGCRequest", (long)h), 3401);
                var det = Buf(9784 + 8);
                Call(o, "GetQueryUGCResult", (long)h, 0, (long)det);
                Check(q != null && BitConverter.ToUInt32(q, 12) == 2 && Marshal.ReadInt64(det) == 999 && Marshal.ReadInt32(det, 8) == 9, name + " query by ids: an unknown id reads as not found (9)");
                Check(Call(o, "SendQueryUGCRequest", 12345) == 0, name + " SendQueryUGCRequest(unknown) is the invalid call");
            }
            if (has("AddRequiredTag")) Check(Call(o, "AddRequiredTag", 1, 0) == 1 && (!has("AddExcludedTag") || Call(o, "AddExcludedTag", 1, 0) == 1), name + " query setters answer true");
            if (has("StartPlaytimeTracking"))
            {
                var c1 = (ulong)Call(o, "StartPlaytimeTracking", 0, 0); var c2 = (ulong)Call(o, "StopPlaytimeTracking", 0, 0); var c3 = (ulong)Call(o, "StopPlaytimeTrackingForAllItems");
                Check(Result(c1, 3410, 4) != null && Result(c2, 3411, 4) != null && Result(c3, 3411, 4) != null && Result(c1, 3411, 4) == null, name + " playtime tracking call results use their own ids");
            }
        }

        // details by id and subscribe / unsubscribe, with the server replaced by a stub
        var log = new List<string>();
        var item555 = "{\"PublishedFileId\":555,\"CreatorAppId\":480,\"ConsumerAppId\":480,\"Title\":\"five\",\"FileSize\":10,\"TotalFilesSize\":20}";
        SteamUGC.Server = (method, path, body) =>
        {
            log.Add(method + " " + path);
            if (method == "GET" && path == "api/workshop/items/555") return J.Parse(item555);
            if (method == "GET") return null;
            if (method == "POST" && path.EndsWith("/subscribe")) return J.Parse("{\"Success\":true,\"Subscription\":{\"PublishedFileId\":555,\"SubscribedAtUtc\":\"2024-05-01T00:00:00Z\",\"DisabledLocally\":false,\"Item\":" + item555 + "}}");
            if (method == "DELETE") return J.Parse("{\"Success\":true}");
            return new Dictionary<string, object>();
        };
        foreach (var name in new[] { "STEAMUGC_INTERFACE_VERSION001", "STEAMUGC_INTERFACE_VERSION003", "STEAMUGC_INTERFACE_VERSION021" })
        {
            var o = Obj(name);
            Drain(false);
            var c = (ulong)Call(o, "RequestUGCDetails", 555, 0);
            SteamUGC.Drain();
            var cb = Drain(false).FirstOrDefault(p => p.Id == 703 && BitConverter.ToUInt64(p.Data, 0) == c);
            var end = SteamUGC.DetailsEnd(name, false); var size = SteamUGC.DetailsSize(end);
            var r = Result(c, 3402);
            Check(cb != null && BitConverter.ToUInt32(cb.Data, 12) == size + 8 && r != null && BitConverter.ToInt64(r, 0) == 555 && r[size] == 0 && Encoding.UTF8.GetString(r, 24, 4) == "five", name + " RequestUGCDetails of an uncached id (callback " + (size + 8) + " bytes)");
            c = (ulong)Call(o, "RequestUGCDetails", 111, 0);
            SteamUGC.Drain();
            r = Result(c, 3402);
            Check(r != null && BitConverter.ToInt64(r, 0) == 111 && r[size] == 1, name + " RequestUGCDetails of a subscribed id reports cachedData");
        }
        var u = Obj("STEAMUGC_INTERFACE_VERSION021");
        Drain(false); log.Clear();
        var sc = (ulong)Call(u, "SubscribeItem", 555);
        SteamUGC.Drain();
        var sr = Result(sc, 1313, 16);
        var pend = Drain(false);
        Check(sr != null && BitConverter.ToInt32(sr, 0) == 1 && BitConverter.ToUInt64(sr, 8) == 555 && pend.Any(p => p.Id == 3405 && BitConverter.ToUInt64(p.Data, 8) == 555) && log.Contains("POST api/workshop/items/555/subscribe"), "SubscribeItem completes 1313 and posts ItemInstalled_t");
        Check(Call(u, "GetNumSubscribedItems", 0) == 3, "a subscription joins the list");
        var uc = (ulong)Call(u, "UnsubscribeItem", 555);
        SteamUGC.Drain();
        var ur = Result(uc, 1315, 16);
        Check(ur != null && BitConverter.ToInt32(ur, 0) == 1 && Call(u, "GetNumSubscribedItems", 0) == 2, "UnsubscribeItem completes 1315 and drops the item");
    }

    // ------------------------------------------------------------ ISteamGameServerStats ------------------------------------------------------------

    private static void GameServerStats()
    {
        var log = new List<string>(); object? put = null;
        const ulong Id = 76561198000000042UL, Other = 76561198000000043UL;
        SteamGameServerStats.Server = (method, path, body) =>
        {
            log.Add(method + " " + path);
            if (method == "GET") return J.Parse("{\"SteamId\":" + Id + ",\"Stats\":[{\"Name\":\"kills\",\"Data\":5},{\"Name\":\"ratio\",\"Data\":" + BitConverter.ToUInt32(BitConverter.GetBytes(1.5f), 0) + "}],\"Achievements\":[{\"Name\":\"A\",\"Earned\":true,\"Progress\":0,\"MaxProgress\":0}]}");
            put = body; return new Dictionary<string, object>();
        };
        Bound(@"^SteamGameServerStats\d+$", true, "RequestUserStats", "GetUserStatFloat", "GetUserStatInt32", "GetUserAchievement", "SetUserStatFloat", "SetUserStatInt32", "UpdateUserAvgRateStat", "SetUserAchievement", "ClearUserAchievement", "StoreUserStats");
        Check(Obj("SteamGameServerStats001", false).Slots.All(s => s == null || s.Impl == null), "the client object of the game-server stats must stay default");
        var o = Obj("SteamGameServerStats001", true);
        Drain(true);
        var c = (ulong)Call(o, "RequestUserStats", (long)Id);
        SteamGameServerStats.Drain();
        var r = Result(c, 1800, 12);
        var cb = Drain(true).FirstOrDefault(p => p.Id == 703 && BitConverter.ToUInt64(p.Data, 0) == c);
        Check(r != null && BitConverter.ToInt32(r, 0) == 1 && BitConverter.ToUInt64(r, 4) == Id && cb != null && BitConverter.ToUInt32(cb.Data, 12) == 12 && (c & (1UL << 40)) != 0, "RequestUserStats completes GSStatsReceived_t (12 bytes, pack 4) on the game-server queue");
        var v = Buf(8); var name = Str("kills");
        Check(Call(o, "GetUserStatInt32", (long)Id, (long)name, (long)v) == 1 && Marshal.ReadInt32(v) == 5, "GetUserStatInt32");
        Check(Call(o, "GetUserStatFloat", (long)Id, (long)Str("ratio"), (long)v) == 1 && BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(v)), 0) == 1.5f, "GetUserStatFloat reads the IEEE bits");
        Check(Call(o, "GetUserStatInt32", (long)Id, (long)Str("nope"), (long)v) == 0 && Marshal.ReadInt32(v) == 0, "an unknown stat is false and reads 0");
        var ach = Buf(2);
        Check(Call(o, "GetUserAchievement", (long)Id, (long)Str("A"), (long)ach) == 1 && Marshal.ReadByte(ach) == 1 && Marshal.ReadByte(ach, 1) == 0xFF, "GetUserAchievement");
        var setF = Plumbing.Calli<Plumbing.CF3>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(float));
        var avg = Plumbing.Calli<Plumbing.CF3D>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(float), typeof(double));
        Check(setF(Fn(o, "SetUserStatFloat"), (long)o.Ptr, (long)Id, (long)Str("ratio"), 2.5f) == 1 && Call(o, "GetUserStatFloat", (long)Id, (long)Str("ratio"), (long)v) == 1 && BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(v)), 0) == 2.5f, "SetUserStatFloat keeps the float");
        Check(avg(Fn(o, "UpdateUserAvgRateStat"), (long)o.Ptr, (long)Id, (long)Str("rate"), 10f, 4.0) == 1 && Call(o, "GetUserStatFloat", (long)Id, (long)Str("rate"), (long)v) == 1 && BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(v)), 0) == 2.5f, "UpdateUserAvgRateStat = count / seconds");
        Check(avg(Fn(o, "UpdateUserAvgRateStat"), (long)o.Ptr, (long)Id, (long)Str("rate"), 1f, 0.0) == 0, "UpdateUserAvgRateStat refuses a zero length");
        Check(Call(o, "SetUserStatInt32", (long)Id, (long)name, 9) == 1 && Call(o, "SetUserAchievement", (long)Id, (long)Str("B")) == 1 && Call(o, "ClearUserAchievement", (long)Id, (long)Str("A")) == 1, "set stat / set and clear achievement");
        log.Clear(); put = null;
        c = (ulong)Call(o, "StoreUserStats", (long)Id);
        SteamGameServerStats.Drain();
        r = Result(c, 1801, 12);
        Check(r != null && BitConverter.ToInt32(r, 0) == 1 && BitConverter.ToUInt64(r, 4) == Id && log.SequenceEqual(new[] { "PUT api/gameservers/stats/users/" + Id }), "StoreUserStats completes GSStatsStored_t and PUTs the document");
        var stats = J.L(put, "Stats").ToDictionary(s => J.S(s, "Name"), s => J.U64(s, "Data"));
        var achs = J.L(put, "Achievements").ToDictionary(a => J.S(a, "Name"), a => J.B(a, "Earned"));
        Check(stats["kills"] == 9 && stats["ratio"] == BitConverter.ToUInt32(BitConverter.GetBytes(2.5f), 0) && stats["rate"] == BitConverter.ToUInt32(BitConverter.GetBytes(2.5f), 0) && !achs["A"] && achs["B"], "the stored document carries ints, float bits and achievements");
        // a user this process never loaded: the server copy is read first, then the local change goes on top
        log.Clear();
        Call(o, "SetUserStatInt32", (long)Other, (long)name, 3);
        c = (ulong)Call(o, "StoreUserStats", (long)Other);
        SteamGameServerStats.Drain();
        Check(log.Count == 2 && log[0].StartsWith("GET ") && log[1].StartsWith("PUT ") && J.L(put, "Stats").Any(s => J.S(s, "Name") == "ratio") && J.L(put, "Stats").Any(s => J.S(s, "Name") == "kills" && J.U64(s, "Data") == 3), "StoreUserStats loads the server copy before the PUT");
        SteamGameServerStats.Server = (m, p, b) => null;
        c = (ulong)Call(o, "RequestUserStats", 5);
        SteamGameServerStats.Drain();
        r = Result(c, 1800, 12);
        Check(r != null && BitConverter.ToInt32(r, 0) == 2, "a failed server call completes with Fail");
    }

    /// <summary>The status of an inventory result once the worker thread finished it (22 = still pending).</summary>
    private static long Status(IfaceObj inv, long handle)
    {
        for (var i = 0; i < 60; i++) { var s = Call(inv, "GetResultStatus", handle); if (s != 22) return s; Thread.Sleep(50); }
        return 22;
    }

    // ------------------------------------------------------------------ gap ports ------------------------------------------------------------------

    private static void Gaps(string tmp)
    {
        Drain(false);
        // ---- bind coverage in every version of the family ----
        Bound(@"^SteamUser\d+$", false, "InitiateGameConnection", "InitiateGameConnection_DEPRECATED", "AdvertiseGame", "RequestEncryptedAppTicket", "GetEncryptedAppTicket", "GetPlayerSteamLevel", "BIsPhoneVerified", "GetDurationControl", "BSetDurationControlOnlineState", "GetAuthTicketForWebApi");
        Bound(@"^SteamUtils\d+$", false, "GetSecondsSinceAppActive", "GetSecondsSinceComputerActive", "GetCurrentBatteryPower", "CheckFileSignature", "ShowGamepadTextInput", "GetEnteredGamepadTextLength", "GetEnteredGamepadTextInput", "DismissGamepadTextInput");
        Bound(@"^STEAMAPPS_INTERFACE_VERSION\d+$", false, "GetAvailableGameLanguages", "GetEarliestPurchaseUnixTime", "InstallDLC", "MarkContentCorrupt", "GetAppInstallDir", "GetAppOwner", "GetDlcDownloadProgress", "GetAppBuildId", "GetLaunchCommandLine", "SetDlcContext", "GetNumBetas", "GetBetaInfo", "SetActiveBeta");
        Bound(@"^SteamFriends\d+$", false, "GetFriendRichPresenceKeyCount", "GetFriendRichPresenceKeyByIndex", "GetFriendCountFromSource", "GetFriendFromSourceByIndex", "GetFriendSteamLevel", "GetPlayerNickname", "SetListenForFriendsMessages", "GetFriendsGroupIDByIndex",
            "InviteUserToGame", "SetPersonaName", "JoinClanChatRoom", "LeaveClanChatRoom", "CloseClanChatWindowInSteam", "GetClanChatMessage", "GetClanActivityCounts", "GetFriendCount", "GetFriendByIndex", "HasFriend");
        Bound(@"^STEAMREMOTESTORAGE_INTERFACE_VERSION\d+$", false, "IsCloudEnabledForApp", "IsCloudEnabledForAccount", "GetQuota", "FilePersisted", "SetSyncPlatforms", "GetSyncPlatforms", "FileReadAsync", "FileReadAsyncComplete", "FileWriteStreamOpen", "FileWriteStreamWriteChunk",
            "FileWriteStreamClose", "FileWriteStreamCancel", "BeginFileWriteBatch", "EndFileWriteBatch", "EnumerateUserPublishedFiles", "EnumerateUserSharedWorkshopFiles");
        Bound(@"^STEAMINVENTORY_INTERFACE_V\d+$", false, "InspectItem", "StartUpdateProperties", "RemoveProperty", "SetProperty", "SetPropertyString", "SetPropertyBool", "SetPropertyInt64", "SetPropertyFloat", "SubmitUpdateProperties");
        Bound(@"^STEAMUSERSTATS_INTERFACE_VERSION(00[3-9]|01\d)$", false, "GetUserStat", "GetUserStatFloat", "GetUserStatInt32", "GetUserAchievementAndUnlockTime", "ResetAllStats", "FindLeaderboard", "GetLeaderboardEntryCount", "GetLeaderboardSortMethod", "GetLeaderboardDisplayType",
            "DownloadLeaderboardEntriesForUsers", "GetNumberOfCurrentPlayers", "RequestGlobalStats", "GetMostAchievedAchievementInfo", "GetNextMostAchievedAchievementInfo");
        Bound(@"^SteamGameServer\d+$", true, "GetPublicIP_old", "GetPublicIP", "LogOn", "LogOnAnonymous", "SetKeyValue", "ClearAllKeyValues", "RequestUserGroupStatus", "HandleIncomingPacket");
        Bound(@"^STEAMHTTP_INTERFACE_VERSION\d+$", false, "SetCookie", "ReleaseCookieContainer", "GetHTTPStreamingResponseBodyData");
        Check(Obj("SteamFriends004").Slots.First(s => s != null && s.Row.Name == "GetFriendGamePlayed").Impl == null && Obj("SteamFriends005").Slots.First(s => s != null && s.Row.Name == "GetFriendGamePlayed").Impl != null,
            "GetFriendGamePlayed is bound only in the versions that take FriendGameInfo_t");

        // ---- SteamUser ----
        var user = Obj("SteamUser023");
        var blob = Buf(64);
        Check(Call(user, "InitiateGameConnection_DEPRECATED", (long)blob, 64, 1, 2, 3, 0) == 24 && Marshal.ReadInt32(blob) == 20 && Untouched(blob, 24, 64), "InitiateGameConnection writes a 24 byte ticket and returns its size");
        Check(Call(user, "InitiateGameConnection_DEPRECATED", (long)blob, 8, 1, 2, 3, 0) == 0, "InitiateGameConnection with a small buffer returns 0");
        Srv.PlayerLevel = 7;
        Check(Call(user, "GetPlayerSteamLevel") == 7 && Call(user, "BIsPhoneVerified") == 1 && Call(user, "GetAuthTicketForWebApi", 0) == 1, "player level, phone verified, web api ticket");
        Check(Call(user, "BSetDurationControlOnlineState", 0) == 0 && Call(user, "BSetDurationControlOnlineState", 1) == 1 && Call(user, "BSetDurationControlOnlineState", 3) == 1 && Call(user, "BSetDurationControlOnlineState", 4) == 0, "BSetDurationControlOnlineState accepts the three real states");
        var dc = Result((ulong)Call(user, "GetDurationControl"), 167, 32);
        Check(dc != null && BitConverter.ToInt32(dc, 0) == 1 && BitConverter.ToInt32(dc, 4) == 480 && dc[8] == 0 && BitConverter.ToInt32(dc, 16) == 1, "GetDurationControl completes DurationControl_t");
        var data = Buf(8, 1);
        foreach (var bad in new[] { new[] { 0L, 5L }, new[] { (long)data, -1L }, new[] { (long)data, 65537L } })
            Check(BitConverter.ToInt32(Result((ulong)Call(user, "RequestEncryptedAppTicket", bad[0], bad[1]), 154, 4) ?? new byte[4], 0) == 8, "RequestEncryptedAppTicket(" + bad[0] + ", " + bad[1] + ") is InvalidParam");
        var pcb = Buf(4); var tk = Buf(16);
        Check(Call(user, "GetEncryptedAppTicket", (long)tk, 16, (long)pcb) == 0 && Marshal.ReadInt32(pcb) == 0 && Untouched(tk, 0, 16), "GetEncryptedAppTicket without a ticket writes the size 0 only");

        // ---- SteamUtils ----
        var utils = Obj("SteamUtils011");
        Check(Call(utils, "GetCurrentBatteryPower") is >= 0 and <= 255 && Call(utils, "GetSecondsSinceAppActive") >= 0, "battery and app active time");
        Check(Result((ulong)Call(utils, "CheckFileSignature", (long)Str("x.dll")), 705, 4) is { } cfs && BitConverter.ToInt32(cfs, 0) == 1, "CheckFileSignature completes ValidSignature");
        Check(Call(utils, "ShowGamepadTextInput", 0, 0, (long)Str("d"), 0, (long)Str("")) == 0 && Call(utils, "GetEnteredGamepadTextLength") == 0 && Call(utils, "GetEnteredGamepadTextInput", (long)Buf(8), 8) == 0, "gamepad text input with no characters / no text entered");

        // ---- SteamApps ----
        var game = Path.Combine(tmp, "lib", "steamapps", "common", "TheGame");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(tmp, "lib", "steamapps", "appmanifest_480.acf"), "\"AppState\"\n{\n\t\"appid\"\t\t\"480\"\n\t\"installdir\"\t\t\"TheGame\"\n\t\"buildid\"\t\t\"1234\"\n}\n");
        SteamApps.GameDir = game;
        var apps = Obj("STEAMAPPS_INTERFACE_VERSION009");
        Check(Call(apps, "GetAppBuildId") == 1234, "GetAppBuildId reads the manifest");
        var dir = Buf(300);
        var n = Call(apps, "GetAppInstallDir", 480, (long)dir, 260);
        Check(n == game.Length && Ansi(dir) == game && Untouched(dir, game.Length + 1, 300), "GetAppInstallDir copies the manifest folder");
        Check(Call(apps, "GetAppInstallDir", 480, (long)dir, 4) == 3 && Ansi(dir) == game.Substring(0, 3), "GetAppInstallDir truncates to the buffer");
        var flags = Buf(4); var build = Buf(4); var bname = Buf(32); var bdesc = Buf(32); var last = Buf(4);
        Check(Call(apps, "GetBetaInfo", 0, (long)flags, (long)build, (long)bname, 32, (long)bdesc, 32, (long)last) == 1 && Marshal.ReadInt32(flags) == 0 && Marshal.ReadInt32(build) == 1234 && Ansi(bname) == "public" && Ansi(bdesc) == "Default branch" && Marshal.ReadInt32(last) == 0, "GetBetaInfo v009 (8 parameters)");
        Check(Call(apps, "GetBetaInfo", 1, (long)flags, (long)build, (long)bname, 32, (long)bdesc, 32, (long)last) == 0, "GetBetaInfo index 1 is false");
        last = Buf(4);
        Check(Call(Obj("STEAMAPPS_INTERFACE_VERSION008"), "GetBetaInfo", 0, (long)flags, (long)build, (long)bname, 32, (long)bdesc, 32, (long)last) == 1 && Marshal.ReadInt32(last) == -1, "GetBetaInfo v008 (7 parameters) does not touch an eighth pointer");
        var avail = Buf(4); var priv = Buf(4);
        Check(Call(apps, "GetNumBetas", (long)avail, (long)priv) == 1 && Marshal.ReadInt32(avail) == 1 && Marshal.ReadInt32(priv) == 0 && Call(apps, "SetActiveBeta", (long)Str("public")) == 1 && Call(apps, "SetActiveBeta", (long)Str("x")) == 0, "betas");
        Drain(false);
        Call(apps, "InstallDLC", 777);
        Check(Drain(false).Any(p => p.Id == 1005 && BitConverter.ToUInt32(p.Data, 0) == 777), "InstallDLC posts DlcInstalled_t");
        var owner = Buf(8);
        Check(Call(apps, "GetAppOwner", (long)owner) == (long)owner && Marshal.ReadInt64(owner) == (long)Srv.SelfId && Call(apps, "SetDlcContext", 0) == 1 && Call(apps, "GetEarliestPurchaseUnixTime", 480) == 1, "app owner, dlc context");
        Check(Call(apps, "GetLaunchCommandLine", (long)dir, 260) >= 0 && Call(apps, "GetAvailableGameLanguages") != 0, "launch command line, languages");

        // ---- SteamRemoteStorage ----
        RemoteStorage.Init(7);
        var rs = Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION016");
        var payload = Buf(10, 0); for (var i = 0; i < 10; i++) Marshal.WriteByte(payload, i, (byte)(i + 1));
        Check(Call(rs, "FileWrite", (long)Str("save.dat"), (long)payload, 10) == 1 && Call(rs, "IsCloudEnabledForApp") == 1 && Call(rs, "IsCloudEnabledForAccount") == 1 && Call(rs, "FilePersisted", (long)Str("save.dat")) == 1 && Call(rs, "FilePersisted", (long)Str("no.dat")) == 0, "cloud enabled, persisted");
        var q = Buf(16);
        Check(Call(rs, "GetQuota", (long)q, (long)q + 8) == 1 && Marshal.ReadInt64(q) == 1L << 30 && Marshal.ReadInt64(q, 8) == (1L << 30) - 10, "GetQuota v016 writes uint64 values");
        q = Buf(16);
        Check(Call(Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION013"), "GetQuota", (long)q, (long)q + 8) == 1 && Marshal.ReadInt32(q) == 1 << 30 && Untouched(q, 4, 8) && Marshal.ReadInt32(q, 8) == (1 << 30) - 10 && Untouched(q, 12, 16), "GetQuota v013 writes int32 values only");
        var call = (ulong)Call(rs, "FileReadAsync", (long)Str("save.dat"), 2, 5);
        var rr = Result(call, 1332, 24);
        Check(call != 0 && rr != null && BitConverter.ToUInt64(rr, 0) == call && BitConverter.ToInt32(rr, 8) == 1 && BitConverter.ToInt32(rr, 12) == 2 && BitConverter.ToInt32(rr, 16) == 5, "FileReadAsync completes 1332");
        Check(Call(rs, "FileReadAsync", (long)Str("save.dat"), 2, 5) == 0, "a second read of the same file while one is pending is the invalid call");
        var rb = Buf(8);
        Check(Call(rs, "FileReadAsyncComplete", (long)call, (long)rb, 5) == 1 && Marshal.ReadByte(rb) == 3 && Marshal.ReadByte(rb, 4) == 7 && Untouched(rb, 5, 8) && Call(rs, "FileReadAsyncComplete", (long)call, (long)rb, 5) == 0, "FileReadAsyncComplete copies the range once");
        Check(Call(rs, "FileReadAsync", (long)Str("save.dat"), 8, 5) == 0 && Call(rs, "FileReadAsync", (long)Str("save.dat"), 0, 0) == 0 && Call(rs, "FileReadAsync", (long)Str("none"), 0, 1) == 0, "invalid async reads");
        var h = (ulong)Call(rs, "FileWriteStreamOpen", (long)Str("stream.dat"));
        Check(h != 0 && Call(rs, "FileWriteStreamWriteChunk", (long)h, (long)payload, 4) == 1 && Call(rs, "FileWriteStreamWriteChunk", (long)h, (long)payload + 4, 3) == 1 && Call(rs, "FileWriteStreamClose", (long)h) == 1
            && File.ReadAllBytes(Path.Combine(tmp, "userdata", "7", "remote", "stream.dat")).SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7 }) && Call(rs, "FileWriteStreamClose", (long)h) == 0, "write stream buffers chunks and writes on close");
        h = (ulong)Call(rs, "FileWriteStreamOpen", (long)Str("cancel.dat"));
        Check(Call(rs, "FileWriteStreamCancel", (long)h) == 1 && !File.Exists(Path.Combine(tmp, "userdata", "7", "remote", "cancel.dat")), "write stream cancel");
        Check(Call(rs, "BeginFileWriteBatch") == 1 && Call(rs, "BeginFileWriteBatch") == 0 && Call(rs, "EndFileWriteBatch") == 1 && Call(rs, "EndFileWriteBatch") == 0, "write batch state");
        Check(Call(rs, "GetSyncPlatforms", (long)Str("save.dat")) == -1 && Call(rs, "SetSyncPlatforms", (long)Str("save.dat"), 2) == 1 && Call(rs, "GetSyncPlatforms", (long)Str("save.dat")) == 2, "sync platforms default to all, then follow SetSyncPlatforms");
        var en = Result((ulong)Call(rs, "EnumerateUserPublishedFiles", 0), 1312, 416);
        Check(en != null && BitConverter.ToInt32(en, 0) == 1 && BitConverter.ToInt32(en, 4) == 0, "EnumerateUserPublishedFiles completes empty");

        // ---- SteamInventory (properties follow the legacy: nothing stored, Submit answers an empty Ok result) ----
        var inv = Obj("STEAMINVENTORY_INTERFACE_V003");
        var hu = (ulong)Call(inv, "StartUpdateProperties");
        Check(hu != 0 && Call(inv, "SetPropertyString", (long)hu, 1, (long)Str("name"), (long)Str("v")) == 1 && Call(inv, "RemoveProperty", (long)hu, 1, (long)Str("name")) == 1 && Call(inv, "SetPropertyBool", 999, 1, (long)Str("name"), 1) == 0, "property updates on a known / unknown handle");
        var rh = Buf(4);
        Drain(false);
        Check(Call(inv, "SubmitUpdateProperties", (long)hu, (long)rh) == 1 && Status(inv, Marshal.ReadInt32(rh)) == 1 && Drain(false).Any(p => p.Id == 4700), "SubmitUpdateProperties answers an Ok result");
        Check(Call(inv, "SubmitUpdateProperties", (long)hu, (long)rh) == 1 && Status(inv, Marshal.ReadInt32(rh)) == 8, "Submit of a spent handle is InvalidParam");

        // ---- SteamUserStats ----
        var us = Obj("STEAMUSERSTATS_INTERFACE_VERSION013");
        var nm = Buf(16); var pct = Buf(4); var achd = Buf(1);
        Check(Call(us, "GetMostAchievedAchievementInfo", (long)nm, 16, (long)pct, (long)achd) == -1 && Marshal.ReadByte(nm) == 0 && Marshal.ReadInt32(pct) == 0 && Marshal.ReadByte(achd) == 0 && Call(us, "GetNextMostAchievedAchievementInfo", 0, (long)nm, 16, (long)pct, (long)achd) == -1, "the most-achieved iterators end at once");
        var gs = Result((ulong)Call(us, "RequestGlobalStats", 1), 1112, 16);
        Check(gs != null && BitConverter.ToUInt64(gs, 0) == 480 && BitConverter.ToInt32(gs, 8) == 1, "RequestGlobalStats completes GlobalStatsReceived_t (16 bytes)");
        var sv = Buf(4);
        Check(Call(us, "GetUserStatInt32", 12345, (long)Str("x"), (long)sv) == 0 && Untouched(sv, 0, 4) && Call(us, "ResetAllStats", 1) == 1 && Call(us, "GetLeaderboardEntryCount", 5) == 0, "GetUserStat of an unloaded user, ResetAllStats, leaderboard info default");

        // ---- SteamFriends ----
        var fr = Obj("SteamFriends018");
        Check(Call(fr, "GetPlayerNickname", 1) == 0 && Call(fr, "GetFriendsGroupIDByIndex", 0) == -1 && Call(fr, "SetListenForFriendsMessages", 1) == 1 && Call(fr, "LeaveClanChatRoom", 5) == 1, "nickname NULL, no groups, clan chat leave");
        var jc = Result((ulong)Call(fr, "JoinClanChatRoom", 99), 342, 12);
        Check(jc != null && BitConverter.ToUInt64(jc, 0) == 99 && BitConverter.ToInt32(jc, 8) == 2, "JoinClanChatRoom completes with DoesntExist (2)");
        Check(Call(Obj("SteamFriends001"), "GetFriendCount") == 0, "GetFriendCount without flags (v001)");
        Check(Call(fr, "GetFriendRichPresenceKeyCount", 1) == 0 && Ansi((IntPtr)Call(fr, "GetFriendRichPresenceKeyByIndex", 1, 0)) == "", "rich presence key list of an unknown user");

        // ---- SteamGameServer (bound only: running them would register with a server) ----
        var gso = Obj("SteamGameServer015", true);
        Check(Call(gso, "RequestUserGroupStatus", 1, 2) == 1 && Call(gso, "HandleIncomingPacket", 0, 0, 0, 0) == 1, "RequestUserGroupStatus / HandleIncomingPacket answer true");
        Check(Call(Obj("SteamGameServer012", true), "GetPublicIP_old") == 0, "GetPublicIP_old returns the (not yet known) public address as a plain uint32");
    }
}
