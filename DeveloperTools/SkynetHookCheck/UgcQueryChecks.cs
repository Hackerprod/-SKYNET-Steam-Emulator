using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>ISteamUGC listing against a fake server: the observed Dota sequences, paging, failures, hostile data, stat widths, handle cap, hosted items without marker, hosted subscribe.</summary>
internal static partial class ContentChecks
{
    /// <summary>The server side of api/workshop/query as the plan's protocol describes it (the fake only parses the parameters it needs).</summary>
    private sealed class FakeUgc
    {
        public readonly List<string> Log = new List<string>();
        public readonly Dictionary<ulong, Dictionary<string, object>> Items = new Dictionary<ulong, Dictionary<string, object>>();
        public readonly List<ulong> Order = new List<ulong>(), Subscribed = new List<ulong>(), Published = new List<ulong>();
        public Func<string, object?>? Canned;     // returns the whole answer for a query path (may throw); null from it = fall through to the normal answer
        public int ForcedTotal = -1; public string NextCursor = "";

        public void Add(Dictionary<string, object> it) { var id = Convert.ToUInt64(it["PublishedFileId"]); Items[id] = it; Order.Add(id); }

        public object? Handle(string method, string path, object? body)
        {
            lock (Log) Log.Add(method + " " + path);
            if (method == "GET" && path.StartsWith("api/workshop/items/", StringComparison.Ordinal))
            {
                var id = ulong.Parse(path.Substring("api/workshop/items/".Length));
                return Items.TryGetValue(id, out var d) ? d : null;
            }
            if (method == "POST" && path.EndsWith("/subscribe"))
            {
                var id = ulong.Parse(path.Split('/')[3]);
                return Items.TryGetValue(id, out var d) ? new Dictionary<string, object> { ["Success"] = true, ["Subscription"] = new Dictionary<string, object> { ["PublishedFileId"] = id, ["SubscribedAtUtc"] = "2024-05-01T00:00:00Z", ["DisabledLocally"] = false, ["Item"] = d } } : new Dictionary<string, object> { ["Success"] = false };
            }
            if (method != "GET" || !path.StartsWith("api/workshop/query?", StringComparison.Ordinal)) return new Dictionary<string, object>();
            var q = new Dictionary<string, string>();
            foreach (var kv in path.Substring("api/workshop/query?".Length).Split('&')) { var i = kv.IndexOf('='); q[kv.Substring(0, i)] = Uri.UnescapeDataString(kv.Substring(i + 1)); }
            if (Canned != null) { var c = Canned(path); if (c != null) return c; }
            List<ulong> src;
            if (q.ContainsKey("ids")) src = q["ids"].Split(',').Select(ulong.Parse).Where(Items.ContainsKey).ToList();
            else if (q.TryGetValue("list", out var list)) src = list == "subscribed" ? Subscribed.ToList() : list == "published" ? Published.ToList() : new List<ulong>();
            else
            {
                src = Order.ToList();
                if (q.TryGetValue("tags", out var tags)) foreach (var t in tags.Split(',')) src = src.Where(id => Items[id].TryGetValue("TagList", out var tl) && ((object[])tl).Any(x => string.Equals((string)x, t, StringComparison.OrdinalIgnoreCase))).ToList();
            }
            var page = q.TryGetValue("page", out var pg) ? int.Parse(pg) : 1;
            var size = int.Parse(q["pageSize"]);
            var items = src.Skip((page - 1) * size).Take(size).Select(id => (object)Items[id]).ToArray();
            return new Dictionary<string, object> { ["total"] = ForcedTotal >= 0 ? ForcedTotal : src.Count, ["nextCursor"] = NextCursor, ["items"] = items };
        }
    }

    private static Dictionary<string, object> Mk(ulong id, string title, int up = 0, int down = 0, float score = 0)
    {
        return new Dictionary<string, object>
        {
            ["PublishedFileId"] = id, ["CreatorAppId"] = 480, ["ConsumerAppId"] = 480, ["OwnerSteamId"] = 76561198000000000UL, ["FileType"] = 0, ["Title"] = title, ["Description"] = "desc", ["Tags"] = "a,b",
            ["FileName"] = "f.bin", ["PreviewUrl"] = "http://x/y", ["Visibility"] = 0, ["TimeCreated"] = 100, ["TimeUpdated"] = 200, ["FileSize"] = 1000, ["TotalFilesSize"] = 5000,
            ["VotesUp"] = up, ["VotesDown"] = down, ["Score"] = score,
        };
    }

    /// <summary>A hosted item DTO as the plan describes it (counters are the Steam snapshot, camelCase names on purpose: lookups are case-insensitive).</summary>
    private static Dictionary<string, object> Hosted(ulong id, string title, int rev = 1)
    {
        var d = Mk(id, title);
        d.Remove("VotesUp"); d.Remove("VotesDown"); d.Remove("Score");
        d["Hosted"] = true; d["Package"] = new Dictionary<string, object> { ["Revision"] = rev, ["Size"] = 1234, ["Sha256"] = "ab", ["Files"] = 3 };
        d["TagList"] = new object[] { "Bot Script", "Dota" }; d["Tags"] = "";
        d["KeyValueTags"] = new object[] { new Dictionary<string, object> { ["k"] = "lang", ["v"] = "es" }, new Dictionary<string, object> { ["k"] = "ver", ["v"] = "2" } };
        d["Previews"] = new object[] { "/workshop/preview/" + id + "/1" };
        d["PreviewUrl"] = "/workshop/preview/" + id + "/1"; d["Metadata"] = "meta";
        d["votesUp"] = 11; d["votesDown"] = 2; d["score"] = 0.5; d["subscriptions"] = 7; d["favorited"] = 5; d["views"] = 99;
        return d;
    }

    private sealed class Sent { public ulong Handle; public ulong Call; public byte[]? Res; }

    private static Sent Send(IfaceObj o, long h, bool release = false)
    {
        var c = (ulong)Call(o, "SendQueryUGCRequest", h);
        if (release) Call(o, "ReleaseQueryUGCRequest", h);
        SteamUGC.Drain();
        return new Sent { Handle = (ulong)h, Call = c, Res = Result(c, 3401, 280) };
    }

    private static int ResOf(Sent s) => s.Res == null ? -999 : BitConverter.ToInt32(s.Res, 8);
    private static uint NumOf(Sent s) => s.Res == null ? 9999 : BitConverter.ToUInt32(s.Res, 12);
    private static uint TotOf(Sent s) => s.Res == null ? 9999 : BitConverter.ToUInt32(s.Res, 16);

    private static long IdsQuery(IfaceObj o, params ulong[] ids)
    {
        var b = Buf(8 * Math.Max(ids.Length, 1));
        for (var i = 0; i < ids.Length; i++) Marshal.WriteInt64(b, i * 8, (long)ids[i]);
        return Call(o, "CreateQueryUGCDetailsRequest", (long)b, ids.Length);
    }

