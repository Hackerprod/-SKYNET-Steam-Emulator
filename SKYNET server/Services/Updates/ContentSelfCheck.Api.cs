using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

// Part of `--verify-client-updates`: the HTTP API through a real loopback server (see ContentSelfCheck.cs for the setup).
public static partial class ContentSelfCheck
{
    private sealed record Answer(int Status, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders, byte[] Body);

    private static bool gateFree(ContentService c) => c.Gate.Owner(570).Length == 0;

    private static void WaitReady(ContentService content, string what, Action<bool, string> check, string? differentFrom = null, int ms = 30000)
    {
        var sw = Stopwatch.StartNew();
        ContentSnapshot s;
        do
        {
            content.IndexThread(570)?.Join(50);
            s = content.GetSnapshot(570, forAdmin: false);
            if (s.State == "ready" && !s.Indexing && (differentFrom == null || s.ManifestId != differentFrom)) break;
            Thread.Sleep(20);
        }
        while (sw.ElapsedMilliseconds < ms);
        check(s.State == "ready" && (differentFrom == null || s.ManifestId != differentFrom), what);
    }

    // The copy is updated by something else (the Steam client): the published index describes the old build and must not be served as current.
    private static void RunStaleIndex(string work, Action<bool, string> check, GameUpdateSelfCheck.Rig rig, ContentService content, string serverCfg,
        Func<string, string?, string?, Action<HttpRequestMessage>?, Answer> send, Func<Answer, string> text)
    {
        Answer Info() => send("/api/updates/570/info", "tok-c", null, null);
        var current = content.GetSnapshot(570);
        var okInfo = text(Info());
        check(!current.OutOfDate && okInfo.Contains("\"state\":\"ready\"") && okInfo.Contains("\"indexStale\":false") && okInfo.Contains("\"manifestId\":\"" + current.ManifestId + "\""),
            "stale index: with the copy at the build the index was built from, info is ready and not marked stale");

        _installed = ("200", 7010);
        var stale = content.GetSnapshot(570);
        var staleInfo = text(Info());
        check(stale.OutOfDate && stale.State == "refreshing" && stale.InstalledBuildId == "200" && stale.InstalledClientVersion == 7010 && stale.BuildId == "100",
            "stale index: after the installed build changes the snapshot says the index is older, with both builds");
        check(staleInfo.Contains("\"state\":\"refreshing\"") && staleInfo.Contains("\"indexStale\":true") && staleInfo.Contains("\"manifestId\":\"\"") && !staleInfo.Contains(current.ManifestId, StringComparison.Ordinal)
              && staleInfo.Contains("\"buildId\":\"\"") && staleInfo.Contains("\"clientVersion\":0") && staleInfo.Contains("preparing the update") && !staleInfo.Contains("\"steam\""),
            "stale index: info withholds the old manifest id, build and sizes, says refreshing, indexStale and a plain message");
        var manifestNow = send($"/api/updates/570/manifest/{current.ManifestId}", "tok-c", null, null);
        var fileNow = send($"/api/updates/570/file?manifest={current.ManifestId}&path=" + Uri.EscapeDataString("game/dota/pak01_000.vpk"), "tok-c", "bytes=0-10", null);
        check(manifestNow.Status == 503 && fileNow.Status == 503 && !content.TryGetServing(570, out _, out _, out var servingState) && servingState == "refreshing",
            "stale index: the old manifest and its files answer 503 while it is older than the installed build");

        // Check on the admin page: a game open refuses it like any index, otherwise it starts by itself and a second request does not start another
        rig.Scan = new GameProcessScan(true, false);
        var refused = content.ReindexIfOutOfDate(570, Alice);
        check(refused != null && !refused.Accepted && refused.Message.Contains("open", StringComparison.Ordinal) && !content.GetSnapshot(570).Indexing && gateFree(content), "stale index: with a game open the automatic re-index is refused and nothing starts");
        rig.Scan = new GameProcessScan(false, false);
        File.AppendAllText(serverCfg, "after the steam update");
        var cfgLock = new FileStream(serverCfg, FileMode.Open, FileAccess.Read, FileShare.None);
        var started = content.ReindexIfOutOfDate(570, Alice);
        var second = content.ReindexIfOutOfDate(570, Alice);
        check(started is { Accepted: true } && second is { Accepted: false } && content.Gate.Owner(570) == ContentGate.Index, "stale index: Check starts the index by itself, and a second request does not start another");
        content.IndexThread(570)?.Join(20000);
        var failed = content.GetSnapshot(570);
        check(failed.OutOfDate && failed.State == "refreshing" && failed.LastIndexFailed && text(Info()).Contains("\"indexStale\":true") && gateFree(content),
            "stale index: a re-index that fails (a locked file) frees the gate and launchers stay without the old index");
        cfgLock.Dispose();
        var again = content.ReindexIfOutOfDate(570, Alice);
        check(again is { Accepted: true }, "stale index: the next Check starts it again");
        WaitReady(content, "stale index: the regenerated index is published and the state returns to ready", check, differentFrom: current.ManifestId);
        var fresh = content.GetSnapshot(570);
        var freshInfo = text(Info());
        check(!fresh.OutOfDate && fresh.BuildId == "200" && fresh.ClientVersion == 7010 && freshInfo.Contains("\"indexStale\":false") && freshInfo.Contains("\"buildId\":\"200\"") && freshInfo.Contains("\"manifestId\":\"" + fresh.ManifestId + "\""),
            "stale index: after regeneration info is normal again and carries the new build");
        check(content.ReindexIfOutOfDate(570, Alice) == null, "stale index: with the index current Check starts nothing");

        // an index of another build with no usable build ids falls back to the client version; none known at all is not stale
        var older = new ContentManifest(570, "0", 7000, "x", DateTime.UtcNow, new List<ContentFile>());
        check(ContentService.BuiltForAnotherBuild(older, "200", 7010) && !ContentService.BuiltForAnotherBuild(older, "200", 7000) && !ContentService.BuiltForAnotherBuild(older, "200", 0)
              && !ContentService.BuiltForAnotherBuild(new ContentManifest(570, "200", 0, "x", DateTime.UtcNow, new List<ContentFile>()), "200", 7010)
              && ContentService.BuiltForAnotherBuild(new ContentManifest(570, "200", 7010, "x", DateTime.UtcNow, new List<ContentFile>()), "201", 7010), "stale index: the build decides, the client version only when a build is unknown");

        // nothing was ever indexed: Check never starts a first index by itself
        var empty = new ContentService(Path.Combine(work, "stale-none"), new ContentOptions { IdentityCache = TimeSpan.Zero }, new ContentGate(), rig.Service, new RigProbe(rig), () => 0, _ => ("300", 7011, "x"));
        check(empty.ReindexIfOutOfDate(570, Alice) == null && !empty.GetSnapshot(570).OutOfDate && !empty.GetSnapshot(570).Indexing, "stale index: with no index published Check does not start a first one");
        _installed = ("100", 7007);
    }

