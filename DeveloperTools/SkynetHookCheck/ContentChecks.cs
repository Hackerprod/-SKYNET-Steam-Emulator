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
internal static partial class ContentChecks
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
        Directory.CreateDirectory(tmp); tmp = SteamUGC.LongPath(tmp);   // the install root is compared in its long form (8.3 aliases expanded)
        try
        {
            Srv.C = new Cfg { AppId = 480, ReportedAppId = 480, AccountId = 1000, Language = "english", Server = "http://127.0.0.1:9/" };   // a closed port: a check that forgets its own server never reaches a real one
            SteamUGC.AutoStartOnSubscribe = false; SteamUGC.AutoStartSubscribed = false;
            Srv.SelfId = 76561197960266728UL;
            N.DataDir = tmp;
            Drain(false); Drain(true);
            UgcRealPath(tmp);   // first: before any check installs a fake server
            Ugc(tmp);
            UgcQueries(tmp);
            UgcTraceChecks(tmp);
            UgcQueryTrace(tmp);
            DownloadChecks(tmp);
            GameServerStats();
            Gaps(tmp);
        }
        finally { Srv.C = oldCfg; Srv.SelfId = oldSelf; N.DataDir = oldDir; try { Directory.Delete(tmp, true); } catch { } }
        Console.WriteLine("selftest content: UGC, game server stats and the gap ports, " + _checks + " checks" + (_bad == 0 ? " ok" : " FAIL"));
        return _bad;
    }

    // ---------------------------------------------------------------- UgcTrace ----------------------------------------------------------------

    private static void UgcTraceChecks(string tmp)
    {
        var file = Path.Combine(tmp, "trace", "ugc-trace.log");
        string[] Lines() { UgcTrace.Flush(3000); return File.Exists(file) ? File.ReadAllLines(file) : new string[0]; }
        SteamUGC.Server = (method, path, body) => null;
        var u = Obj("STEAMUGC_INTERFACE_VERSION021");
        var fr = Obj("SteamFriends017");
        var http = Obj("STEAMHTTP_INTERFACE_VERSION003");
        var apps = Obj("STEAMAPPS_INTERFACE_VERSION008");
        var badBefore = _bad;
        var secretUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=855965029&access_token=SECRETTOKEN123&sessionid=ABCDEF&l=english";
        var userPath = "C:/Users/SomeoneReal/AppData/x.txt";

        void Drive(int times)
        {
            for (var i = 0; i < times; i++)
            {
                var q = Call(u, "CreateQueryAllUGCRequestPage", 0, 0, 570, 570, 1);
                Call(u, "SetSearchText", q, (long)Str("bots " + string.Concat(Enumerable.Repeat("ab ", 140))));
                Call(u, "SetSearchText", q, (long)Str("bots dota"));
                var tags = Marshal.AllocHGlobal(16); var arr = Marshal.AllocHGlobal(8 * 20);
                for (var k = 0; k < 20; k++) Marshal.WriteIntPtr(arr, k * 8, Str("tag" + k));
                Marshal.WriteIntPtr(tags, 0, arr); Marshal.WriteInt32(tags, 8, 20);
                Call(u, "AddRequiredTagGroup", q, (long)tags);
                Call(u, "SendQueryUGCRequest", q);
                var stat = Buf(8, 0);
                Call(u, "GetQueryUGCStatistic", q, 0, 4, (long)stat);
                Call(u, "GetItemState", 855965029);
                Call(u, "GetNumSubscribedItems", 0);
                Call(u, "ReleaseQueryUGCRequest", q);
                Marshal.FreeHGlobal(stat);
            }
        }

        Check(!UgcTrace.RxInit, "trace off: no regex was built while the interfaces were created and called");
        HostileRedaction();
        // OFF: nothing is written and nothing is created
        Check(!UgcTrace.On && !File.Exists(file), "ugc trace is off by default");
        Drive(3);
        Call(fr, "ActivateGameOverlayToWebPage", (long)Str(secretUrl), 0);
        var offState = new[] { Call(u, "GetItemState", 855965029), Call(u, "GetNumSubscribedItems", 0), Call(u, "CreateQueryAllUGCRequestPage", 0, 0, 570, 570, 1) };
        Check(Lines().Length == 0 && !File.Exists(file), "trace off: no file, no lines");

        // ON: calls are logged with decoded arguments, the answers do not change
        UgcTrace.Start(file);
        Drive(1);
        var onState = new[] { Call(u, "GetItemState", 855965029), Call(u, "GetNumSubscribedItems", 0), Call(u, "CreateQueryAllUGCRequestPage", 0, 0, 570, 570, 1) };
        Check(onState[0] == offState[0] && onState[1] == offState[1], "trace on: return values of the UGC calls are unchanged");
        Call(fr, "ActivateGameOverlayToWebPage", (long)Str(secretUrl), 0);
        Call(fr, "ActivateGameOverlay", (long)Str("friends"));
        Call(fr, "ActivateGameOverlayToUser", (long)Str("chat"), 76561198012345678);
        var hreq = Call(http, "CreateHTTPRequest", 1, (long)Str("https://api.steampowered.com/IPublishedFileService/QueryFiles/v1/?key=APIKEYSECRET&query_type=1"));
        Call(http, "SetHTTPRequestHeaderValue", hreq, (long)Str("Authorization"), (long)Str("Bearer SECRETBEARER"));
        var other = Call(http, "CreateHTTPRequest", 1, (long)Str("https://example.com/other?x=1"));
        Call(http, "SetHTTPRequestHeaderValue", other, (long)Str("X-Unrelated"), (long)Str("v"));
        Call(apps, "GetAppInstallDir", 570, (long)Buf(64), 64);
        Call(fr, "ActivateGameOverlayToWebPage", (long)Str("file:///" + userPath), 0);
        Hub.Post(3405, new byte[32]); Hub.Post(2000, new byte[8]);
        Hub.CompleteCall(Hub.NewCall(), 3401, new byte[280]);
        Drain(false);
        var all = Lines(); var text = string.Join("\n", all);
        Check(all.Any(l => l.Contains("UGC021.CreateQueryAllUGCRequestPage(") && l.Contains("eQueryType=")), "trace on: query creation logged with its arguments");
        Check(all.Any(l => l.Contains("SetSearchText(") && l.Contains("pSearchText=\"bots dota\"")), "trace on: search text logged");
        Check(all.Any(l => l.Contains("SendQueryUGCRequest(")) && all.Any(l => l.Contains("GetQueryUGCStatistic(") && l.Contains("eStatType=4") && l.Contains("pStatValue=ptr")) && all.Any(l => l.Contains("GetItemState(") && l.Contains("nPublishedFileID=855965029") && l.Contains("-> ")), "trace on: send, statistic (out pointer not read), item state with return");
        Check(all.Any(l => l.Contains("ActivateGameOverlayToWebPage(") && l.Contains("id=855965029") && l.Contains("l=english")), "trace on: page-link URL logged with the item id");
        Check(!text.Contains("SECRETTOKEN123") && !text.Contains("ABCDEF") && !text.Contains("SECRETBEARER") && !text.Contains("APIKEYSECRET") && !text.Contains("SomeoneReal"), "trace on: tokens, session ids, keys, bearer values and the user name are redacted");
        Check(text.Contains("access_token") && text.Contains("x.txt\"") && !text.Contains("SomeoneReal") && text.Contains("pchHeaderValue=<redacted>"), "trace on: redaction markers present");
        Check(text.Contains("steamID=sid*5678") && !text.Contains("76561198012345678"), "trace on: SteamID argument shortened to 4 digits");
        Check(text.Contains("HTTP003.CreateHTTPRequest(") && text.Contains("IPublishedFileService") && !text.Contains("example.com") && !text.Contains("X-Unrelated"), "trace on: only Workshop-looking HTTP requests are followed");
        Check(text.Contains("APPS008.GetAppInstallDir(") && !text.Contains("pchFolder=\""), "trace on: ISteamApps calls logged, out buffer not read");
        Check(text.Contains("callback id=3405") && text.Contains("call result id=3401") && !text.Contains("id=2000"), "trace on: Workshop callbacks and call results (13xx/34xx) only");

        if (_bad > badBefore) foreach (var l in all.Take(60)) Console.WriteLine("  trace: " + l);
        // caps: strings, arrays, per-slot repetition, file size
        Check(all.Any(l => l.Contains("pSearchText=\"bots ab ab ab ab ab ab ab ab ab ab ab") && l.Contains("ab\")") && l.Split('"')[1].Length <= 40), "caps: free text (search text) is cut at 40 characters");
        Check(all.Any(l => l.Contains("pTagGroups=[") && l.Contains("tag7") && !l.Contains("tag8") && l.Contains("+12 more")), "caps: a string array shows 8 elements and a count");
        UgcTrace.FullCallsUgc = 5;
        var before = Lines().Length;
        for (var i = 0; i < 300; i++) Call(u, "GetNumSubscribedItems", 0);
        var added = Lines().Length - before;
        Check(added > 0 && added < 15, "caps: a slot called 300 times adds " + added + " lines (full then powers of two)");
        UgcTrace.FullCallsUgc = 2000;
        UgcTrace.MaxFileBytes = 20000;
        for (var i = 0; i < 400; i++) Call(u, "SetSearchText", 1, (long)Str("filler line number " + i));
        UgcTrace.Flush(5000); var len = File.Exists(file) ? new FileInfo(file).Length : 0;   // measured once the async writer is idle
        Check(len > 0 && len <= 20000 + 4096 && Lines().Any(l => l.Contains("oldest half dropped")), "caps: the file stays near its cap (" + len + " bytes) and drops its oldest half");
        UgcTrace.MaxFileBytes = 5L << 20;
        UgcTrace.Stop();
        var n1 = Lines().Length;
        Call(u, "GetItemState", 1); Call(fr, "ActivateGameOverlayToWebPage", (long)Str("https://x/"), 0);
        Check(Lines().Length == n1, "trace stopped: no further lines");
    }

    /// <summary>Hostile strings: none of the secrets may survive (each case lists what must be absent and what must stay); the output is always one safe line.</summary>
    private static void HostileRedaction()
    {
        var jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJTRUNSRVQifQ.sigsigsig";
        string[] none = new string[0];
        var cases = new List<(string In, string[] Gone, string[] Kept)>
        {
            ("https://h/p?TOKEN=SECRET1", new[] { "SECRET1" }, new[] { "https://h/p" }),
            ("https://h/p?%74oken=SECRET2", new[] { "SECRET2" }, none),
            ("https://h/p?a=1;token=SECRET3", new[] { "SECRET3" }, none),
            ("https://h/p?TOKEN%3DSECRET36", new[] { "SECRET36" }, none),
            ("https://h/p?a=1&Access%5FToken=SECRET4", new[] { "SECRET4" }, none),
            ("https://h/p?sid=SECRET6&sessid=SECRET5&pwd=SECRET7&pass=SECRET8&jwt=SECRET9&code=SECRET10&hmac=SECRET40&apikey=SECRET11", new[] { "SECRET" }, none),
            ("https://h/p?x=Bearer%20SECRET15", new[] { "SECRET15" }, none),
            ("https://h/p?x=" + jwt, new[] { "eyJhbGciOiJIUzI1NiJ9", "sigsigsig" }, none),
            ("https://h/p?x=" + new string('B', 200), new[] { new string('B', 41) }, none),
            ("https://user:pa?ss@host/x", new[] { "pa?ss", "user" }, new[] { "host/x" }),
            ("https://user:p#ss@host/x", new[] { "p#ss", "user" }, new[] { "host/x" }),
            ("https://us%65r:SECRET12@host/x", new[] { "SECRET12" }, new[] { "host/x" }),
            ("//u:SECRET34@h/x", new[] { "SECRET34" }, new[] { "h/x" }),
            ("ftp://u:SECRET33@h", new[] { "SECRET33" }, none),
            ("http://a:b@c@h/x", new[] { "a:b", "@" }, new[] { "h/x" }),
            ("https://h/p#token=SECRET30", new[] { "SECRET30" }, none),
            ("https://h/token/SECRET17/x", new[] { "SECRET17" }, none),
            ("https://h/api/Token/SECRETA10", new[] { "SECRETA10" }, none),
            ("Bearer SECRET18", new[] { "SECRET18" }, none),
            ("BEARER:SECRETA18", new[] { "SECRETA18" }, none),
            ("bEaReR SECRETA17", new[] { "SECRETA17" }, none),
            ("Authorization: SECRET21", new[] { "SECRET21" }, none),
            ("Authorization:Basic SECRETA19", new[] { "SECRETA19" }, none),
            ("x Cookie: SECRET23", new[] { "SECRET23" }, none),
            ("X-Api-Key: SECRETA22", new[] { "SECRETA22" }, none),
            ("webapi_key=SECRETA32", new[] { "SECRETA32" }, none),
            ("key=SECRETA33", new[] { "SECRETA33" }, none),
            ("sessionid = SECRETA30", new[] { "SECRETA30" }, none),
            ("sessionid=SECRET24; steamLoginSecure=76561198012345678%7C%7CSECRET25", new[] { "SECRET24", "SECRET25", "76561198012345678" }, none),
            ("steamLoginSecure=76561198012345678||" + jwt, new[] { "76561198012345678", "eyJ" }, none),
            ("https://h/?id=1%26token%3DSECRETA8", new[] { "SECRETA8" }, none),
            ("https://h/a;jsessionid=SECRETA12/x", new[] { "SECRETA12" }, none),
            ("  data:x,SECRETA15", new[] { "SECRETA15" }, none),
            ("data:text/plain;SECRET35", new[] { "SECRET35" }, none),
            ("https://h/p?steamid=76561198012345678", new[] { "76561198012345678" }, none),
            ("https://steamcommunity.com/profiles/76561198012345678", new[] { "76561198012345678" }, none),
            ("who 76561198012345678 here", new[] { "76561198012345678" }, none),
            ("steamid 0x0110000100000001", new[] { "0x0110000100000001" }, none),
            ("STEAM_0:1:SECRETA23", new[] { "SECRETA23" }, none),
            ("STEAM_0:1:12345", new[] { "12345" }, none),
            ("steam id [U:1:12345]", new[] { "12345" }, none),
            ("7656119 8012345678", new[] { "8012345678" }, none),
            ("1234567890123456", new[] { "1234567890123456" }, none),
            ("D:/Users/Bob/x", new[] { "Bob", "Users" }, new[] { "<path>" }),
            ("file:///C:/Users/Bob/x", new[] { "Bob", "Users" }, new[] { "<path>" }),
            ("file://srv/share/Users/X/z", new[] { "srv", "Users", "share" }, new[] { "<path>" }),
            ("/home/bob/x", new[] { "bob", "home" }, new[] { "<path>" }),
            ("/Usuarios/Bob/x", new[] { "Bob", "Usuarios" }, new[] { "<path>" }),
            ("D:/Profiles/Bob/x", new[] { "Bob", "Profiles" }, new[] { "<path>" }),
            ("C:/Windows/ServiceProfiles/Bob", new[] { "Bob", "ServiceProfiles", "Windows" }, new[] { "<path>" }),
            ("/home/bob", new[] { "bob", "home" }, new[] { "<path>" }),
            ("/Users/Bob", new[] { "Bob" }, new[] { "<path>" }),
            ("C:/Windows/ServiceProfiles/Bob/", new[] { "Bob" }, none),
            ("D:/Profiles/Bob", new[] { "Bob" }, new[] { "<path>" }),
            ("/home/bob/hero.lua", new[] { "bob", "home" }, new[] { "hero.lua" }),
            ("C:/Users/Bob/package.zip", new[] { "Bob", "Users" }, new[] { "package.zip" }),
            ("/home/bob/archive.tar.gz", new[] { "bob" }, new[] { "archive.tar.gz" }),
            ("/home/bob/bob.sublongext", new[] { "bob" }, new[] { "<path>" }),
            ("file:///home/bob/x", new[] { "bob", "home" }, new[] { "<path>" }),
            ("/mnt/c/Users/Bob/x", new[] { "Bob", "mnt" }, new[] { "<path>" }),
            ("C:/Documents and Settings/Bob/x", new[] { "Bob", "Settings" }, new[] { "<path>" }),
            ("abc76561198012345678def", new[] { "76561198012345678" }, none),
            ("x76561198012345678", new[] { "76561198012345678" }, none),
            ("7656119801234567", new[] { "7656119801234567" }, none),
            ("U:1:52079950", new[] { "52079950" }, none),
            ("steam3 [U:1:52079950]", new[] { "52079950" }, none),
            ("110000103dcb2c6", new[] { "110000103dcb2c6" }, none),
            ("0x0110000103dcb2c6", new[] { "0110000103dcb2c6" }, none),
            ("76561198 012345678", new[] { "012345678" }, none),
            ("user@example.com", new[] { "user", "example" }, none),
            ("dota_bot_scripts", none, new[] { "dota_bot_scripts" }),
            ("855965029", none, new[] { "855965029" }),
            ("Dota 2 Bots - Test", none, new[] { "Dota 2 Bots - Test" }),
            ("https://h/?id=855965029&tag=bots&l=english&page=2", none, new[] { "id=855965029", "tag=bots", "l=english", "page=2" }),
            ("https://h/?l=hunter2xyz", new[] { "hunter2xyz" }, none),
            ("https://h/?id=abc", new[] { "abc" }, none),
            (@"C:\Users\Bob Smith\Documents", new[] { "Bob" }, none),
            (@"\\?\E:\Users\Bob\x", new[] { "Bob" }, none),
            (@"\\?\UNC\srv\share\Users\X", new[] { "srv", "Users" }, none),
            (@"\\server\share\Users\Bob", new[] { "Bob" }, none),
            ("https://h/p?" + new string('k', 5000) + "=1", new[] { new string('k', 60) }, none),
            ("https://h/p?\uFF21ccess_token=SECRET31", new[] { "SECRET31" }, none),
            ("https://h/p?t\u043eken=SECRET32", new[] { "SECRET32" }, none),
            ("https://h/p?key%0Aname=SECRETA34&t\tab=SECRETA35", new[] { "SECRETA34", "SECRETA35" }, none),
            ("line1\nline2 SECRETA36", new[] { "SECRETA36", "\n" }, none),
            ("tab\there SECRETA37", new[] { "SECRETA37", "\t" }, none),
            ("https://h/?%2574oken=SECRETA1&%27token%27=SECRETA4&id=1%26token%3DSECRETA8", new[] { "SECRETA" }, none),
            ("https://h/sharedfiles/filedetails/?id=855965029&l=english", none, new[] { "id=855965029", "l=english" }),
            ("bots", none, new[] { "bots" }),
        };
        var opaques = new[] { "d41d8cd98f00b204e9800998ecf8427e", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", "dGhpcyBpcyBhIHNlY3JldCB2YWx1ZQ", "123e4567-e89b-12d3-a456-426614174000",
            "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "ghp_16C7e42F292c6912E7710c838347Ae178B4a", "sk_" + "live_4eC39HqLyjWDarjtT1zdp7dc", "4111-1111-1111-1111", "4111 1111 1111 1111", "5555555555554444", "U:1:52079950" };
        foreach (var o in opaques)
            foreach (var form in new[] { "{0}", "https://h/x/{0}/y", "https://h/x/{0}", "https://h/?id={0}", "https://h/?appid=570&id={0}", "https://h/?tag={0}", "https://h/?l={0}", "https://h/a?{0}=1", "https://h/a?{0}", "https://{0}.example.com/x", "https://h/x/token/{0}", "https://h/x/api_key/{0}", "/a/b/{0}", "C:/a/{0}/b" })
                cases.Add((string.Format(form, o), new[] { o.Substring(0, Math.Min(12, o.Length)) }, none));
        var bad = 0;
        foreach (var c in cases)
        {
            string r;
            try { r = UgcTrace.Redact(c.In); } catch (Exception ex) { r = "EXC " + ex.Message; bad++; Console.WriteLine("content FAIL: Redact threw on " + c.In + ": " + ex.Message); }
            var leaked = c.Gone.FirstOrDefault(g => r.Contains(g)); var lost = c.Kept.FirstOrDefault(k => !r.Contains(k));
            var dirty = r.Any(ch => ch < 32 || ch == 127);
            if (leaked != null || lost != null || dirty || r.Length > 200) { bad++; Console.WriteLine("content FAIL: Redact(" + (c.In.Length > 80 ? c.In.Substring(0, 80) + ".." : c.In).Replace("\n", "\\n").Replace("\t", "\\t") + ") => " + r + (leaked != null ? "  LEAKS " + (leaked.Length > 20 ? leaked.Substring(0, 20) : leaked) : "") + (lost != null ? "  LOST " + lost : "") + (dirty ? "  CONTROL" : "")); }
        }
        // structural property: whatever the input, a printed (non-URL) string only holds the allowed characters
        var rnd = new Random(7);
        const string alphabet = "aZ09_.-/: %&=;?#@\\,[]<>\"'\t\n\u00e9\u4e2d@token Bearer 7656119abcdefghijklmnopqrstuvwxyz";
        for (var i = 0; i < 2000; i++)
        {
            var b = new char[rnd.Next(1, 60)];
            for (var k = 0; k < b.Length; k++) b[k] = alphabet[rnd.Next(alphabet.Length)];
            var inp = new string(b); var r = UgcTrace.Redact(inp);
            if (System.Text.RegularExpressions.Regex.IsMatch(r, "[A-Za-z0-9]{20,}")) { bad++; Console.WriteLine("content FAIL: Redact fuzz left a 20+ alphanumeric run for " + inp.Replace("\n", "\\n") + " => " + r); break; }
            if (r.Any(ch => ch < 32 || ch == 127 || ch > 126)) { bad++; Console.WriteLine("content FAIL: Redact fuzz produced a control or non-ASCII character for " + inp.Replace("\n", "\\n")); break; }
        }
        Check(bad == 0, "hostile redaction cases (" + cases.Count + " + fuzz)");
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

        var fake0 = new FakeUgc(); fake0.Add(Mk(111, title, 3, 1, 0.75f)); fake0.Add(Mk(222, "item222")); fake0.Subscribed.AddRange(new ulong[] { 111, 222 });
        SteamUGC.Server = fake0.Handle;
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
                SteamUGC.Drain();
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
                var sc0 = (ulong)Call(o, "SendQueryUGCRequest", (long)h);
                SteamUGC.Drain();
                var q = Result(sc0, 3401);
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

    // ------------------------------------------------------------------ shared files (UGC handles) ------------------------------------------------------------------

    private const string RsV16 = "STEAMREMOTESTORAGE_INTERFACE_VERSION016";

    private static long H(ulong v) => unchecked((long)v);

    private static string ShareName(byte[] r) { var n = 0; while (n < 260 && r[16 + n] != 0) n++; return Encoding.UTF8.GetString(r, 16, n); }
    private static string DownloadName(byte[] r) { var n = 0; while (n < 260 && r[24 + n] != 0) n++; return Encoding.UTF8.GetString(r, 24, n); }

    private static void SharedFiles(string tmp)
    {
        Bound(@"^STEAMREMOTESTORAGE_INTERFACE_VERSION\d+$", false, "UGCDownload", "GetUGCDetails", "UGCRead", "GetCachedUGCCount", "GetCachedUGCHandle");
        Bound(@"^STEAMREMOTESTORAGE_INTERFACE_VERSION0(0[3-9]|1\d)$", false, "FileShare");
        Bound(@"^STEAMREMOTESTORAGE_INTERFACE_VERSION0(0[6-9]|1\d)$", false, "GetUGCDownloadProgress");
        Check(Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION002").Slots.All(s => s == null || s.Row.Name != "FileShare"), "FileShare does not exist before v003");

        var oldServer = Srv.C.Server; var oldHook = RemoteStorage.Server;
        const string A = "http://a.test:1/", B = "http://b.test:1";
        const ulong OtherOwner = 76561197960266999UL;
        var remote = Path.Combine(tmp, "userdata", "7", "remote");
        var fake = new Dictionary<ulong, (string Name, byte[] Data, string Sha, int SizeField)>();
        var posts = new List<(string Name, string B64)>(); var gets = new List<ulong>();
        ulong next = 70000000000000000UL;
        Func<(int, object?)>? forced = null;
        var gate = new ManualResetEventSlim(true);
        RemoteStorage.Server = (method, path, body) =>
        {
            if (method == "POST" && path == "api/storage/files/share")
            {
                if (forced != null) return forced();
                var d = (Dictionary<string, object>)body!;
                var bytes = Convert.FromBase64String((string)d["ContentBase64"]);
                posts.Add(((string)d["FileName"], (string)d["ContentBase64"]));
                var h = ++next;
                fake[h] = ((string)d["FileName"], bytes, "", bytes.Length);
                return (200, J.Parse("{\"Handle\":" + h + ",\"Result\":1}"));   // a plain JSON number above 2^53, as the server writes it
            }
            if (method == "GET" && path.StartsWith("api/storage/ugc/"))
            {
                var h = ulong.Parse(path.Substring("api/storage/ugc/".Length));
                gets.Add(h); gate.Wait(5000);
                if (!fake.TryGetValue(h, out var f)) return (404, null);
                var sha = f.Sha.Length > 0 ? f.Sha : BitConverter.ToString(System.Security.Cryptography.SHA256.Create().ComputeHash(f.Data)).Replace("-", "").ToLowerInvariant();
                return (200, J.Parse("{\"Handle\":" + h + ",\"Result\":1,\"OwnerSteamId\":" + OtherOwner + ",\"AppId\":480,\"FileName\":\"" + f.Name + "\",\"Size\":" + f.SizeField + ",\"Sha256\":\"" + sha + "\",\"ContentBase64\":\"" + Convert.ToBase64String(f.Data) + "\"}"));
            }
            return (500, null);
        };
        try
        {
            Srv.C.Server = A;
            var rs = Obj(RsV16);
            var content = Buf(10, 0); for (var i = 0; i < 10; i++) Marshal.WriteByte(content, i, (byte)(i + 1));
            Check(Call(rs, "FileWrite", (long)Str("teams/logo.png"), (long)content, 10) == 1, "shared files: write the file");

            // FileShare: the call completes 1307 with the server handle (above 2^53), the name echoed, and sends the exact bytes
            var call = (ulong)Call(rs, "FileShare", (long)Str("teams/logo.png"));
            RemoteStorage.Drain();
            var sr = Result(call, 1307, 280);
            const ulong H1 = 70000000000000001UL;
            Check(call != 0 && sr != null && BitConverter.ToInt32(sr, 0) == 1 && BitConverter.ToUInt64(sr, 8) == H1 && ShareName(sr) == "teams/logo.png", "FileShare completes 1307 (280 bytes) with the handle and the name");
            Check(posts.Count == 1 && posts[0].Name == "teams/logo.png" && posts[0].B64 == Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }), "FileShare sends the file name and exactly the file bytes");

            // UGCDownload of an own share: a local hit with the share metadata (v016 takes a priority)
            call = (ulong)Call(rs, "UGCDownload", H(H1), 0);
            var dr = Result(call, 1317, 296);
            Check(dr != null && BitConverter.ToInt32(dr, 0) == 1 && BitConverter.ToUInt64(dr, 8) == H1 && BitConverter.ToUInt32(dr, 16) == 480 && BitConverter.ToInt32(dr, 20) == 10 && DownloadName(dr) == "teams/logo.png" && BitConverter.ToUInt64(dr, 288) == Srv.SelfId, "UGCDownload of an own share completes 1317 (296 bytes) from the cache");
            Check(gets.Count == 0, "no GET for a cached handle");
            var app = Buf(4); var nm = Buf(8); var sz = Buf(4); var ow = Buf(8);
            Check(Call(rs, "GetUGCDetails", H(H1), (long)app, (long)nm, (long)sz, (long)ow) == 1 && Marshal.ReadInt32(app) == BitConverter.ToInt32(dr!, 16) && Ansi(Marshal.ReadIntPtr(nm)) == "teams/logo.png" && Marshal.ReadInt32(sz) == 10 && Marshal.ReadInt64(ow) == (long)Srv.SelfId, "GetUGCDetails matches the 1317 metadata");
            app = Buf(4); nm = Buf(8); sz = Buf(4); ow = Buf(8);
            Check(Call(rs, "GetUGCDetails", 12345, (long)app, (long)nm, (long)sz, (long)ow) == 0 && Untouched(app, 0, 4) && Untouched(nm, 0, 8) && Untouched(sz, 0, 4) && Untouched(ow, 0, 8), "GetUGCDetails of an unknown handle writes nothing");

            // UGCRead: from v009 the offset is always honoured; the action only decides whether the handle stays open
            var rb = Buf(32);
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 5, 2, 0) == 5 && Marshal.ReadByte(rb) == 3 && Marshal.ReadByte(rb, 4) == 7 && Untouched(rb, 5, 32), "UGCRead v016 (handle, buf, 5, offset 2) reads bytes 3..7");
            rb = Buf(32);
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 5, 2, 0) == 5 && Marshal.ReadByte(rb) == 3, "the same read again returns the same bytes");
            rb = Buf(32);
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 100, 0, 1) == 10 && Marshal.ReadByte(rb, 9) == 10 && Untouched(rb, 10, 32), "a read from 0 returns the whole file");
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 4, 10, 0) == 0 && Call(rs, "UGCRead", H(H1), (long)rb, 4, 50, 0) == 0, "reads at and past the end return 0");
            rb = Buf(32);
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 4, 8, 2) == 2 && Call(rs, "UGCRead", H(H1), (long)rb, 4, 8, 0) == 2, "a Close read leaves later reads served from the cache");
            Check(Call(rs, "UGCRead", 999, (long)rb, 4, 0, 0) == -1 && Call(rs, "UGCRead", H(H1), 0, 4, 0, 0) == 0, "UGCRead: unknown handle is -1, no buffer is 0");
            var rs8 = Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION008");
            rb = Buf(32);
            Check(Call(rs8, "UGCRead", H(H1), (long)rb, 4) == 4 && Marshal.ReadByte(rb) == 1 && Call(rs8, "UGCRead", H(H1), (long)rb, 4) == 4 && Marshal.ReadByte(rb) == 5 && Call(rs8, "UGCRead", H(H1), (long)rb, 4) == 2 && Marshal.ReadByte(rb) == 9 && Call(rs8, "UGCRead", H(H1), (long)rb, 4) == 4 && Marshal.ReadByte(rb) == 1, "UGCRead v008 reads sequentially and starts again after the last byte");
            rb = Buf(32);
            Check(Call(Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION010"), "UGCRead", H(H1), (long)rb, 5, 8) == 2 && Marshal.ReadByte(rb) == 9, "UGCRead v010 reads at the offset");

            // progress and the cache listing
            var pd = Buf(4); var pe = Buf(4);
            Check(Call(rs, "GetUGCDownloadProgress", H(H1), (long)pd, (long)pe) == 0 && Marshal.ReadInt32(pd) == 10 && Marshal.ReadInt32(pe) == 10, "progress of a cached handle: not in progress, size / size");
            pd = Buf(4); pe = Buf(4);
            Check(Call(Obj("STEAMREMOTESTORAGE_INTERFACE_VERSION006"), "GetUGCDownloadProgress", 4242, (long)pd, (long)pe) == 0 && Marshal.ReadInt32(pd) == 0 && Marshal.ReadInt32(pe) == 0, "progress of an unknown handle (v006): not in progress, 0 / 0");
            Check(Call(rs, "GetCachedUGCCount") == 1 && Call(rs, "GetCachedUGCHandle", 0) == H(H1) && Call(rs, "GetCachedUGCHandle", 1) == H(ulong.MaxValue) && Call(rs, "GetCachedUGCHandle", -1) == H(ulong.MaxValue), "cached handles are listed, out of range is invalid");

            // a second share, an empty file and a long non-ASCII name
            Check(Call(rs, "FileWrite", (long)Str("e.dat"), (long)content, 0) == 1, "shared files: write an empty file");
            call = (ulong)Call(rs, "FileShare", (long)Str("e.dat")); RemoteStorage.Drain();
            sr = Result(call, 1307, 280);
            Check(sr != null && BitConverter.ToInt32(sr, 0) == 1 && BitConverter.ToUInt64(sr, 8) == H1 + 1, "an empty file can be shared");
            Check(BitConverter.ToInt32(Result((ulong)Call(rs, "UGCDownload", H(H1 + 1), 0), 1317, 296)!, 20) == 0 && Call(rs, "GetCachedUGCCount") == 2 && Call(rs, "GetCachedUGCHandle", 1) == H(H1 + 1), "an empty share is cached; handles are listed in ascending order");
            var longName = new string('é', 130);   // 260 UTF-8 bytes: cut to 259 bytes on a character boundary
            Check(Call(rs, "FileWrite", (long)N.Str(longName), (long)content, 3) == 1, "shared files: write the long name");
            call = (ulong)Call(rs, "FileShare", (long)N.Str(longName)); RemoteStorage.Drain();
            sr = Result(call, 1307, 280);
            Check(sr != null && BitConverter.ToInt32(sr, 0) == 1 && sr[16 + 258] == 0 && ShareName(sr) == new string('é', 129), "the echoed name is cut to 259 bytes on a character boundary");

            // another server: handles are only unique per server, the cache must not answer for it
            Srv.C.Server = B;
            Check(Call(rs, "GetCachedUGCCount") == 0 && Call(rs, "UGCRead", H(H1), (long)rb, 4, 0, 0) == -1 && Call(rs, "GetUGCDetails", H(H1), 0, 0, 0, 0) == 0, "a handle cached for one server is a miss for another");
            gets.Clear(); gate.Reset();
            var c1 = (ulong)Call(rs, "UGCDownload", H(H1), 0); var c2 = (ulong)Call(rs, "UGCDownload", H(H1), 0);
            pd = Buf(4); pe = Buf(4);
            Check(c1 != 0 && c2 != 0 && c1 != c2 && Call(rs, "GetUGCDownloadProgress", H(H1), (long)pd, (long)pe) == 1 && Marshal.ReadInt32(pd) == 0 && Marshal.ReadInt32(pe) == 0, "progress while the download runs: in progress, 0 / 0");
            Check(Call(rs, "GetUGCDetails", H(H1), 0, 0, 0, 0) == 0, "no details before the download finished");
            gate.Set(); RemoteStorage.Drain();
            var d1 = Result(c1, 1317, 296); var d2 = Result(c2, 1317, 296);
            Check(gets.Count == 1 && d1 != null && d2 != null && BitConverter.ToInt32(d1, 0) == 1 && BitConverter.ToInt32(d2, 0) == 1 && BitConverter.ToUInt64(d1, 288) == OtherOwner && BitConverter.ToUInt32(d1, 16) == 480 && DownloadName(d1) == "teams/logo.png", "two downloads of one handle send one GET and both complete with the server metadata");
            rb = Buf(32);
            Check(Call(rs, "UGCRead", H(H1), (long)rb, 10, 0, 0) == 10 && Marshal.ReadByte(rb, 9) == 10 && Call(rs, "GetCachedUGCCount") == 1, "the downloaded content is cached for this server");
            Srv.C.Server = A;
            gets.Clear();
            Check(BitConverter.ToInt32(Result((ulong)Call(rs, "UGCDownload", H(H1), 0), 1317, 296)!, 0) == 1 && gets.Count == 0, "back on the first server the cache still answers without a GET");

            // failures
            Check(Call(rs, "FileShare", (long)Str("none.png")) is var m && Result((ulong)m, 1307, 280) is { } nf && BitConverter.ToInt32(nf, 0) == 9 && BitConverter.ToUInt64(nf, 8) == ulong.MaxValue, "FileShare of a missing file completes FileNotFound with the invalid handle");
            File.WriteAllBytes(Path.Combine(remote, "big.bin"), new byte[(16 << 20) + 1]);
            var postsBefore = posts.Count;
            Check(Result((ulong)Call(rs, "FileShare", (long)Str("big.bin")), 1307, 280) is { } big && BitConverter.ToInt32(big, 0) == 25 && posts.Count == postsBefore, "a file over 16 MiB completes LimitExceeded without a request");
            Check(Call(rs, "FileShare", (long)Str("../x")) == 0 && Call(rs, "FileShare", 0) == 0, "FileShare with a bad name is the invalid call");
            foreach (var (status, want) in new[] { (0, 3), (413, 25), (400, 2), (500, 2) })
            {
                forced = () => (status, null);
                call = (ulong)Call(rs, "FileShare", (long)Str("teams/logo.png")); RemoteStorage.Drain();
                var fr = Result(call, 1307, 280);
                Check(fr != null && BitConverter.ToInt32(fr, 0) == want && BitConverter.ToUInt64(fr, 8) == ulong.MaxValue, "FileShare with HTTP " + status + " completes " + want);
            }
            foreach (var bad in new[] { "0", "18446744073709551615" })
            {
                forced = () => (200, J.Parse("{\"Handle\":" + bad + ",\"Result\":1}"));
                call = (ulong)Call(rs, "FileShare", (long)Str("teams/logo.png")); RemoteStorage.Drain();
                Check(Result(call, 1307, 280) is { } bh && BitConverter.ToInt32(bh, 0) == 2, "a server handle of " + bad + " completes Fail");
            }
            forced = null;
            Check(Call(rs, "UGCDownload", 0, 0) == 0 && Call(rs, "UGCDownload", H(ulong.MaxValue), 0) == 0, "UGCDownload of an invalid handle is the invalid call");
            var cnt = Call(rs, "GetCachedUGCCount");
            var u1 = (ulong)Call(rs, "UGCDownload", 31337, 0); RemoteStorage.Drain();
            Check(Result(u1, 1317, 296) is { } nh && BitConverter.ToInt32(nh, 0) == 9 && BitConverter.ToUInt64(nh, 8) == 31337 && BitConverter.ToInt32(nh, 20) == 0 && DownloadName(nh) == "", "UGCDownload of an unknown handle completes FileNotFound");
            fake[40000] = ("lie.bin", new byte[] { 1, 2, 3 }, "", 99);   // declared size differs from the content
            fake[40001] = ("sha.bin", new byte[] { 1, 2, 3 }, new string('0', 64), 3);   // declared hash differs from the content
            foreach (var bh in new ulong[] { 40000, 40001 })
            {
                var uc = (ulong)Call(rs, "UGCDownload", H(bh), 0); RemoteStorage.Drain();
                Check(Result(uc, 1317, 296) is { } lr && BitConverter.ToInt32(lr, 0) == 2 && Call(rs, "GetCachedUGCCount") == cnt, "a download whose size or hash disagrees with the content completes Fail and caches nothing (" + bh + ")");
            }
            RemoteStorage.Server = (method, path, body) => (0, null);
            var un = (ulong)Call(rs, "UGCDownload", 777, 0); RemoteStorage.Drain();
            Check(Result(un, 1317, 296) is { } ncn && BitConverter.ToInt32(ncn, 0) == 3, "UGCDownload without a server answer completes NoConnection");
        }
        finally { Srv.C.Server = oldServer; RemoteStorage.Server = oldHook; }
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
        Check(Call(user, "GetPlayerSteamLevel") == 7 && Call(user, "BIsPhoneVerified") == 1, "player level, phone verified");
        var ident = Marshal.StringToHGlobalAnsi("identity");
        Drain(false);
        var wh = Call(user, "GetAuthTicketForWebApi", (long)ident);
        var wcb = Enumerable.Range(0, 200).Select(_ => { Thread.Sleep(10); return Drain(false).FirstOrDefault(q => q.Id == 168); }).FirstOrDefault(q => q != null);
        Check(wh != 0 && wcb != null && wcb.Data.Length == 2572 && BitConverter.ToUInt32(wcb.Data, 0) == (uint)wh && BitConverter.ToInt32(wcb.Data, 4) == 1 && BitConverter.ToInt32(wcb.Data, 8) == 24
            && BitConverter.ToUInt32(wcb.Data, 12) == 20 && BitConverter.ToUInt64(wcb.Data, 24) == (Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId), "GetAuthTicketForWebApi returns a handle and posts GetTicketForWebApiResponse_t (168) with a 24 byte ticket holding the steam id at offset 12");
        Check(Call(user, "CancelAuthTicket", wh) == 0 && Call(user, "GetAuthTicketForWebApi", (long)ident) != wh, "the web api ticket handle can be cancelled and handles are unique");
        Marshal.FreeHGlobal(ident);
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

        SharedFiles(tmp);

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
        Check(Call(gso, "RequestUserGroupStatus", 1, 2) == 0 && Call(gso, "HandleIncomingPacket", 0, 0, 0, 0) == 0, "RequestUserGroupStatus / HandleIncomingPacket answer 0");
        Check(Call(Obj("SteamGameServer012", true), "GetPublicIP_old") == 0, "GetPublicIP_old returns the (not yet known) public address as a plain uint32");
    }
}