    /// <summary>The production path: SteamUGC.Server exactly as the hook starts it (no fake installed) against a loopback HTTP server.</summary>
    private static void UgcRealPath(string tmp)
    {
        Check(SteamUGC.Server != null, "SteamUGC.Server is set before any fake is installed (static initialization order)");
        var oldC = Srv.C; var oldTok = Srv.Token; var oldHas = Srv.HasSession; var oldSelf = Srv.SelfId;
        System.Net.HttpListener? lis = null; var port = 43000 + Environment.TickCount % 2000;
        for (var i = 0; i < 20 && lis == null; i++) { try { var l = new System.Net.HttpListener(); l.Prefixes.Add("http://127.0.0.1:" + (port + i) + "/"); l.Start(); lis = l; port += i; } catch { } }
        if (lis == null) { Check(false, "loopback listener could not start"); return; }
        var seen = new List<string>(); var stop = false;
        var th = new Thread(() =>
        {
            while (!stop)
            {
                System.Net.HttpListenerContext c; try { c = lis.GetContext(); } catch { return; }
                try
                {
                    var u = c.Request.RawUrl; lock (seen) seen.Add(c.Request.HttpMethod + " " + u);
                    if (u.StartsWith("/api/workshop/query")) { var b = Encoding.UTF8.GetBytes("{\"total\":1,\"nextCursor\":\"\",\"items\":[{\"publishedFileId\":855965029,\"title\":\"Real\",\"hosted\":true,\"tagList\":[\"Bot Script\"],\"votesUp\":4,\"votesDown\":0,\"subscriptions\":9,\"package\":{\"revision\":1}}]}"); c.Response.OutputStream.Write(b, 0, b.Length); }
                    else if (c.Request.HttpMethod == "POST") { c.Response.StatusCode = 400; var b = Encoding.UTF8.GetBytes("{\"success\":false,\"subscription\":null}"); c.Response.OutputStream.Write(b, 0, b.Length); }
                    else c.Response.StatusCode = 404;
                    c.Response.Close();
                }
                catch { }
            }
        }) { IsBackground = true };
        th.Start();
        try
        {
            Srv.C = new Cfg { AppId = 480, ReportedAppId = 480, AccountId = 1000, Language = "english", Server = "http://127.0.0.1:" + port };
            Srv.Token = "t"; Srv.HasSession = true; Srv.SelfId = 76561197960265728UL + 4242;
            var o = Obj("STEAMUGC_INTERFACE_VERSION021");
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "AddRequiredTag", h, (long)Str("Bot Script"));
            var s = Send(o, h); var det = Buf(9800); var st = Buf(16);
            Check(ResOf(s) == 1 && NumOf(s) == 1 && Call(o, "GetQueryUGCResult", h, 0, (long)det) == 1 && Ansi(det + 24) == "Real" && Marshal.ReadInt32(det, 9756) == 4 && Call(o, "GetQueryUGCStatistic", h, 0, 0, (long)st) == 1 && Marshal.ReadInt64(st) == 9, "real default server path: a query reaches the loopback server and its row is readable");
            Call(o, "ReleaseQueryUGCRequest", h);
            var hu = Call(o, "CreateQueryUserUGCRequest", 0, 6, 10, 4, 570, 570, 1); Send(o, hu); Call(o, "ReleaseQueryUGCRequest", hu);
            string all; lock (seen) all = string.Join("|", seen);
            Check(all.Contains("accountId=4242"), "a user query with account 0 uses the account of the session SteamID (" + all + ")");
            var c1 = (ulong)Call(o, "SubscribeItem", 99); SteamUGC.Drain(); var r = Result(c1, 1313, 16);
            Check(r != null && BitConverter.ToInt32(r, 0) == 9, "subscribe refused with a 4xx completes with eResult 9 (" + (r == null ? "none" : BitConverter.ToInt32(r, 0).ToString()) + ")");
        }
        finally { stop = true; try { lis.Stop(); } catch { } Srv.C = oldC; Srv.Token = oldTok; Srv.HasSession = oldHas; Srv.SelfId = oldSelf; }
    }

    private static void UgcQueries(string tmp)
    {
        var o = Obj("STEAMUGC_INTERFACE_VERSION021"); SteamUGC.MarkerTtlMs = 0;
        var fake = new FakeUgc(); SteamUGC.Server = fake.Handle;
        Drain(false);
        int pathsWith(string s) { lock (fake.Log) return fake.Log.Count(x => x.Contains(s)); }
        string lastPath() { lock (fake.Log) return fake.Log.LastOrDefault() ?? ""; }

        // ---- the dialog: observed call group, Send and an immediate Release in the same millisecond, for 0 / 1 / 3 / 50 results ----
        foreach (var count in new[] { 0, 1, 3, 50 })
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.Log.Clear(); fake.ForcedTotal = count == 50 ? 120 : -1; fake.NextCursor = count == 50 ? "cursor-2" : "";
            for (var i = 0; i < count; i++) fake.Add(Hosted((ulong)(1000 + i), "Bot " + i));
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1);
            Call(o, "SetRankedByTrendDays", h, 0); Call(o, "SetReturnLongDescription", h, 1); Call(o, "SetReturnKeyValueTags", h, 1); Call(o, "AddRequiredTag", h, (long)Str("Bot Script"));
            var live = SteamUGC.LiveQueries;
            var s = Send(o, h, release: true);
            Check(ResOf(s) == 1 && NumOf(s) == count && TotOf(s) == (count == 50 ? 120u : (uint)count) && BitConverter.ToUInt64(s.Res!, 0) == (ulong)h, "dialog " + count + ": 3401 completes after an immediate release with the counts (" + ResOf(s) + "," + NumOf(s) + "," + TotOf(s) + ")");
            Check(SteamUGC.LiveQueries == live - 1 && Call(o, "GetQueryUGCResult", h, 0, (long)Buf(9800)) == 0, "dialog " + count + ": released handle is gone, reading it is false, nothing leaks");
            Check(lastPath() == "GET api/workshop/query?kind=botscript&sort=10&page=1&pageSize=50&tags=Bot%20Script", "dialog " + count + ": request path " + lastPath());
            if (count == 50) Check(Encoding.UTF8.GetString(s.Res!, 21, 8) == "cursor-2" && s.Res![29] == 0 && s.Res[20] == 0, "dialog 50: nextCursor at +21, cachedData false");
            // the same query read in the callback (no release)
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "AddRequiredTag", h, (long)Str("Bot Script")); Call(o, "SetReturnLongDescription", h, 1);
            s = Send(o, h);
            var det = Buf(9784 + 16); var ok = true; var stat = Buf(16);
            for (uint i = 0; i < count; i++)
            {
                ok &= Call(o, "GetQueryUGCResult", h, i, (long)det) == 1 && Marshal.ReadInt64(det) == 1000 + i && Marshal.ReadInt32(det, 8) == 1 && Ansi(det + 24) == "Bot " + i && Ansi(det + 8187) == "Bot Script,Dota";
                ok &= Call(o, "GetQueryUGCStatistic", h, i, 0, (long)stat) == 1 && Marshal.ReadInt64(stat) == 7;
            }
            Check(ok, "dialog " + count + ": rows read in the callback (title, tags from TagList, stat 0)");
            Check(Call(o, "GetQueryUGCResult", h, (uint)count, (long)det) == 0, "dialog " + count + ": index past the end is false");
            Call(o, "ReleaseQueryUGCRequest", h);
        }

        // ---- every accessor against a hosted item, buffers, truncation, setters in the path ----
        fake.Items.Clear(); fake.Order.Clear(); fake.Log.Clear(); fake.ForcedTotal = -1; fake.NextCursor = "";
        fake.Add(Hosted(855965029, "Ranked Matchmaking AI")); fake.Subscribed.Add(855965029);
        {
            var h = Call(o, "CreateQueryAllUGCRequestPage", 12, 10, 570, 570, 2);
            Call(o, "SetSearchText", h, (long)Str("hello world&x=1")); Call(o, "SetMatchAnyTag", h, 1); Call(o, "AddExcludedTag", h, (long)Str("Old")); Call(o, "SetReturnTotalOnly", h, 0);
            Call(o, "SetTimeUpdatedDateRange", h, 100, 200); Call(o, "SetReturnKeyValueTags", h, 1); Call(o, "SetReturnLongDescription", h, 0);
            var s = Send(o, h);
            Check(lastPath() == "GET api/workshop/query?kind=botscript&sort=12&page=2&pageSize=50&tagsAny=1&exclude=Old&q=hello%20world%26x%3D1&updatedFrom=100&updatedTo=200", "setters reach the request: " + lastPath());
            Check(ResOf(s) == 1 && NumOf(s) == 0, "page 2 of one item is empty");
            Call(o, "ReleaseQueryUGCRequest", h);
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "SetReturnKeyValueTags", h, 1);
            s = Send(o, h);
            var big = Buf(300); var big2 = Buf(300);
            Check(Call(o, "GetQueryUGCNumTags", h, 0) == 2 && Call(o, "GetQueryUGCNumTags", h, 5) == 0, "NumTags");
            Check(Call(o, "GetQueryUGCTag", h, 0, 1, (long)big, 300) == 1 && Ansi(big) == "Dota" && Call(o, "GetQueryUGCTagDisplayName", h, 0, 0, (long)big, 300) == 1 && Ansi(big) == "Bot Script", "Tag / TagDisplayName");
            var small = Buf(8); Marshal.WriteByte(small, 8 - 1, 0x55); Marshal.WriteInt64(small, 0, -1);
            var sm = Buf(16, 0x77);
            Check(Call(o, "GetQueryUGCTag", h, 0, 0, (long)sm, 4) == 1 && Ansi(sm) == "Bot" && Marshal.ReadByte(sm, 3) == 0 && Untouched2(sm, 4, 16, 0x77), "Tag truncated to the buffer, NUL kept, nothing past it");
            Check(Call(o, "GetQueryUGCTag", h, 0, 0, 0, 4) == 0 && Call(o, "GetQueryUGCTag", h, 0, 0, (long)sm, 0) == 0 && Call(o, "GetQueryUGCTag", h, 0, 9, (long)sm, 4) == 0, "Tag null buffer / zero size / bad index");
            Check(Call(o, "GetQueryUGCPreviewURL", h, 0, (long)big, 300) == 1 && Ansi(big) == Srv.C.Server.TrimEnd('/') + "/workshop/preview/855965029/1", "PreviewURL is made absolute from the server address (" + Ansi(big) + ")");
            Check(Call(o, "GetQueryUGCMetadata", h, 0, (long)big, 300) == 1 && Ansi(big) == "meta" && Call(o, "GetQueryUGCChildren", h, 0, (long)big, 4) == 0, "Metadata, Children 0");
            Check(Call(o, "GetQueryUGCNumKeyValueTags", h, 0) == 2 && Call(o, "GetQueryUGCKeyValueTag", h, 0, 1, (long)big, 300, (long)big2, 300) == 1 && Ansi(big) == "ver" && Ansi(big2) == "2"
                && Call(o, "GetQueryFirstUGCKeyValueTag", h, 0, (long)Str("lang"), (long)big, 300) == 1 && Ansi(big) == "es" && Call(o, "GetQueryFirstUGCKeyValueTag", h, 0, (long)Str("zz"), (long)big, 300) == 0
                && Call(o, "GetQueryUGCKeyValueTag", h, 0, 2, (long)big, 300, (long)big2, 300) == 0, "key/value tags");
            var pt = Buf(8);
            Check(Call(o, "GetQueryUGCNumAdditionalPreviews", h, 0) == 1 && Call(o, "GetQueryUGCAdditionalPreview", h, 0, 0, (long)big, 300, (long)big2, 300, (long)pt) == 1 && Ansi(big).EndsWith("/workshop/preview/855965029/1") && Marshal.ReadInt32(pt) == 0 && Untouched2(pt, 4, 8, 0xFF)
                && Call(o, "GetQueryUGCAdditionalPreview", h, 0, 1, (long)big, 300, (long)big2, 300, (long)pt) == 0, "additional previews");
            var det = Buf(9784 + 16);
            Call(o, "GetQueryUGCResult", h, 0, (long)det);
            Check(Marshal.ReadInt32(det, 9756) == 11 && Marshal.ReadInt32(det, 9760) == 2 && BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(det, 9764)), 0) == 0.5f && Marshal.ReadInt64(det, 9776) == 5000, "votes/score come from the DTO snapshot (votesUp, votesDown, score)");
            {   // the whole details struct of a hosted row, byte by byte (offsets of the SDK header, written here independently of the writer)
                var exp = new byte[9784]; void P(int at, byte[] x) => Array.Copy(x, 0, exp, at, x.Length);
                P(0, BitConverter.GetBytes(855965029UL)); P(8, BitConverter.GetBytes(1)); P(16, BitConverter.GetBytes(480)); P(20, BitConverter.GetBytes(480));
                P(24, Encoding.UTF8.GetBytes(Ansi(det + 24))); P(153, Encoding.UTF8.GetBytes("desc")); P(8160, BitConverter.GetBytes(76561198000000000UL)); P(8168, BitConverter.GetBytes(100)); P(8172, BitConverter.GetBytes(200));
                exp[8185] = 1; P(8187, Encoding.UTF8.GetBytes("Bot Script,Dota")); P(9232, Encoding.UTF8.GetBytes("f.bin")); P(9492, BitConverter.GetBytes(1000)); P(9496, BitConverter.GetBytes(4096));
                P(9500, Encoding.UTF8.GetBytes(Srv.C.Server.TrimEnd('/') + "/workshop/preview/855965029/1")); P(9756, BitConverter.GetBytes(11)); P(9760, BitConverter.GetBytes(2)); P(9764, BitConverter.GetBytes(0.5f)); P(9776, BitConverter.GetBytes(5000L));
                var hf = SteamUGC.UgcHandle(855965029UL, 1, 1); var hp = SteamUGC.UgcHandle(855965029UL, 1, 2);
                P(9216, BitConverter.GetBytes(hf)); P(9224, BitConverter.GetBytes(hp));
                var got = new byte[9784]; Marshal.Copy(det, got, 0, 9784);
                var diff = Enumerable.Range(0, 9784).Where(i => got[i] != exp[i]).Take(6).ToList();
                Check(diff.Count == 0 && hf != 0 && hp != 0 && hf != hp && hf != ulong.MaxValue && hf == SteamUGC.UgcHandle(855965029UL, 1, 1) && hf != SteamUGC.UgcHandle(855965029UL, 2, 1) && Untouched(det, 9784, 9800),
                    "hosted row: the whole SteamUGCDetails_t matches byte by byte (acceptedForUse, hFile/hPreviewFile stable nonzero, preview size, no trailing write)" + (diff.Count == 0 ? "" : " (first diffs at " + string.Join(",", diff) + ")"));
                var nv = 0; var vbad = new List<string>();
                foreach (var name in SpecStore.Names().Where(x => System.Text.RegularExpressions.Regex.IsMatch(x, @"^STEAMUGC_INTERFACE_VERSION\d+$")))
                {
                    var ov = Obj(name); if (!ov.Slots.Any(sl => sl != null && sl.Row.Name == "GetQueryUGCResult")) continue;
                    var d2 = Buf(9784 + 16); var e2 = SteamUGC.DetailsEnd(name, false);
                    Call(ov, "GetQueryUGCResult", h, 0, (long)d2); var g2 = new byte[9784]; Marshal.Copy(d2, g2, 0, 9784); nv++;
                    if (!(Enumerable.Range(0, e2).All(i => g2[i] == exp[i]) && Untouched(d2, e2, 9784 + 16))) vbad.Add(name + "/" + e2);
                }
                Check(nv >= 3 && vbad.Count == 0, "every interface version with GetQueryUGCResult (" + nv + "): the same bytes up to its prefix, nothing written past it" + (vbad.Count == 0 ? "" : " (bad: " + string.Join(",", vbad) + ")"));
            }
            var st = Buf(16);
            var v = new List<long>(); foreach (var k in new[] { 0, 1, 3, 4, 6, 2, 7, 12 }) { Marshal.WriteInt64(st, 0, -1); v.Add(Call(o, "GetQueryUGCStatistic", h, 0, k, (long)st) == 1 ? Marshal.ReadInt64(st) : -9); }
            Check(string.Join(",", v) == "7,5,7,5,99,0,0,0" && Call(o, "GetQueryUGCStatistic", h, 0, 13, (long)st) == 0 && Call(o, "GetQueryUGCStatistic", h, 1, 0, (long)st) == 0 && Call(o, "GetQueryUGCStatistic", h, 0, 0, 0) == 0, "stats: subscriptions, favorited, views, others 0 (" + string.Join(",", v) + "), 13 / bad index / null false");
            Call(o, "ReleaseQueryUGCRequest", h);
            // SetReturnLongDescription(false) gives the short description
            fake.Items[855965029]["Description"] = new string('d', 1000);
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Send(o, h);
            Call(o, "GetQueryUGCResult", h, 0, (long)det);
            Check(Ansi(det + 153).Length == 255, "short description (255) without SetReturnLongDescription");
            Call(o, "ReleaseQueryUGCRequest", h);
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "SetReturnLongDescription", h, 1); Send(o, h);
            Call(o, "GetQueryUGCResult", h, 0, (long)det);
            Check(Ansi(det + 153).Length == 1000, "long description with SetReturnLongDescription");
            Call(o, "ReleaseQueryUGCRequest", h);
            fake.Items[855965029]["Description"] = "desc";
        }

        // an older server DTO without votes/counters: 0
        fake.Items.Clear(); fake.Order.Clear();
        { var d = Hosted(500, "old"); foreach (var k in new[] { "votesUp", "votesDown", "score", "subscriptions", "favorited", "views" }) d.Remove(k); d["Subscribers"] = 3; fake.Add(d); }
        {
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Send(o, h);
            var det = Buf(9800); var st = Buf(16); Call(o, "GetQueryUGCResult", h, 0, (long)det);
            Check(Marshal.ReadInt32(det, 9756) == 0 && Marshal.ReadInt32(det, 9760) == 0 && Marshal.ReadInt32(det, 9764) == 0, "DTO without vote fields: votes 0");
            Check(Call(o, "GetQueryUGCStatistic", h, 0, 0, (long)st) == 1 && Marshal.ReadInt64(st) == 3 && Call(o, "GetQueryUGCStatistic", h, 0, 1, (long)st) == 1 && Marshal.ReadInt64(st) == 0 && Call(o, "GetQueryUGCStatistic", h, 0, 6, (long)st) == 1 && Marshal.ReadInt64(st) == 0, "DTO without counters: legacy Subscribers for stat 0, 0 for the rest");
            Call(o, "ReleaseQueryUGCRequest", h);
        }

        // ---- the lobby: three user queries (6/4, 5/3, 0/3) then the second round (6/2), then three by-id queries read right after the callback and never released ----
        fake.Items.Clear(); fake.Order.Clear(); fake.Subscribed.Clear(); fake.Published.Clear(); fake.Log.Clear();
        fake.Add(Hosted(855965029, "Ranked")); fake.Add(Mk(777, "mine", 1, 0, 0)); fake.Subscribed.AddRange(new ulong[] { 855965029, 777 }); fake.Published.Add(777);
        {
            var hs = new[] { Call(o, "CreateQueryUserUGCRequest", 9931, 6, 10, 4, 570, 570, 1), Call(o, "CreateQueryUserUGCRequest", 9931, 5, 10, 3, 570, 570, 1), Call(o, "CreateQueryUserUGCRequest", 9931, 0, 10, 3, 570, 570, 1) };
            foreach (var h in hs) { Call(o, "SetReturnLongDescription", h, 1); Call(o, "SetReturnKeyValueTags", h, 1); }
            var calls = hs.Select(h => (ulong)Call(o, "SendQueryUGCRequest", h)).ToArray();
            SteamUGC.Drain();
            var rs = calls.Select(c => Result(c, 3401, 280)).ToArray();
            Check(rs.All(r => r != null) && BitConverter.ToUInt32(rs[0]!, 12) == 2 && BitConverter.ToUInt32(rs[1]!, 12) == 0 && BitConverter.ToUInt32(rs[2]!, 12) == 1, "lobby: subscribed 2, favorited 0 (server answer), published 1");
            var det = Buf(9800);
            Check(Call(o, "GetQueryUGCResult", hs[2], 0, (long)det) == 1 && Marshal.ReadInt64(det) == 777 && Call(o, "GetQueryUGCResult", hs[0], 0, (long)det) == 1 && Marshal.ReadInt64(det) == 855965029, "lobby: Published returns only the own item, Subscribed the subscriptions");
            List<string> log; lock (fake.Log) log = fake.Log.ToList();
            Check(log.Contains("GET api/workshop/query?list=subscribed&userSort=4&accountId=9931&page=1&pageSize=50") && log.Contains("GET api/workshop/query?list=favorited&userSort=3&accountId=9931&page=1&pageSize=50") && log.Contains("GET api/workshop/query?list=published&userSort=3&accountId=9931&page=1&pageSize=50"), "lobby: request paths");
            foreach (var h in hs) Call(o, "ReleaseQueryUGCRequest", h);
            var h2 = Call(o, "CreateQueryUserUGCRequest", 9931, 6, 10, 2, 570, 570, 1); Call(o, "SendQueryUGCRequest", h2); Call(o, "ReleaseQueryUGCRequest", h2); SteamUGC.Drain();
            Check(pathsWith("userSort=2") == 1, "lobby round 2: sort 2 sent, released at once is harmless");
            var other = Call(o, "CreateQueryUserUGCRequest", 0, 7, 10, 3, 570, 570, 1); var cnt = pathsWith("list=");
            var so = Send(o, other);
            Check(ResOf(so) == 1 && NumOf(so) == 0 && pathsWith("list=") == cnt, "other list types: empty without a server call");
            var odd = Call(o, "CreateQueryUserUGCRequest", 0, 6, 3, 4, 570, 570, 1); var sm = Send(o, odd);
            Check(ResOf(sm) == 1 && NumOf(sm) == 0 && pathsWith("list=") == cnt, "non-item matching type: empty without a server call");
            // by id, three queries, read 'right after Send', never released
            var before = SteamUGC.LiveQueries; var okAll = true;
            foreach (var id in new ulong[] { 855965029, 837040016, 1627071163 })
            {
                var h = IdsQuery(o, id); Call(o, "SetReturnLongDescription", h, 1); Call(o, "SetReturnKeyValueTags", h, 1);
                var s = Send(o, h); var d = Buf(9800); var st = Buf(16);
                var found = id == 855965029;
                okAll &= ResOf(s) == 1 && NumOf(s) == 1 && Call(o, "GetQueryUGCResult", h, 0, (long)d) == 1 && Marshal.ReadInt64(d) == (long)id && Marshal.ReadInt32(d, 8) == (found ? 1 : 9) && Call(o, "GetQueryUGCStatistic", h, 0, 0, (long)st) == (found ? 1 : 0);
            }
            Check(okAll && SteamUGC.LiveQueries == before + 3, "by-id: found id is delivered, unknown ids read as eResult 9 with statistic false; unreleased handles stay live");
        }

        // ---- by-id chunking ----
        {
            fake.Log.Clear();
            var ids = Enumerable.Range(0, 120).Select(i => (ulong)(5000 + i)).ToArray();
            var h = IdsQuery(o, ids); var s = Send(o, h);
            Check(NumOf(s) == 120 && TotOf(s) == 120 && pathsWith("ids=") == 3, "120 ids go as 3 requests of at most 50, rows keep the asked order (" + pathsWith("ids=") + ")");
            Call(o, "ReleaseQueryUGCRequest", h);
        }

        // ---- failures: server down, timeout, malformed, deadline ----
        {
            var cases = new List<(string, Func<string, object?>, int)>
            {
                ("server down (null)", p => null, 3),
                ("exception", p => throw new InvalidOperationException("boom"), 2),
                ("timeout exception", p => throw new TimeoutException(), 16),
                ("not an object", p => "just a string", 2),
                ("array root", p => new object[] { 1, 2 }, 2),
                ("no items", p => new Dictionary<string, object> { ["total"] = 5 }, 2),
                ("items is a string", p => new Dictionary<string, object> { ["items"] = "x" }, 2),
                ("items is an object", p => new Dictionary<string, object> { ["items"] = new Dictionary<string, object>() }, 2),
            };
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(1, "x"));
            foreach (var (name, f, res) in cases)
            {
                // the canned answer replaces the whole reply, so go through Server directly
                var saved = SteamUGC.Server;
                SteamUGC.Server = (m, p, b) => { var r = f(p); return r; };
                var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var s = Send(o, h);
                SteamUGC.Server = saved;
                Check(ResOf(s) == res && NumOf(s) == 0 && TotOf(s) == 0 && Call(o, "GetQueryUGCResult", h, 0, (long)Buf(9800)) == 0, "failure " + name + " -> eResult " + ResOf(s) + " (want " + res + "), no rows");
                Call(o, "ReleaseQueryUGCRequest", h);
            }
            // a hostile row among good ones is skipped, the rest is kept
            var hostile = new Dictionary<string, object> { ["total"] = 3, ["items"] = new object[] { 5, "x", null!, new Dictionary<string, object> { ["PublishedFileId"] = "abc" }, Hosted(42, "ok"), new Dictionary<string, object> { ["PublishedFileId"] = 0 } } };
            var sv = SteamUGC.Server; SteamUGC.Server = (m, p, b) => hostile;
            var hh = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var sh = Send(o, hh); SteamUGC.Server = sv;
            Check(ResOf(sh) == 1 && NumOf(sh) == 1 && TotOf(sh) == 3, "hostile rows skipped, valid one kept");
            // total smaller than returned is raised; total huge saturates; more than 50 rows capped
            var many = new Dictionary<string, object> { ["total"] = 2, ["items"] = Enumerable.Range(1, 80).Select(i => (object)Hosted((ulong)(9000 + i), "m" + i)).ToArray() };
            SteamUGC.Server = (m, p, b) => many; hh = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); sh = Send(o, hh);
            Check(NumOf(sh) == 50 && TotOf(sh) == 50, "more than a page of rows is cut to 50 and total never below returned");
            var huge = new Dictionary<string, object> { ["total"] = 99999999999UL, ["items"] = new object[0] };
            SteamUGC.Server = (m, p, b) => huge; hh = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); sh = Send(o, hh);
            Check(ResOf(sh) == 1 && TotOf(sh) == uint.MaxValue, "total beyond uint saturates");
            SteamUGC.Server = sv;
            // a server that never answers: the deadline completes the call with Timeout, the late answer is ignored, other queries are not blocked
            SteamUGC.QueryDeadlineMs = 300;
            SteamUGC.Server = (m, p, b) => { Thread.Sleep(2500); return fake.Handle(m, p, b); };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            hh = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var sc = (ulong)Call(o, "SendQueryUGCRequest", hh);
            var deadline = Environment.TickCount; byte[]? tr = null;
            while (tr == null && Environment.TickCount - deadline < 2000) { tr = Result(sc, 3401, 280); if (tr == null) Thread.Sleep(10); }
            Check(tr != null && BitConverter.ToInt32(tr, 8) == 16 && sw.ElapsedMilliseconds < 1500, "no answer: Timeout (16) at the deadline (" + sw.ElapsedMilliseconds + " ms)");
            Thread.Sleep(2500); SteamUGC.Drain();
            Check(Call(o, "GetQueryUGCResult", hh, 0, (long)Buf(9800)) == 0, "the late answer does not appear in the handle");
            SteamUGC.QueryDeadlineMs = 12000; SteamUGC.Server = sv;
            Call(o, "ReleaseQueryUGCRequest", hh);
        }

        // ---- huge and hostile strings ----
        {
            fake.Items.Clear(); fake.Order.Clear();
            var d = Hosted(77, new string('\u00e9', 5000) + "\ud800x\u0000y");
            d["Description"] = new string('\u20ac', 300000); d["Tags"] = new string('t', 100000); d["FileName"] = new string('f', 100000); d["PreviewUrl"] = "http://" + new string('u', 100000); d["Metadata"] = new string('m', 100000);
            d["TagList"] = Enumerable.Range(0, 1000).Select(i => (object)("tag" + i + new string('x', 400))).ToArray();
            d["KeyValueTags"] = Enumerable.Range(0, 1000).Select(i => (object)new Dictionary<string, object> { ["k"] = new string('k', 2000), ["v"] = new string('v', 100000) }).ToArray();
            d["Previews"] = Enumerable.Range(0, 1000).Select(i => (object)("http://p/" + i)).ToArray();
            d["TimeCreated"] = 99999999999999UL; d["TimeUpdated"] = -5; d["FileSize"] = long.MaxValue; d["TotalFilesSize"] = -1; d["Visibility"] = 77; d["FileType"] = -3; d["votesUp"] = 1e30; d["views"] = "x"; d["subscriptions"] = ulong.MaxValue;
            d["OwnerSteamId"] = "not a number"; d["Package"] = new object[0];
            fake.Add(d);
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "SetReturnLongDescription", h, 1); Call(o, "SetReturnKeyValueTags", h, 1);
            var s = Send(o, h);
            var det = Buf(9784 + 64); var ok = Call(o, "GetQueryUGCResult", h, 0, (long)det) == 1;
            Check(ok && Untouched(det, 9784, 9784 + 64) && Marshal.ReadByte(det, 24 + 128) == 0 && Marshal.ReadByte(det, 153 + 7999) == 0 && Marshal.ReadByte(det, 8187 + 1024) == 0 && Marshal.ReadByte(det, 9232 + 259) == 0 && Marshal.ReadByte(det, 9500 + 255) == 0 && Marshal.ReadByte(det, 8186) == 1, "huge fields: every fixed buffer ends with NUL, nothing past the struct, tags truncated flag");
            var title = new byte[129]; Marshal.Copy(det + 24, title, 0, 129);
            var tl = Array.IndexOf(title, (byte)0); var text = Encoding.UTF8.GetString(title, 0, tl);
            Check(tl == 128 && !text.Contains("\ufffd"), "title cut on a character boundary (" + tl + ")");
            Check(Marshal.ReadInt32(det, 8180) == 0 && Marshal.ReadInt32(det, 12) == 0 && Marshal.ReadInt32(det, 9492) == int.MaxValue && Marshal.ReadInt64(det, 8160) == 0, "out-of-range numbers are clamped / zero (no exception)");
            var big = Buf(64, 0x77);
            Check(Call(o, "GetQueryUGCNumTags", h, 0) == 32 && Call(o, "GetQueryUGCNumKeyValueTags", h, 0) == 16 && Call(o, "GetQueryUGCNumAdditionalPreviews", h, 0) == 8, "counts are capped (32 tags, 16 KV, 8 previews)");
            Check(Call(o, "GetQueryUGCKeyValueTag", h, 0, 15, (long)big, 8, (long)big + 32, 8) == 1 && Marshal.ReadByte(big, 7) == 0 && Marshal.ReadByte(big, 39) == 0 && Untouched2(big, 8, 32, 0x77) && Untouched2(big + 32, 8, 32, 0x77), "KV into tiny buffers");
            var st = Buf(16);
            Check(Call(o, "GetQueryUGCStatistic", h, 0, 0, (long)st) == 1 && Marshal.ReadInt64(st) == -1 && Call(o, "GetQueryUGCStatistic", h, 0, 6, (long)st) == 1 && Marshal.ReadInt64(st) == 0, "stat from a huge/garbage counter does not throw");
            Call(o, "ReleaseQueryUGCRequest", h);
            // hostile search text and tags never break the request (escaped), a comma tag matches nothing without a server call
            fake.Log.Clear();
            h = Call(o, "CreateQueryAllUGCRequestPage", 11, 10, 570, 570, 1);
            Call(o, "SetSearchText", h, (long)Str("a&b=c#d%00\r\nX-Evil: 1 \u00e9")); s = Send(o, h);
            var lp = lastPath();
            Check(ResOf(s) == 1 && !lp.Contains("\r") && !lp.Contains("\n") && !lp.Substring(4).Contains(" ") && lp.Split('&').All(p => p.Contains('=') || p.StartsWith("GET")), "hostile search text is escaped (" + lp + ")");
            Call(o, "ReleaseQueryUGCRequest", h);
            fake.Log.Clear();
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "AddRequiredTag", h, (long)Str("a,b")); s = Send(o, h);
            Check(ResOf(s) == 1 && NumOf(s) == 0 && fake.Log.Count == 0, "a tag with a comma matches nothing, no request");
            Call(o, "ReleaseQueryUGCRequest", h);
            // cursor query: '*' = first page, anything else is passed on
            fake.Log.Clear();
            h = Call(o, "CreateQueryAllUGCRequestCursor", 10, 10, 570, 570, (long)Str("*")); Send(o, h); var l1 = lastPath(); Call(o, "ReleaseQueryUGCRequest", h);
            h = Call(o, "CreateQueryAllUGCRequestCursor", 10, 10, 570, 570, (long)Str("AbC=/+")); Send(o, h); var l2 = lastPath(); Call(o, "ReleaseQueryUGCRequest", h);
            Check(l1 == "GET api/workshop/query?kind=botscript&sort=10&page=1&pageSize=50" && l2 == "GET api/workshop/query?kind=botscript&sort=10&cursor=AbC%3D%2F%2B&pageSize=50", "cursor query: " + l1 + " | " + l2);
        }

        UgcQueryHardening(tmp, o, fake);

        // ---- GetQueryUGCStatistic width per spec with a canary after the buffer ----
        {
            fake.Items.Clear(); fake.Order.Clear(); var d = Hosted(31, "w"); d["subscriptions"] = 5000000000UL; fake.Add(d);
            var w4 = new List<string>(); var w8 = new List<string>();
            foreach (var name in SpecStore.Names().Where(x => System.Text.RegularExpressions.Regex.IsMatch(x, @"^STEAMUGC_INTERFACE_VERSION\d+$")))
            {
                var u = Obj(name);
                if (!u.Slots.Any(sl => sl != null && sl.Row.Name == "GetQueryUGCStatistic")) continue;
                var row = u.Slots.First(sl => sl != null && sl.Row.Name == "GetQueryUGCStatistic").Row;
                var narrow = row.ParamTypes[3].Replace(" ", "") == "uint32*";
                var mk = u.Slots.Any(sl => sl != null && sl.Row.Name == "CreateQueryUGCDetailsRequest");
                if (!mk) continue;
                var h = IdsQuery(u, 31); Send(u, h);
                var b = Buf(16);
                var r = Call(u, "GetQueryUGCStatistic", h, 0, 0, (long)b);
                var want = narrow ? 0xFFFFFFFFL : 5000000000L;
                var good = r == 1 && (narrow ? (uint)Marshal.ReadInt32(b) == 0xFFFFFFFFu && Untouched(b, 4, 16) : Marshal.ReadInt64(b) == want && Untouched(b, 8, 16));
                Check(good, name + " statistic width " + (narrow ? 4 : 8) + " with canary");
                (narrow ? w4 : w8).Add(name.Substring(name.Length - 3));
                Call(u, "ReleaseQueryUGCRequest", h);
            }
            Check(string.Join(",", w4) == "005,006,007,008" && w8.Count > 0 && w8.First() == "009" && w8.Last() == "021", "narrow = 005..008, wide = 009..021 (" + string.Join(",", w4) + " | " + string.Join(",", w8) + ")");
        }

        // ---- handle cap ----
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(1, "c"));
            var first = IdsQuery(o, 1); Send(o, first);
            long last = 0;
            for (var i = 0; i < 300; i++) { last = IdsQuery(o, 1); Call(o, "SendQueryUGCRequest", last); if (i % 40 == 39) SteamUGC.Drain(); }   // batches below the worker queue size: a full queue would complete the newest query with a failure
            SteamUGC.Drain();
            Check(SteamUGC.LiveQueries <= 256, "live handles capped at 256 (" + SteamUGC.LiveQueries + ")");
            Check(Call(o, "GetQueryUGCResult", first, 0, (long)Buf(9800)) == 0 && Call(o, "SendQueryUGCRequest", first) == 0, "the oldest handle was evicted");
            Check(Call(o, "GetQueryUGCResult", last, 0, (long)Buf(9800)) == 1, "the newest handle is readable");
            Drain(false);
        }

        // ---- hosted items: installed only with the marker; a real Steam folder of the same id never counts ----
        {
            var game = Path.Combine(tmp, "game2"); var real = Path.Combine(game, "workshop", "content", "480", "855965029"); Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real, "hero_selection.lua"), "-- real steam copy");
            SteamApps.GameDir = game;
            var root = Path.Combine(tmp, "wsroot");
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(855965029, "Ranked", 3)); fake.Add(Mk(111, "plain"));
            Directory.CreateDirectory(Path.Combine(game, "workshop", "content", "480", "111"));
            string Sub(ulong id, Dictionary<string, object> it) => "{\"PublishedFileId\":" + id + ",\"SubscribedAtUtc\":\"2024-01-01T00:00:00Z\",\"DisabledLocally\":false,\"Item\":" + J.Dump(it) + "}";
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub(855965029, fake.Items[855965029]) + "," + Sub(111, fake.Items[111]) + "]}"));
            var size = Buf(16); var folder = Buf(520);
            SteamUGC.WorkshopRoot = null;
            Check(Call(o, "GetItemState", 855965029) == 9 && Call(o, "GetItemInstallInfo", 855965029, (long)size, (long)folder, 512, 0) == 0, "hosted id with a real Steam folder and no marker: state 1|8, not installed, no path");
            Check(Call(o, "GetItemState", 111) == 5 && Call(o, "GetItemInstallInfo", 111, (long)size, (long)folder, 512, 0) == 1, "a non-hosted id keeps the old folder probe");
            SteamUGC.WorkshopRoot = root;
            Check(Call(o, "GetItemState", 855965029) == 9, "WorkshopRoot set but no marker: still not installed");
            Directory.CreateDirectory(Path.Combine(root, "_skynet-state")); Directory.CreateDirectory(Path.Combine(root, "Content", "480", "855965029"));
            File.WriteAllText(Path.Combine(root, "_skynet-state", "855965029.json"), "{\"revision\":3,\"sha256\":\"ab\",\"installedAt\":1700000000,\"size\":1234,\"source\":\"skynet\",\"folder\":\"C:\\\\evil\"}");
            Marshal.WriteInt64(size, 0, -1);
            Check(Call(o, "GetItemState", 855965029) == 5 && Call(o, "GetItemInstallInfo", 855965029, (long)size, (long)folder, 512, 0) == 1 && Ansi(folder) == Path.Combine(root, "Content", "480", "855965029") && Marshal.ReadInt64(size) == 1234, "marker + derived folder: installed (the folder text in the marker is ignored)");
            File.WriteAllText(Path.Combine(root, "_skynet-state", "855965029.json"), "{\"revision\":2,\"source\":\"skynet\"}");
            Check(Call(o, "GetItemState", 855965029) == 13, "older marker revision: installed + NeedsUpdate");
            File.WriteAllText(Path.Combine(root, "_skynet-state", "855965029.json"), "{\"revision\":3,\"source\":\"other\"}");
            Check(Call(o, "GetItemState", 855965029) == 9, "marker of another source is not ours");
            File.WriteAllText(Path.Combine(root, "_skynet-state", "855965029.json"), "not json");
            Check(Call(o, "GetItemState", 855965029) == 9, "garbage marker is not installed");
            SteamUGC.WorkshopRoot = null;

            // hosted id known only from a query (snapshot without Package): still marker-only
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub(855965029, Mk(855965029, "no package")) + "]}"));
            var qh = IdsQuery(o, 855965029); Send(o, qh);
            Check(Call(o, "GetItemState", 855965029) == 9, "an id the server reported as hosted stays marker-only even if the snapshot lacks Package");

            // Subscribe of a hosted id: GET first, no local file read, no PUT
            var item = Path.Combine(game, "workshop", "content", "480", "42"); Directory.CreateDirectory(item);
            File.WriteAllText(Path.Combine(item, "workshop-item.json"), "{\"Title\":\"local\"}");
            fake.Add(Hosted(42, "hosted 42")); fake.Log.Clear();
            var c = (ulong)Call(o, "SubscribeItem", 42); SteamUGC.Drain(); var r = Result(c, 1313, 16);
            List<string> log; lock (fake.Log) log = fake.Log.ToList();
            Check(r != null && BitConverter.ToInt32(r, 0) == 1 && log.Count >= 2 && log[0] == "GET api/workshop/items/42" && log.Contains("POST api/workshop/items/42/subscribe") && !log.Any(x => x.StartsWith("PUT")), "Subscribe of a hosted id: GET first, no PUT (" + string.Join(" | ", log) + ")");
            Check(!Drain(false).Any(p => p.Id == 3405), "hosted subscribe without marker posts no ItemInstalled_t");
            // a non-hosted id with a local item file still registers it with PUT
            fake.Add(Mk(43, "plain 43")); var item2 = Path.Combine(game, "workshop", "content", "480", "43"); Directory.CreateDirectory(item2);
            File.WriteAllText(Path.Combine(item2, "workshop-item.json"), "{\"Title\":\"local\"}"); fake.Log.Clear();
            c = (ulong)Call(o, "SubscribeItem", 43); SteamUGC.Drain();
            lock (fake.Log) log = fake.Log.ToList();
            Check(log.Any(x => x == "PUT api/workshop/items/43"), "a non-hosted id keeps the register-then-subscribe flow");
        }

        SteamUGC.Server = (m, p, b) => null;
        SteamApps.GameDir = "";
    }

    /// <summary>The trace of the new query calls (runs after the trace-off checks: it turns the trace on).</summary>
    private static void UgcQueryTrace(string tmp)
    {
        var fake = new FakeUgc(); SteamUGC.Server = fake.Handle; Drain(false);
        string lastPath() { lock (fake.Log) return fake.Log.LastOrDefault() ?? ""; }
        {
            var file = Path.Combine(tmp, "trace2", "ugc-trace.log");
            UgcTrace.Start(file);
            var tu = Obj("STEAMUGC_INTERFACE_VERSION021");
            var h = Call(tu, "CreateQueryAllUGCRequestCursor", 10, 10, 570, 570, (long)Str("secret_cursor_" + new string('Z', 90) + "_access_token=ABC"));
            Call(tu, "SetSearchText", h, (long)Str("x token=SECRETSEARCH " + new string('q', 600)));
            var st = Buf(16); Call(tu, "GetQueryUGCStatistic", h, 0, 0, (long)st);
            Send(tu, h);
            UgcTrace.Flush(3000); UgcTrace.Stop();
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            Check(text.Contains("CreateQueryAllUGCRequestCursor") && text.Contains("GetQueryUGCStatistic") && !text.Contains("SECRETSEARCH") && !text.Contains("access_token=ABC") && text.Split('\n').All(l => l.Length < 700), "trace of the new query calls: present, secrets redacted, lines capped");
        }

        {   // the row diagnostics: what GetQueryUGCResult wrote and what PreviewURL returned, no game memory read, redacted
            var file = Path.Combine(tmp, "trace3", "ugc-trace.log");
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(855965029, "Ranked"));
            UgcTrace.Start(file);
            var tu = Obj("STEAMUGC_INTERFACE_VERSION021");
            var h = Call(tu, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Send(tu, h);
            var det = Buf(9800); var url = Buf(300);
            Call(tu, "GetQueryUGCResult", h, 0, (long)det); Call(tu, "GetQueryUGCPreviewURL", h, 0, (long)url, 260);
            UgcTrace.Flush(3000); UgcTrace.Stop();
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            Check(text.Contains("details index=0") && text.Contains("eResult=1") && text.Contains("acceptedForUse=True") && text.Contains("hFile=True") && text.Contains("hPreview=True") && text.Contains("tags=Bot Script/Dota ") && text.Contains("note PreviewURL index=0 len=")
                && !text.Contains("76561198000000000") && text.Split((char)10).All(l => l.Length < 700), "trace: the written row flags and the preview URL length are logged (no ids, no text beyond the tags)");
        }

        SteamUGC.Server = (m, p, b) => null;
    }

    /// <summary>Server answers by status, response cap, 429, deadline between chunks, concurrency, memory budget, gated release, cursor NUL, score from votes, parameter limits.</summary>
    private static void UgcQueryHardening(string tmp, IfaceObj o, FakeUgc fake)
    {
        string lastPath() { lock (fake.Log) return fake.Log.LastOrDefault() ?? ""; }
        var saved = SteamUGC.Server;

        // the real default seam against a loopback HTTP server: statuses, Retry-After, answer cap, no query text in the failure log
        var oldC = Srv.C; var oldTok = Srv.Token; var oldHas = Srv.HasSession;
        var port = 41000 + Environment.TickCount % 2000; System.Net.HttpListener? lis = null;
        for (var i = 0; i < 20 && lis == null; i++)
        {
            try { var l = new System.Net.HttpListener(); l.Prefixes.Add("http://127.0.0.1:" + (port + i) + "/"); l.Start(); lis = l; port += i; } catch { }
        }
        if (lis == null) Check(false, "loopback listener could not start");
        else
        {
            var cfg = new Cfg { AppId = 480, ReportedAppId = 480, AccountId = 1000, Language = "english", Server = "http://127.0.0.1:" + port };
            Srv.C = cfg; Srv.Token = "t"; Srv.HasSession = true;
            var stop = false; var seen = new List<string>();
            var th = new Thread(() =>
            {
                while (!stop)
                {
                    System.Net.HttpListenerContext c; try { c = lis.GetContext(); } catch { return; }
                    try
                    {
                        var u = c.Request.RawUrl; lock (seen) seen.Add(u);
                        if (u.Contains("mode=ok")) { var b = Encoding.UTF8.GetBytes("{\"total\":0,\"items\":[]}"); c.Response.OutputStream.Write(b, 0, b.Length); }
                        else if (u.Contains("mode=big")) { var chunk = Encoding.UTF8.GetBytes(new string('a', 1 << 20)); for (var i = 0; i < 12; i++) c.Response.OutputStream.Write(chunk, 0, chunk.Length); }
                        else if (u.Contains("mode=400")) c.Response.StatusCode = 400;
                        else if (u.Contains("mode=429")) { c.Response.StatusCode = 429; c.Response.Headers["Retry-After"] = "2"; }
                        else if (u.Contains("mode=500")) c.Response.StatusCode = 500;
                        c.Response.Close();
                    }
                    catch { }
                }
            }) { IsBackground = true };
            th.Start();
            var d = SteamUGC.DefaultServer;
            SteamUGC.LastStatus = 0; var okr = d("GET", "api/workshop/query?mode=ok", null);
            Check(okr != null && SteamUGC.LastStatus == 200, "default seam: 200 parsed");
            var r2 = d("GET", "api/workshop/query?mode=big&q=SECRETSEARCH", null);
            Check(r2 == null && SteamUGC.LastStatus == 413, "default seam: an answer over the cap is dropped (" + SteamUGC.LastStatus + ")");
            r2 = d("GET", "api/workshop/query?mode=400", null); Check(r2 == null && SteamUGC.LastStatus == 400, "default seam: 400 kept as a status");
            r2 = d("GET", "api/workshop/query?mode=429", null); Check(r2 == null && SteamUGC.LastStatus == 429 && SteamUGC.LastRetryAfter == 2, "default seam: 429 with Retry-After 2");
            r2 = d("GET", "api/workshop/query?mode=500", null); Check(r2 == null && SteamUGC.LastStatus == 500, "default seam: 500");
            stop = true; try { lis.Stop(); } catch { }
            Srv.C = oldC; Srv.Token = oldTok; Srv.HasSession = oldHas;
        }
        SteamUGC.Server = saved;

        // status mapping at the query level
        fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(1, "x"));
        (string, int, int, int)[] maps = { ("400", 400, 0, 2), ("403", 403, 0, 2), ("500", 500, 0, 3), ("0", 0, 0, 3), ("429 long", 429, 30, 16), ("429 twice", 429, 1, 16) };
        foreach (var (name, st, ra, want) in maps)
        {
            var calls = 0;
            SteamUGC.Server = (m, p, b) => { Interlocked.Increment(ref calls); SteamUGC.LastStatus = st; SteamUGC.LastRetryAfter = ra; return null; };
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var sw = System.Diagnostics.Stopwatch.StartNew(); var s = Send(o, h);
            Check(ResOf(s) == want && NumOf(s) == 0 && (name == "429 twice" ? calls == 2 : name == "429 long" ? calls == 1 && sw.ElapsedMilliseconds < 1000 : calls == 1), "HTTP " + name + " -> eResult " + ResOf(s) + " (want " + want + "), calls " + calls);
            Call(o, "ReleaseQueryUGCRequest", h);
        }
        { // 429 once then OK: one retry after the short wait
            var calls = 0;
            SteamUGC.Server = (m, p, b) => { if (Interlocked.Increment(ref calls) == 1) { SteamUGC.LastStatus = 429; SteamUGC.LastRetryAfter = 1; return null; } return fake.Handle(m, p, b); };
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var s = Send(o, h);
            Check(ResOf(s) == 1 && NumOf(s) == 1 && calls == 2, "429 with a short Retry-After: one retry, then the rows");
            Call(o, "ReleaseQueryUGCRequest", h);
        }

        // parameter limits of the server: 64-character tags / cursor, control characters, search 128
        {
            fake.Log.Clear(); SteamUGC.Server = fake.Handle;
            string Run(Action<long> setup, Func<long> make) { fake.Log.Clear(); var h = make(); setup(h); Send(o, h); var r = fake.Log.Count == 0 ? "NONE" : lastPath(); Call(o, "ReleaseQueryUGCRequest", h); return r; }
            Func<long> mk = () => Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1);
            Check(Run(h => Call(o, "AddRequiredTag", h, (long)Str(new string('a', 65))), mk) == "NONE", "tag of 65 characters: empty answer, no request");
            Check(Run(h => Call(o, "AddRequiredTag", h, (long)Str(new string('a', 64))), mk).Contains("tags=" + new string('a', 64)), "tag of 64 characters is sent");
            Check(Run(h => Call(o, "AddExcludedTag", h, (long)Str("bad\ttag")), mk) == "NONE", "tag with a control character: empty answer, no request");
            Check(Run(h => { }, () => Call(o, "CreateQueryAllUGCRequestCursor", 10, 10, 570, 570, (long)Str(new string('c', 65)))) == "NONE", "cursor of 65 characters: empty answer");
            Check(Run(h => { }, () => Call(o, "CreateQueryAllUGCRequestCursor", 10, 10, 570, 570, (long)Str(new string('c', 64)))).Contains("cursor=" + new string('c', 64)), "cursor of 64 characters is sent");
            var q = Run(h => Call(o, "SetSearchText", h, (long)Str(new string('s', 300) + "\r\n")), mk);
            var qv = q.Substring(q.IndexOf("&q=") + 3).Split('&')[0];
            Check(qv.Length == 128, "search text cut to 128 (" + qv.Length + ")");
            q = Run(h => Call(o, "SetSearchText", h, (long)Str("a\r\nb\tc")), mk);
            Check(q.Contains("&q=a%20%20b%20c"), "control characters of the search text become spaces (" + q + ")");
        }

        // nextCursor of 300 characters: 255 bytes + NUL inside the 256-byte field, nothing past it
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.NextCursor = new string('n', 300);
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); var s = Send(o, h);
            Check(s.Res != null && s.Res[21 + 254] == (byte)'n' && s.Res[21 + 255] == 0 && s.Res[277] == 0 && s.Res[278] == 0 && s.Res[279] == 0, "long nextCursor: 255 characters, NUL at the end of the 256-byte field");
            fake.NextCursor = new string('\u00e9', 300);
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); s = Send(o, h);
            var n = 0; while (n < 256 && s.Res![21 + n] != 0) n++;
            Check(n <= 255 && n % 2 == 0 && s.Res![21 + 255] == 0, "multi-byte nextCursor cut on a character (" + n + ")");
            fake.NextCursor = "";
        }

        // score from the votes when the DTO has no score
        {
            fake.Items.Clear(); fake.Order.Clear(); var it = Hosted(900, "v"); it["votesUp"] = 3; it["votesDown"] = 1; it.Remove("score"); fake.Add(it);
            var it2 = Hosted(901, "v0"); it2["votesUp"] = 0; it2["votesDown"] = 0; it2.Remove("score"); fake.Add(it2);
            var it3 = Hosted(902, "vs"); it3["votesUp"] = 3; it3["votesDown"] = 1; it3["score"] = 0.25; fake.Add(it3);
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Send(o, h);
            var det = Buf(9800); float Sc(uint i) { Call(o, "GetQueryUGCResult", h, i, (long)det); return BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(det, 9764)), 0); }
            Check(Sc(0) == 0.75f && Sc(1) == 0f && Sc(2) == 0.25f, "score = up/(up+down) when absent, 0 without votes, the DTO score when present");
            Call(o, "ReleaseQueryUGCRequest", h);
        }

        // gated server: Send, then Release while the request is in flight, then the answer arrives
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(5, "g"));
            using var gate = new ManualResetEventSlim(false); using var inflight = new ManualResetEventSlim(false);
            SteamUGC.Server = (m, p, b) => { inflight.Set(); gate.Wait(5000); return fake.Handle(m, p, b); };
            var live = SteamUGC.LiveQueries;
            var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1);
            var c = (ulong)Call(o, "SendQueryUGCRequest", h);
            var flying = inflight.Wait(3000);
            var rel = Call(o, "ReleaseQueryUGCRequest", h);
            var during = Call(o, "GetQueryUGCResult", h, 0, (long)Buf(9800));
            gate.Set(); SteamUGC.Drain();
            var r = Result(c, 3401, 280);
            Check(flying && rel == 1 && during == 0 && r != null && BitConverter.ToInt32(r, 8) == 1 && BitConverter.ToUInt32(r, 12) == 1 && SteamUGC.LiveQueries == live && Call(o, "GetQueryUGCResult", h, 0, (long)Buf(9800)) == 0, "release while the request is in flight: no leak, the call still completes, reads stay false");
            // the same, evicted by the cap while in flight
            using var gate2 = new ManualResetEventSlim(false);
            SteamUGC.Server = (m, p, b) => { gate2.Wait(5000); return fake.Handle(m, p, b); };
            h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); c = (ulong)Call(o, "SendQueryUGCRequest", h);
            for (var i = 0; i < 300; i++) IdsQuery(o, 1);
            gate2.Set(); SteamUGC.Drain(); r = Result(c, 3401, 280);
            Check(r != null && SteamUGC.LiveQueries <= 256 && Call(o, "GetQueryUGCResult", h, 0, (long)Buf(9800)) == 0, "a handle evicted while in flight is not resurrected");
        }

        // many queries at once: at most MaxConcurrentQueries talk to the server
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(5, "g"));
            var cur = 0; var max = 0;
            SteamUGC.Server = (m, p, b) => { var n = Interlocked.Increment(ref cur); lock (fake) max = Math.Max(max, n); Thread.Sleep(60); Interlocked.Decrement(ref cur); return fake.Handle(m, p, b); };
            var hs = Enumerable.Range(0, 16).Select(i => Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1)).ToArray();
            var cs = hs.Select(h => (ulong)Call(o, "SendQueryUGCRequest", h)).ToArray(); SteamUGC.Drain();
            Check(max <= SteamUGC.MaxConcurrentQueries && cs.All(c => { var r = Result(c, 3401, 280); return r != null && BitConverter.ToInt32(r, 8) == 1; }), "16 queries at once: at most " + SteamUGC.MaxConcurrentQueries + " in the server (saw " + max + "), all complete");
            foreach (var h in hs) Call(o, "ReleaseQueryUGCRequest", h);
        }

        // after the deadline no further id chunks are requested
        {
            fake.Items.Clear(); fake.Order.Clear();
            var calls = 0; SteamUGC.QueryDeadlineMs = 400;
            SteamUGC.Server = (m, p, b) => { Interlocked.Increment(ref calls); Thread.Sleep(250); return new Dictionary<string, object> { ["total"] = 0, ["items"] = new object[0] }; };
            var h = IdsQuery(o, Enumerable.Range(0, 4096).Select(i => (ulong)(10000 + i)).ToArray());
            var s = Send(o, h); Thread.Sleep(1500);
            Check(ResOf(s) == 16 && calls <= 4, "4096 ids with an expired deadline stop after " + calls + " of 82 requests");
            SteamUGC.QueryDeadlineMs = 12000; Call(o, "ReleaseQueryUGCRequest", h);
        }

        // memory budget: hostile big rows cannot fill 256 handles
        {
            fake.Items.Clear(); fake.Order.Clear();
            var oldH = SteamUGC.MaxHandleChars; var oldT = SteamUGC.MaxTotalChars;
            SteamUGC.MaxHandleChars = 100000; SteamUGC.MaxTotalChars = 500000;
            var rows = Enumerable.Range(1, 50).Select(i => { var d = Hosted((ulong)(7000 + i), "m"); d["Description"] = new string('d', 8000); d["Metadata"] = new string('m', 4000); return (object)d; }).ToArray();
            var ans = new Dictionary<string, object> { ["total"] = 50, ["items"] = rows };
            SteamUGC.Server = (m, p, b) => ans;
            var hs = new List<long>();
            for (var i = 0; i < 20; i++) { var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); hs.Add(h); Send(o, h); }
            var det = Buf(9800);
            var kept = hs.Count(h => Call(o, "GetQueryUGCResult", h, 0, (long)det) == 1);
            var rowsKept = Call(o, "GetQueryUGCResult", hs.Last(), 40, (long)det);
            Check(kept < 20 && kept >= 1 && Call(o, "GetQueryUGCResult", hs.Last(), 0, (long)det) == 1 && rowsKept == 0, "memory budget: oldest handles dropped (" + kept + " of 20 kept), rows per handle cut, newest readable");
            foreach (var h in hs) Call(o, "ReleaseQueryUGCRequest", h);
            SteamUGC.MaxHandleChars = oldH; SteamUGC.MaxTotalChars = oldT;
        }

        // marker reads are cached for a short time
        {
            var root = Path.Combine(tmp, "wsroot2"); Directory.CreateDirectory(Path.Combine(root, "_skynet-state")); Directory.CreateDirectory(Path.Combine(root, "Content", "480", "3"));
            var game = Path.Combine(tmp, "game3"); Directory.CreateDirectory(game); SteamApps.GameDir = game;
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[{\"PublishedFileId\":3,\"SubscribedAtUtc\":\"2024-01-01T00:00:00Z\",\"DisabledLocally\":false,\"Item\":" + J.Dump(Hosted(3, "t")) + "}]}"));
            SteamUGC.WorkshopRoot = root; SteamUGC.MarkerTtlMs = 300;
            var mf = Path.Combine(root, "_skynet-state", "3.json");
            File.WriteAllText(mf, "{\"revision\":1,\"source\":\"skynet\"}");
            var a = Call(o, "GetItemState", 3); File.Delete(mf); var b2 = Call(o, "GetItemState", 3); SteamUGC.InvalidateMarker(3); var c2 = Call(o, "GetItemState", 3);
            Thread.Sleep(350); File.WriteAllText(mf, "{\"revision\":1,\"source\":\"skynet\"}"); var d2 = Call(o, "GetItemState", 3);
            Check(a == 5 && b2 == 5 && c2 == 9 && d2 == 5, "marker cache: reused inside the TTL, dropped by InvalidateMarker and after the TTL (" + a + "," + b2 + "," + c2 + "," + d2 + ")");
            SteamUGC.MarkerTtlMs = 0; SteamUGC.WorkshopRoot = null;
        }
        // session snapshot / subscribe answer: a hosted item's fields come in "hosted" (P1c), the old "item" DTO has none of them
        {
            var game = Path.Combine(tmp, "game4"); var real = Path.Combine(game, "workshop", "content", "480", "61"); Directory.CreateDirectory(real); SteamApps.GameDir = game;
            var hosted = Hosted(61, "hosted via hosted"); var oldItem = Mk(61, "old dto");
            string Sub2(string props) => "{\"PublishedFileId\":61,\"SubscribedAtUtc\":\"2024-01-01T00:00:00Z\",\"DisabledLocally\":false," + props + "}";
            var size = Buf(16); var folder = Buf(520);
            SteamUGC.WorkshopRoot = null;
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub2("\"Item\":" + J.Dump(oldItem) + ",\"Hosted\":" + J.Dump(hosted)) + "]}"));
            Check(Call(o, "GetItemState", 61) == 9 && Call(o, "GetItemInstallInfo", 61, (long)size, (long)folder, 512, 0) == 0, "snapshot with both item and hosted: hosted wins, the real Steam folder does not count");
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub2("\"hosted\":" + J.Dump(hosted) + ",\"item\":" + J.Dump(oldItem)) + "]}"));
            Check(Call(o, "GetItemState", 61) == 9, "camelCase hosted/item properties are read the same");
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[" + Sub2("\"Item\":" + J.Dump(hosted)) + "]}"));
            Check(Call(o, "GetItemState", 61) == 9, "snapshot with the hosted fields in Item: hosted too");
            lock (fake.Log) fake.Log.Clear();
            // a non-hosted subscription (old shape) keeps the folder probe
            Directory.CreateDirectory(Path.Combine(game, "workshop", "content", "480", "62"));
            var old62 = Mk(62, "old62"); SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[{\"PublishedFileId\":62,\"SubscribedAtUtc\":\"2024-01-01T00:00:00Z\",\"DisabledLocally\":false,\"Item\":" + J.Dump(old62) + "}]}"));
            Check(Call(o, "GetItemState", 62) == 5, "old item shape without hosted: the folder probe still applies");
            // subscribe answer with "hosted"
            var f2 = new FakeUgc(); f2.Add(hosted);
            SteamUGC.Server = (m, p, b) =>
            {
                if (m == "POST" && p.EndsWith("/subscribe")) return J.Parse("{\"Success\":true,\"Subscription\":" + Sub2("\"item\":" + J.Dump(oldItem) + ",\"hosted\":" + J.Dump(hosted)) + "}");
                return f2.Handle(m, p, b);
            };
            SteamUGC.Snapshot(J.Parse("{\"WorkshopSubscriptions\":[]}"));
            Drain(false);
            var c = (ulong)Call(o, "SubscribeItem", 61); SteamUGC.Drain(); var r = Result(c, 1313, 16);
            Check(r != null && BitConverter.ToInt32(r, 0) == 1 && Call(o, "GetItemState", 61) == 9 && !Drain(false).Any(p => p.Id == 3405), "subscribe answer with hosted: marker-only state, no ItemInstalled_t from the Steam folder");
            SteamUGC.Server = saved;
        }

        // 60 queued queries do not delay the shared thread pool; a full queue fails fast
        {
            fake.Items.Clear(); fake.Order.Clear(); fake.Add(Hosted(5, "g"));
            using var gate = new ManualResetEventSlim(false);
            SteamUGC.Server = (m, p, b) => { gate.Wait(8000); return fake.Handle(m, p, b); };
            var hs = new List<long>(); var cs = new List<ulong>();
            for (var i = 0; i < 60; i++) { var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); hs.Add(h); cs.Add((ulong)Call(o, "SendQueryUGCRequest", h)); }
            var sw = System.Diagnostics.Stopwatch.StartNew(); var ran = new ManualResetEventSlim(false);
            ThreadPool.QueueUserWorkItem(_ => ran.Set());
            Check(ran.Wait(1000) && sw.ElapsedMilliseconds < 500, "60 queries waiting on the server: a pool work item runs at once (" + sw.ElapsedMilliseconds + " ms)");
            gate.Set(); SteamUGC.Drain();
            Check(cs.All(c => { var r = Result(c, 3401, 280); return r != null && BitConverter.ToInt32(r, 8) == 1; }), "the 60 queued queries all complete");
            foreach (var h in hs) Call(o, "ReleaseQueryUGCRequest", h);
            // overflow: workers busy, queue full -> the rest fail at once with 16
            using var gate2 = new ManualResetEventSlim(false);
            SteamUGC.Server = (m, p, b) => { gate2.Wait(8000); return fake.Handle(m, p, b); };
            hs.Clear(); cs.Clear();
            for (var i = 0; i < 150; i++) { var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); hs.Add(h); cs.Add((ulong)Call(o, "SendQueryUGCRequest", h)); }
            Thread.Sleep(200);
            var failedNow = cs.Count(c => { var r = Result(c, 3401, 280); return r != null && BitConverter.ToInt32(r, 8) == 16; });
            Check(failedNow >= 150 - SteamUGC.MaxQueuedQueries - SteamUGC.MaxConcurrentQueries - 1 && failedNow < 150, "a full queue fails the surplus queries at once with eResult 16 (" + failedNow + " of 150)");
            gate2.Set(); SteamUGC.Drain();
            foreach (var h in hs) Call(o, "ReleaseQueryUGCRequest", h);
        }

        // tag counts, list filters, preview address hygiene
        {
            SteamUGC.Server = fake.Handle; fake.Log.Clear();
            string Run(Action<long> setup, Func<long> make) { fake.Log.Clear(); var h = make(); setup(h); Send(o, h); var r = fake.Log.Count == 0 ? "NONE" : lastPath(); Call(o, "ReleaseQueryUGCRequest", h); return r; }
            Func<long> mk = () => Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1);
            Check(Run(h => { for (var i = 0; i < 33; i++) Call(o, "AddRequiredTag", h, (long)Str("t" + i)); }, mk) == "NONE", "33 required tags: empty answer, no request");
            Check(Run(h => { for (var i = 0; i < 32; i++) Call(o, "AddRequiredTag", h, (long)Str("t" + i)); }, mk).Contains("&tags=t0%2Ct1%2C"), "32 required tags are sent");
            Check(Run(h => { for (var i = 0; i < 33; i++) Call(o, "AddExcludedTag", h, (long)Str("x" + i)); }, mk) == "NONE", "33 excluded tags: empty answer, no request");
            var lp = Run(h => { Call(o, "AddRequiredTag", h, (long)Str("Bot Script")); Call(o, "SetSearchText", h, (long)Str("ai")); Call(o, "SetTimeUpdatedDateRange", h, 5, 9); }, () => Call(o, "CreateQueryUserUGCRequest", 0, 6, 10, 4, 570, 570, 1));
            Check(lp == "GET api/workshop/query?list=subscribed&userSort=4&accountId=1000&page=1&pageSize=50&tags=Bot%20Script&q=ai&updatedFrom=5&updatedTo=9", "user lists carry tags, search text and date range (" + lp + ")");
            Check(Run(h => Call(o, "AddRequiredTag", h, (long)Str("a,b")), () => Call(o, "CreateQueryUserUGCRequest", 0, 6, 10, 4, 570, 570, 1)) == "NONE", "user list with a comma tag: empty, no request");
            fake.Items.Clear(); fake.Order.Clear();
            var bad = Mk(71, "np"); bad["PreviewUrl"] = "C:\\evil\\x.png"; fake.Add(bad);
            var rel = Mk(72, "rel"); rel["PreviewUrl"] = "/p/1"; fake.Add(rel);
            var js = Mk(73, "js"); js["PreviewUrl"] = "javascript:alert(1)"; fake.Add(js);
            var pr = Mk(74, "proto"); pr["PreviewUrl"] = "//evil.example/x"; fake.Add(pr);
            var ab = Mk(75, "abs"); ab["PreviewUrl"] = "https://cdn.example/x.png"; fake.Add(ab);
            var h2 = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Send(o, h2);
            var buf = Buf(400); var det = Buf(9800); var res = new List<string>();
            for (uint i = 0; i < 5; i++) { res.Add(Call(o, "GetQueryUGCPreviewURL", h2, i, (long)buf, 400) == 1 ? Ansi(buf) : "-"); }
            Call(o, "GetQueryUGCResult", h2, 1, (long)det);
            Check(res[0] == "-" && res[1].EndsWith("/p/1") && res[2] == "-" && res[3] == "-" && res[4] == "https://cdn.example/x.png" && Ansi(det + 9500) == res[1], "preview addresses: only server-relative or http(s) are kept (" + string.Join(" | ", res) + ")");
            Call(o, "ReleaseQueryUGCRequest", h2);
        }
        SteamUGC.Server = saved;
    }

    private static bool Untouched2(IntPtr p, int from, int to, byte fill) { for (var i = from; i < to; i++) if (Marshal.ReadByte(p, i) != fill) return false; return true; }
}