    private static void RunApiCore(string work, Action<bool, string> check, GameUpdateSelfCheck.Rig rig, ContentService content, List<string> audit, string address, string root, byte[] pak)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) };
        Answer Send(string path, string? token, string? range = null, Action<HttpRequestMessage>? tweak = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (range != null) request.Headers.TryAddWithoutValidation("Range", range);
            tweak?.Invoke(request);
            using var response = client.SendAsync(request, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult();
            return new Answer((int)response.StatusCode, response.Headers, response.Content.Headers, response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
        }

        bool Header(Answer a, string name, string value) => (a.Headers.TryGetValues(name, out var v) || a.ContentHeaders.TryGetValues(name, out v)) && v.Contains(value);
        string Text(Answer a) => Encoding.UTF8.GetString(a.Body);
        string FileUrl(string id, string path) => $"/api/updates/570/file?manifest={id}&path={Uri.EscapeDataString(path)}";

        // before any index
        var unauth = Send("/api/updates/570/info", null);
        var bad = Send("/api/updates/570/info", "nope");
        var web = Send("/api/updates/570/info", "tok-web");
        var wrongApp = Send("/api/updates/570/info", "tok-480");
        var unknownGame = Send("/api/updates/999/info", "tok-999");
        var none = Send("/api/updates/570/info", "tok-a");
        var launcherInfo = Send("/api/updates/570/info", "tok-launcher");
        var dedicatedInfo = Send("/api/updates/570/info", "tok-dedicated");
        check(unauth.Status == 401 && bad.Status == 401 && web.Status == 403 && wrongApp.Status == 403 && unknownGame.Status == 404, "api: no token and an unknown token are 401; a web session and a session of another game are 403; a game that is not set up is 404");
        check(none.Status == 200 && Text(none).Contains("\"state\":\"unavailable\"") && Send("/api/updates/570/manifest/0000000000000000", "tok-a").Status == 503 && Send(FileUrl("0000000000000000", "a"), "tok-a", "bytes=0-1").Status == 503,
            "api: before the first index the state is unavailable and the manifest and file answer 503");

        check(launcherInfo.Status == 200 && dedicatedInfo.Status == 403, "api: the launcher session (no game of its own) may ask about the game it shows; a dedicated-server session may not");

        // an index with a game open needs a confirmation
        rig.Scan = new GameProcessScan(true, false);
        var refused = content.StartIndex(570, false, Alice);
        check(!refused.Accepted && refused.Message.Contains("open", StringComparison.Ordinal) && content.GetSnapshot(570).GameOpen, "index: with the game open the build is refused until the admin confirms");
        rig.Scan = new GameProcessScan(false, false);
        rig.Live = 1;
        check(!content.StartIndex(570, false, Alice).Accepted, "index: a running dedicated server counts as a game open");
        rig.Live = 0;
        var started = content.StartIndex(570, false, Alice);
        check(started.Accepted && !content.StartIndex(570, false, Alice).Accepted, "index: it starts on request and a second start while it runs is refused");
        WaitReady(content, "index: the first index finishes and the state becomes ready", check);

        var info = Send("/api/updates/570/info", "tok-a");
        var infoText = Text(info);
        var snapshot = content.GetSnapshot(570);
        check(info.Status == 200 && infoText.Contains("\"state\":\"ready\"") && infoText.Contains("\"chunkSize\":1048576") && infoText.Contains("\"chunkHash\":\"sha256\"") && infoText.Contains("\"clientVersion\":7007")
              && infoText.Contains("\"largestFileBytes\":" + (5 * Mib + 7)) && infoText.Contains("\"manifestId\":\"" + snapshot.ManifestId + "\"") && !infoText.Contains(work, StringComparison.OrdinalIgnoreCase) && !infoText.Contains(":\\", StringComparison.Ordinal),
            "api: info shows state, ids, sizes and chunk format and no server path");
        var id1 = snapshot.ManifestId;

        // Steam's state of the served build (the rig's index says build 100): published only from a complete file of exactly that build
        check(!infoText.Contains("\"steam\"", StringComparison.Ordinal), "api: info has no steam object while the server's copy is at another build than the one served");
        var steamAcfText = File.ReadAllText(rig.InnerAcf);
        var libraryAcfText = File.ReadAllText(rig.OuterAcf);
        File.WriteAllText(rig.InnerAcf, steamAcfText.Replace("\"buildid\"\t\t\"27105673\"", "\"buildid\"\t\t\"99\""));
        File.WriteAllText(rig.OuterAcf, libraryAcfText.Replace("\"buildid\"\t\t\"27133699\"", "\"buildid\"\t\t\"100\""));
        var withSteam = Text(Send("/api/updates/570/info", "tok-a"));
        using (var doc = System.Text.Json.JsonDocument.Parse(withSteam))
        {
            var st = doc.RootElement.TryGetProperty("steam", out var se) ? se : default;
            check(st.ValueKind == System.Text.Json.JsonValueKind.Object && st.GetProperty("buildId").GetString() == "100" && st.GetProperty("targetBuildId").GetString() == "0" && st.GetProperty("stateFlags").GetInt32() == 4
                  && st.GetProperty("depots").GetArrayLength() == 9 && st.GetProperty("depots")[0].GetProperty("id").GetString() == "373301" && st.GetProperty("sizeOnDisk").GetInt64() > 0
                  && !withSteam.Contains(work, StringComparison.OrdinalIgnoreCase) && !withSteam.Contains("LauncherPath", StringComparison.OrdinalIgnoreCase) && !withSteam.Contains("steamcmd", StringComparison.OrdinalIgnoreCase) && !withSteam.Contains("LastOwner", StringComparison.OrdinalIgnoreCase),
                "api: info publishes steam {buildId, targetBuildId 0, stateFlags 4, sizeOnDisk, depots} from the Steam-written file of the served build, with no path or owner");
        }

        File.WriteAllText(rig.OuterAcf, libraryAcfText.Replace("\"buildid\"\t\t\"27133699\"", "\"buildid\"\t\t\"100\"").Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1026\""));
        check(!Text(Send("/api/updates/570/info", "tok-a")).Contains("\"steam\"", StringComparison.Ordinal), "api: an incomplete library file (StateFlags other than 4) is not published");

        // steamcmd's own file, served build 100: published only when its depots are the ones Steam published for that build
        File.Delete(rig.OuterAcf);
        var staleAcf = File.ReadAllText(GameUpdateSelfCheck.FixturePath("appmanifest_570_inner_stale.acf")).Replace("27133699", "100");
        File.WriteAllText(rig.InnerAcf, staleAcf);
        GameUpdateService.TryParseDepots(File.ReadAllText(GameUpdateSelfCheck.FixturePath("app_info_print_570.txt")), out var publishedDepots);
        var memory = rig.Store.Load(570);
        memory.RecordDepots(100, publishedDepots);
        rig.Store.Save(memory);
        check(!Text(Send("/api/updates/570/info", "tok-a")).Contains("\"steam\"", StringComparison.Ordinal), "api: steamcmd's file with depots left on older versions is not published");
        File.WriteAllText(rig.InnerAcf, staleAcf.Replace("3281666953747398678", "2413546771360826515").Replace("443355196242674265", "4237566417662607732").Replace("8076990874796642953", "4953154169869189936"));
        check(Text(Send("/api/updates/570/info", "tok-a")).Contains("\"steam\":{\"buildId\":\"100\"", StringComparison.Ordinal), "api: steamcmd's file whose depots all match what Steam published for that build is published");
        memory.DepotHistory.Clear();
        rig.Store.Save(memory);
        check(!Text(Send("/api/updates/570/info", "tok-a")).Contains("\"steam\"", StringComparison.Ordinal), "api: without a snapshot of the build steamcmd's file is not published (nothing to compare)");
        File.WriteAllText(rig.InnerAcf, steamAcfText);
        File.WriteAllText(rig.OuterAcf, libraryAcfText);

        // manifest
        var manifestAnswer = Send($"/api/updates/570/manifest/{id1}", "tok-a");
        var etag = manifestAnswer.Headers.ETag?.Tag;
        ContentManifest? served = null;
        var parsed = Header(manifestAnswer, "Content-Encoding", "gzip") && ContentManifest.TryParseGzip(manifestAnswer.Body, 1L << 28, out served, out _) && served != null && served.ManifestId == id1;
        var cond = Send($"/api/updates/570/manifest/{id1}", "tok-a", tweak: r => r.Headers.TryAddWithoutValidation("If-None-Match", etag));
        check(manifestAnswer.Status == 200 && parsed && etag == "\"" + id1 + "\"" && cond.Status == 304, "api: the manifest is served gzipped with its id as ETag and If-None-Match answers 304");
        var paths = served!.Files.Select(f => f.Path).ToList();
        check(paths.Contains("game/dota/pak01_000.vpk") && paths.Contains("game/dota/cfg/server.cfg") && paths.All(p => !p.Contains("user_x") && !p.Contains("SKYNET") && !p.Contains("skynet_ws") && !p.StartsWith("steamapps", StringComparison.Ordinal)),
            "api: the published manifest holds the game files and none of the excluded ones");
        check(Send("/api/updates/570/manifest/ffffffffffffffff", "tok-a").Status == 404 && Send($"/api/updates/570/manifest/{id1}", null).Status == 401, "api: another manifest id is 404 and the manifest needs a session");
        check(Send("/api/updates/570/files", "tok-a").Status == 404 && Send("/api/updates/570/manifest", "tok-a").Status == 404 && Send("/api/updates/570/list", "tok-a").Status == 404 && Send("/api/updates/570/file", "tok-a", "bytes=0-1").Status == 400,
            "api: there is no listing endpoint, and a file request without manifest and path is 400");

        // ranges
        const string Pak = "game/dota/pak01_000.vpk";
        check(Send(FileUrl(id1, Pak), "tok-a").Status == 400, "file: a request without Range is 400");
        var first = Send(FileUrl(id1, Pak), "tok-a", $"bytes=0-{Mib - 1}");
        check(first.Status == 206 && first.Body.AsSpan().SequenceEqual(pak.AsSpan(0, (int)Mib)) && Header(first, "Content-Range", $"bytes 0-{Mib - 1}/{pak.Length}") && Header(first, "X-Content-Manifest", id1)
              && first.Headers.ETag?.Tag == "\"" + served.ByPath[Pak].HashHex + "\"", "file: the first chunk is exactly the first MiB with Content-Range, manifest id and the file hash as ETag");
        var middle = Send(FileUrl(id1, Pak), "tok-a", $"bytes={2 * Mib}-{3 * Mib - 1}");
        check(middle.Status == 206 && middle.Body.AsSpan().SequenceEqual(pak.AsSpan((int)(2 * Mib), (int)Mib)), "file: a middle chunk is exact");
        var lastStart = 5 * Mib;
        var last = Send(FileUrl(id1, Pak), "tok-a", $"bytes={lastStart}-{pak.Length + 500}");
        check(last.Status == 206 && last.Body.Length == 7 && last.Body.AsSpan().SequenceEqual(pak.AsSpan((int)lastStart)) && Header(last, "Content-Range", $"bytes {lastStart}-{pak.Length - 1}/{pak.Length}"), "file: the short last chunk is exact and a range past the end is cut to the file");
        var openEnd = Send(FileUrl(id1, Pak), "tok-a", $"bytes={pak.Length - 3}-");
        check(openEnd.Status == 206 && openEnd.Body.AsSpan().SequenceEqual(pak.AsSpan(pak.Length - 3)), "file: an open-ended range reads to the end");
        var beyond = Send(FileUrl(id1, Pak), "tok-a", $"bytes={pak.Length}-{pak.Length + 5}");
        check(beyond.Status == 416 && Header(beyond, "Content-Range", $"bytes */{pak.Length}"), "file: a range starting at the end is 416 with the size");
        check(Send(FileUrl(id1, Pak), "tok-a", "bytes=0-1,5-6").Status == 400 && Send(FileUrl(id1, Pak), "tok-a", "bytes=-5").Status == 400 && Send(FileUrl(id1, Pak), "tok-a", "items=0-5").Status == 400
              && Send(FileUrl(id1, Pak), "tok-a", "bytes=9-3").Status == 416 && Send(FileUrl(id1, Pak), "tok-a", "bytes=a-b").Status == 400, "file: multi-range, suffix, a foreign unit and a non-numeric range are 400; a reversed range is 416");
        // huge numbers in Range: no overflow, an open range to the end, or 416 past the end
        var hugeEnd = Send(FileUrl(id1, Pak), "tok-a", "bytes=0-99999999999999999999");
        var hugeEnd2 = Send(FileUrl(id1, Pak), "tok-a", "bytes=5-" + new string('9', 35));
        var hugeStart = Send(FileUrl(id1, Pak), "tok-a", "bytes=99999999999999999999-");
        var maxStart = Send(FileUrl(id1, Pak), "tok-a", "bytes=9223372036854775807-9223372036854775807");
        check(hugeEnd.Status == 206 && hugeEnd.Body.AsSpan().SequenceEqual(pak) && hugeEnd2.Status == 206 && hugeEnd2.Body.AsSpan().SequenceEqual(pak.AsSpan(5)) && hugeStart.Status == 416 && maxStart.Status == 416,
            "file: bytes=0-99999999999999999999 is an open range to the end (206), a huge start is 416");
        var huge = ContentClientApi.TryParseRange("bytes=9223372036854775800-", long.MaxValue, out var hs, out var he, out _) && hs == 9223372036854775800 && he == long.MaxValue - 1
                   && ContentClientApi.TryParseRange("bytes=0-", long.MaxValue, out hs, out he, out _) && he == ContentClientApi.MaxRangeBytes - 1
                   && ContentClientApi.TryParseRange("bytes=9223372036854775000-99999999999999999999", long.MaxValue, out hs, out he, out _) && he - hs + 1 <= ContentClientApi.MaxRangeBytes && he >= hs;
        check(huge, "file: start + the request cap never overflows, even for files near the largest size");

        check(Send(FileUrl(id1, "game/dota/empty.txt"), "tok-a", "bytes=0-0").Status == 416, "file: any range of an empty file is 416");

        // traversal and keys
        var hostile = new[] { "../../etc/passwd", "..\\..\\Windows\\win.ini", "C:\\Windows\\win.ini", "/etc/passwd", "game/dota/../dota/pak01_000.vpk", "GAME/DOTA/PAK01_000.VPK", "game/dota/pak01_000.vpk ", "game/dota/pak01_000.vpk::$DATA",
            "game/dota/cfg/user_x.cfg", "game/bin/win64/SKYNET/steam_api.ini", "game/bin/win64/SKYNET_shadow.dll", "steamapps/appmanifest_570.acf", "%2e%2e/x", "game//dota/pak01_000.vpk", "\\\\?\\C:\\Windows\\win.ini", "nul", "" };
        var leaked = hostile.Where(h => Send(FileUrl(id1, h), "tok-a", "bytes=0-10").Status != 404).ToList();
        check(leaked.Count == 0, $"file: {hostile.Length} hostile or non-manifest paths (.., absolute, wrong case, trailing space, stream, excluded files) are all 404" + (leaked.Count > 0 ? " (served: " + string.Join("|", leaked) + ")" : string.Empty));
        check(Send($"/api/updates/570/file?manifest={id1}&path=a&path=b", "tok-a", "bytes=0-1").Status == 400 && Send(FileUrl(id1, Pak) + "&manifest=" + id1, "tok-a", "bytes=0-1").Status == 400, "file: repeated query parameters are 400");

        // per-minute budget
        var limited = 0;
        for (var i = 0; i < 62; i++) if (Send("/api/updates/570/info", "tok-rate").Status == 429) limited++;
        check(limited == 2, "api: info and manifest calls are limited per token and minute (429 after 60)");

        // a changed file on disk is 409 and asks for one background re-index
        var serverCfg = Path.Combine(root, "game", "dota", "cfg", "server.cfg");
        var auditBefore = audit.Count(a => a.StartsWith("game.index.done", StringComparison.Ordinal));
        File.AppendAllText(serverCfg, "changed");
        var drifted = Send(FileUrl(id1, "game/dota/cfg/server.cfg"), "tok-a", "bytes=0-5");
        check(drifted.Status == 409, "file: a file whose size or time no longer matches the manifest is 409");
        WaitReady(content, "file: the 409 schedules a re-index and the new manifest is published", check, differentFrom: id1);
        var id2 = content.GetSnapshot(570).ManifestId;
        File.AppendAllText(serverCfg, "again");
        Send(FileUrl(id2, "game/dota/cfg/server.cfg"), "tok-a", "bytes=0-5");
        Thread.Sleep(300);
        content.IndexThread(570)?.Join(5000);
        check(audit.Count(a => a.StartsWith("game.index.done", StringComparison.Ordinal)) - auditBefore == 1 && content.GetSnapshot(570).ManifestId == id2, "file: a second drift within five minutes does not start another re-index");
        check(content.StartIndex(570, false, Alice).Accepted, "index: the admin can rebuild at any time");
        WaitReady(content, "index: the rebuild publishes the current content", check, differentFrom: id2);
        var id3 = content.GetSnapshot(570).ManifestId;
        var oldFile = Send(FileUrl(id1, Pak), "tok-a", "bytes=0-10");
        check(oldFile.Status == 410 && Text(oldFile).Contains(id3) && Send($"/api/updates/570/manifest/{id1}", "tok-a").Status == 404 && Send(FileUrl(id3, Pak), "tok-a", "bytes=0-10").Status == 206,
            "file: a request for an older manifest id is 410 with the current id; the new id serves");

        // a failed re-index keeps the published manifest serving (ready with a warning); with no manifest it is an error
        File.AppendAllText(serverCfg, "locked change");
        var content2 = new ContentService(Path.Combine(work, "content2data"), new ContentOptions { ProbeCache = TimeSpan.Zero }, new ContentGate(), rig.Service, new RigProbe(rig), () => 0, _ => ("100", 7007, "x"));
        using (var locked = new FileStream(serverCfg, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            check(content.StartIndex(570, false, Alice).Accepted, "index: a re-index starts while a file is locked");
            content.IndexThread(570)?.Join(20000);
            var failed = content.GetSnapshot(570);
            var infoFailed = Text(Send("/api/updates/570/info", "tok-a"));
            check(failed.State == "ready" && failed.LastIndexFailed && failed.ManifestId == id3 && failed.Message.Contains("failed", StringComparison.Ordinal) && !failed.Message.Contains(work, StringComparison.OrdinalIgnoreCase)
                  && infoFailed.Contains("\"state\":\"ready\"") && infoFailed.Contains("last index failed", StringComparison.Ordinal), "index: a failed re-index leaves the state ready with a 'last index failed' notice and the previous manifest published");
            check(Send(FileUrl(id3, Pak), "tok-a", "bytes=0-10").Status == 206 && Send($"/api/updates/570/manifest/{id3}", "tok-a").Status == 200, "index: the previous manifest keeps serving after a failed re-index");
            check(content2.StartIndex(570, false, Alice).Accepted, "index: a first index also starts while the file is locked");
            content2.IndexThread(570)?.Join(20000);
            check(content2.GetSnapshot(570, forAdmin: false).State == "error" && !content2.TryGetServing(570, out _, out _, out _) && gateFree(content2), "index: with no manifest ever, a failed index is an error, serves nothing and frees the gate");
        }

        check(content.StartIndex(570, false, Alice).Accepted, "index: after the failure a new index can be started");
        WaitReady(content, "index: the retry publishes a new manifest and clears the notice", check, differentFrom: id3);
        check(!content.GetSnapshot(570).LastIndexFailed, "index: the failure notice is gone after a successful index");
        id3 = content.GetSnapshot(570).ManifestId;

        // a damaged current.json counts as "no manifest" and a new index can be built
        var damaged = new (string Name, string Json)[]
        {
            ("null id", "{\"ManifestId\":null}"), ("json null", "null"), ("truncated", "{\"Manifes"), ("not hex", "{\"ManifestId\":\"zzzzzzzzzzzzzzzz\"}"),
            ("missing gz", "{\"ManifestId\":\"0123456789abcdef\"}"), ("garbage gz", "{\"ManifestId\":\"fedcba9876543210\"}"), ("wrong type", "{\"ManifestId\":5,\"DurationSeconds\":\"x\"}")
        };
        var badLoads = 0;
        var dn = 0;
        foreach (var (name, body) in damaged)
        {
            var dataDir = Path.Combine(work, "damaged" + dn++);
            Directory.CreateDirectory(Path.Combine(dataDir, "updates", "570"));
            File.WriteAllText(Path.Combine(dataDir, "updates", "570", "current.json"), body);
            File.WriteAllText(Path.Combine(dataDir, "updates", "570", "manifest-fedcba9876543210.json.gz"), "not gzip");
            var svc = new ContentService(dataDir, new ContentOptions { ProbeCache = TimeSpan.Zero }, new ContentGate(), rig.Service, new RigProbe(rig), () => 0, _ => ("100", 7007, "x"));
            try
            {
                var s = svc.GetSnapshot(570, forAdmin: false);
                if (s.State != "unavailable" || s.Published || svc.TryGetServing(570, out _, out _, out _)) badLoads++;
            }
            catch (Exception) { badLoads++; }
        }

        check(badLoads == 0, $"load: {damaged.Length} damaged current.json files (null fields, JSON null, truncated, non-hex id, missing or garbage manifest, wrong types) read as 'no manifest' without an exception");
        var healedSvc = new ContentService(Path.Combine(work, "damaged0"), new ContentOptions { ProbeCache = TimeSpan.Zero }, new ContentGate(), rig.Service, new RigProbe(rig), () => 0, _ => ("100", 7007, "x"));
        check(healedSvc.StartIndex(570, false, Alice).Accepted, "load: after a damaged current.json an index can be built on request");
        healedSvc.IndexThread(570)?.Join(30000);
        check(healedSvc.GetSnapshot(570, forAdmin: false).State == "ready", "load: and it ends ready");

        // ranges above 4 GiB and the per-request cap, on a sparse file
        var bigPath = Path.Combine(root, "game", "dota", "big.bin");
        var bigOk = false;
        var bigStart = 4L * 1024 * Mib;
        var bigSize = bigStart + 2 * Mib;
        try
        {
            using var fs = new FileStream(bigPath, FileMode.Create, FileAccess.ReadWrite);
            if (MakeSparse(fs))
            {
                fs.SetLength(bigSize);
                fs.Seek(bigStart + 5, SeekOrigin.Begin);
                fs.Write(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                bigOk = true;
            }
        }
        catch (IOException) { bigOk = false; }

        ContentManifest? withBig = null;
        if (bigOk)
        {
            var bigInfo = new FileInfo(bigPath);
            var files = served.Files.Where(f => f.Path != "game/dota/big.bin").ToList();
            files.Add(new ContentFile("game/dota/big.bin", bigInfo.Length, bigInfo.LastWriteTimeUtc.Ticks, 0, new byte[ContentHasher.ChunkCount(bigInfo.Length) * 32]));
            withBig = new ContentManifest(570, "100", 7007, "x", DateTime.UtcNow, files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList());
            content.PublishForTest(570, withBig);
            var tail = Send(FileUrl(withBig.ManifestId, "game/dota/big.bin"), "tok-a", $"bytes={bigStart}-{bigStart + 15}");
            check(tail.Status == 206 && tail.Body.Length == 16 && tail.Body.AsSpan(5, 8).SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }) && Header(tail, "Content-Range", $"bytes {bigStart}-{bigStart + 15}/{bigSize}"),
                "file: a range above 4 GiB of a sparse file is exact");
        }
        else
        {
            check(true, "file: the 4 GiB range check was skipped (no sparse files on this volume)");
        }

        if (bigOk && withBig != null)
        {
            var bigUrl = FileUrl(withBig.ManifestId, "game/dota/big.bin");
            HttpResponseMessage Open(string token, string range, out int status)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, bigUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.TryAddWithoutValidation("Range", range);
                var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                status = (int)response.StatusCode;
                return response;
            }

            using var held1 = Open("tok-a", "bytes=0-", out var s1);
            check(s1 == 206 && held1.Content.Headers.ContentLength == ContentClientApi.MaxRangeBytes, "file: a range with no end is cut to the 16 MiB request cap");
            var sameToken = Send(bigUrl, "tok-a", "bytes=0-10");
            using var held2 = Open("tok-b", "bytes=0-", out var s2);
            var third = Send(bigUrl, "tok-c", "bytes=0-10");
            check(sameToken.Status == 429 && Header(sameToken, "Retry-After", "5") && s2 == 206 && third.Status == 429, "file: one stream per token and two in total; the extra ones are 429 with Retry-After");

            // taken over by an update mid-transfer: the open stream is cut
            var received = 0L;
            var cut = false;
            try
            {
                using var body = held1.Content.ReadAsStream();
                var buffer = new byte[64 * 1024];
                received += body.Read(buffer, 0, buffer.Length);
                var update = rig.Service.StartUpdate(570, false, Alice);
                check(update.Accepted, "update: it starts while clients are downloading");
                while (true)
                {
                    var n = body.Read(buffer, 0, buffer.Length);
                    if (n <= 0) break;
                    received += n;
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or ObjectDisposedException) { cut = true; }

            cut |= received < ContentClientApi.MaxRangeBytes;
            check(cut, "file: when an update takes over the folder an open transfer is cut short instead of finishing");
            held1.Dispose();
            held2.Dispose();

            // refreshing from the first byte
            var refreshingInfo = Send("/api/updates/570/info", "tok-a");
            var manifestDuring = Send($"/api/updates/570/manifest/{withBig.ManifestId}", "tok-a");
            var fileDuring = Send(bigUrl, "tok-a", "bytes=0-10");
            check(Text(refreshingInfo).Contains("\"state\":\"refreshing\"") && manifestDuring.Status == 503 && Header(manifestDuring, "Retry-After", "30") && fileDuring.Status == 503 && Header(fileDuring, "Retry-After", "30"),
                "refreshing: while an update runs the state is refreshing and the manifest and files answer 503 with Retry-After");
            check(!content.StartIndex(570, true, Alice).Accepted && content.GetSnapshot(570).UpdateRunning, "refreshing: the index cannot start while the update runs");
            File.Delete(bigPath);
            File.AppendAllText(serverCfg, "patched by the update");
            rig.Runner.Lines("Success! App '570' fully installed.");
            rig.Runner.Finish(0);
            check(rig.Idle(), "refreshing: the fake update finishes");
            WaitReady(content, "refreshing: after a successful update the index is rebuilt by itself and the state returns to ready with a new id", check, differentFrom: withBig.ManifestId);
            var id4 = content.GetSnapshot(570).ManifestId;
            check(Send(bigUrl, "tok-a", "bytes=0-10").Status == 410 && Send(FileUrl(id4, Pak), "tok-a", "bytes=0-10").Status == 206, "refreshing: ids from before the update are 410, the new one serves");
        }
        else
        {
            check(true, "file: concurrency and takeover checks skipped (no sparse file)");
        }

        RunStaleIndex(work, check, rig, content, serverCfg, Send, Text);

        // the stream limit depends on a game being open
        rig.Scan = new GameProcessScan(true, false);
        check(content.GlobalStreamLimit(570) == 1, "limits: with the game open only one file stream is allowed in total");
        rig.Scan = new GameProcessScan(false, false);
        check(content.GlobalStreamLimit(570) == 2, "limits: with no game open two streams are allowed");

        var owner = new ContentGate();
        check(owner.TryEnter(1, ContentGate.Index) && !owner.TryEnter(1, ContentGate.Update) && owner.TryEnter(2, ContentGate.Update) && owner.Owner(1) == ContentGate.Index && owner.Owner(3) == string.Empty, "gate: one owner per game at a time");
        owner.Exit(1, ContentGate.Update);
        check(owner.Owner(1) == ContentGate.Index, "gate: only the owner releases it");

        // a Steam appmanifest next to a client's folder is never content
        check(ContentExclusions.IsExcluded("steamapps/appmanifest_570.acf"), "managed install: a Steam appmanifest is never part of the content (the launcher treats such an install as check-only)");

        var json = System.Text.Json.JsonSerializer.Serialize(content.GetSnapshot(570));
        check(!json.Contains(work, StringComparison.OrdinalIgnoreCase) && !json.Contains(":\\", StringComparison.Ordinal), "snapshot: the admin status JSON holds no absolute path");
    }
}
