using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Models;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Part of `--verify-workshop`: the client-facing endpoints (query, package, preview) over a real loopback HTTP server on a free port.
public sealed partial class SteamApiStateService
{
    private static void RunWorkshopHttpChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, SteamApiStateService service, WorkshopImportService import, string work, Action<bool, string> check)
    {
        long clock = 1_000_000;
        var limiter = new WorkshopRateLimiter(() => Interlocked.Read(ref clock));
        void NewMinute() => Interlocked.Add(ref clock, 61_000);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(service);
        builder.Services.AddSingleton(storage);
        builder.Services.AddSingleton(limiter);
        var app = builder.Build();
        WorkshopClientApi.Map(app.MapGroup("/api"), app);
        app.Start();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            RunWorkshopHttpChecksCore(factory, storage, service, import, work, check, address, NewMinute);
        }
        finally
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private sealed record HttpAnswer(int Status, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders, byte[] Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }

    private static void RunWorkshopHttpChecksCore(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, SteamApiStateService service, WorkshopImportService import,
        string work, Action<bool, string> check, string address, Action newMinute)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) };
        HttpAnswer Send(string path, string? token = null, Action<HttpRequestMessage>? tweak = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            tweak?.Invoke(request);
            using var response = client.SendAsync(request, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult();
            return new HttpAnswer((int)response.StatusCode, response.Headers, response.Content.Headers, response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
        }

        // ---- accounts and sessions -------------------------------------------------------------------
        string Session(string name, uint app = 570, string role = "client")
        {
            var web = service.RegisterWeb(name, "pw", "10.1.0.1")!;
            var token = "tok-" + name;
            lock (service._sync)
            {
                service._sessions[token] = new ApiSession { AccessToken = token, SteamId = web.User.SteamId, AppId = app, ProcessRole = role, ClientInstanceId = "i-" + name, LastSeenUtc = DateTime.UtcNow };
            }

            return token;
        }

        ulong IdOf(string token) { lock (service._sync) return service._sessions[token].SteamId; }
        var tokA = Session("hc_alice");
        var tokC = Session("hc_carol");
        var tokDed = Session("hc_ded", role: "dedicated");
        var tokWeb = Session("hc_web", role: "web");
        var tok480 = Session("hc_480", app: 480);
        var aliceSteamId = IdOf(tokA);
        var accountA = aliceSteamId - SteamIdBase;
        var accountC = IdOf(tokC) - SteamIdBase;

        // ---- fixtures -------------------------------------------------------------------------------
        var fx = Path.Combine(work, "http-fixture");
        Directory.CreateDirectory(fx);
        File.WriteAllText(Path.Combine(fx, "hero_selection.lua"), "function Think() end");
        static byte[] Png() { var b = MakePng(16, 16, 80); b[40] = 7; return b; }
        static byte[] Jpg() { var b = MakeJpeg(16, 16, 80); b[70] = 9; return b; }
        const ulong A = 6_100_001, B = 6_100_002, C = 6_100_003, G = 6_100_007, Hidden = 6_100_004, Banned = 6_100_005, ClientRow = 6_100_090;
        void Hosted(ulong id, string title, string tags, uint updated, uint created, uint votesUp, byte[]? preview)
        {
            var r = import.ImportFolder(fx, new WorkshopImportRequest { PublishedFileId = id, Title = title, Tags = tags, TimeUpdated = updated, Preview = preview });
            if (!r.Success) throw new InvalidOperationException("fixture import failed: " + r.Message);
            SetHostedRow(factory, id, row => { row.Visibility = WorkshopConstants.VisibilityPublic; row.TimeCreated = created; row.VotesUp = votesUp; row.Description = "desc of " + title; });
        }

        Hosted(A, "ZZQX Alpha", "Fun, Heroes", 1000, 100, 5, Png());
        Hosted(B, "ZZQX beta", "", 2000, 300, 5, Jpg());
        Hosted(C, "ZZQX Gamma", "", 2000, 200, 9, null);
        Hosted(G, "ZZQX 100%_done", "", 3000, 50, 0, null);
        Hosted(Hidden, "ZZQX Hidden", "", 5000, 1, 99, Png());
        SetHostedRow(factory, Hidden, r => r.Visibility = WorkshopConstants.VisibilityPrivate);
        Hosted(Banned, "ZZQX Banned", "", 5000, 1, 99, Png());
        SetHostedRow(factory, Banned, r => r.Banned = true);
        service.PutWorkshopItem(tokA, ClientRow, new ApiWorkshopItem { Title = "ZZQX Client row", Tags = "Mine" });

        ulong packageId = A;
        if (Directory.Exists(RealItemFolder))
        {
            var real = import.ImportFolder(RealItemFolder, new WorkshopImportRequest { PublishedFileId = RealItemId, Title = "Ranked Matchmaking AI", TimeUpdated = 1_700_000_000 });
            check(real.Success, "http: the real item 855965029 imports through the P1a service" + (real.Success ? string.Empty : " (" + real.Message + ")"));
            if (real.Success)
            {
                SetHostedRow(factory, RealItemId, r => { r.Visibility = WorkshopConstants.VisibilityPublic; r.License = "GPL-3.0"; });
                packageId = RealItemId;
            }
        }
        else
        {
            check(true, "http: real item SKIPPED (folder not found), the package checks use a small fixture");
        }

        check(Send("/api/workshop/query").Status == 401 && Send("/api/workshop/items/" + A + "/package").Status == 401, "http: no token -> 401 on query and package");
        check(Send("/api/workshop/query", "nope").Status == 401 && Send("/api/workshop/items/" + A + "/package?rev=1", "Bearer x").Status == 401, "http: an invalid token -> 401");
        check(Send("/api/workshop/query", tokDed).Status == 403 && Send("/api/workshop/items/" + A + "/package?rev=1", tokDed).Status == 403, "http: a dedicated-server session is refused (403) on query and package");
        check(Send("/api/workshop/query", tokWeb).Status == 403 && Send("/api/workshop/query", tok480).Status == 403, "http: web sessions and sessions of another app are refused (403)");

        // ---- query: shape -----------------------------------------------------------------------------
        newMinute();
        var all = Send("/api/workshop/query?q=ZZQX", tokA);
        check(all.Status == 200 && all.Json.GetProperty("total").GetInt32() == 4 && all.Json.GetProperty("items").GetArrayLength() == 4, "http: query (default) lists the 4 public hosted fixtures, not hidden/banned/client rows");
        static string Titles(HttpAnswer a) => string.Join("|", a.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!.Replace("ZZQX ", "")));
        check(Titles(all) == "Gamma|beta|Alpha|100%_done", "http: served order = votes up desc, last update desc, title, id (got " + Titles(all) + ")");
        var first = all.Json.GetProperty("items")[2]; // Alpha
        var names = first.EnumerateObject().Select(p => p.Name).ToList();
        check(!names.Contains("banned") && !names.Contains("score") && names.Contains("votesUp") && names.Contains("votesDown") && names.Contains("steamSnapshotAt") && names.Contains("steamTimeUpdated") && names.Contains("subscriptions") && names.Contains("favorited") && names.Contains("views") && names.Contains("package") && names.Contains("tagList"),
            "http: the DTO has the read-only Steam snapshot fields and no banned/score fields");
        var package = first.GetProperty("package");
        var rowA = GetRow(factory, A);
        check(first.GetProperty("publishedFileId").GetUInt64() == A && package.GetProperty("sha256").GetString() == rowA.ContentSha256 && package.GetProperty("revision").GetInt32() == rowA.Revision && package.GetProperty("size").GetInt64() == rowA.FileSize && package.GetProperty("files").GetInt32() == rowA.FileCount,
            "http: package size/hash/revision/files come from the row");
        check(first.GetProperty("timeUpdated").GetUInt32() == 1000 && first.GetProperty("timeCreated").GetUInt32() == 100 && first.GetProperty("votesUp").GetUInt32() == 5 && first.GetProperty("votesDown").GetUInt32() == 0, "http: times are unix seconds, votes come from the row");
        var tagList = first.GetProperty("tagList").EnumerateArray().Select(t => t.GetString()).ToList();
        check(tagList.Contains("Bot Script") && tagList.Contains("Fun") && tagList.Contains("Heroes") && !tagList.Contains("botscript"), "http: tag list = stored tags + implicit 'Bot Script', without the internal kind marker");
        var previewUrl = first.GetProperty("previewUrl").GetString()!;
        check(previewUrl == $"/api/workshop/items/{A}/preview?rev={rowA.Revision}&m={rowA.MetaRev}" && !previewUrl.Contains("token", StringComparison.OrdinalIgnoreCase) && all.Json.GetProperty("items")[0].GetProperty("previewUrl").GetString() != string.Empty, "http: the preview url has no token and is never empty for a hosted item");
        check(first.GetProperty("stats").EnumerateObject().Count() == 13, "http: stats 0..12 present");

        // ---- query: sorting ---------------------------------------------------------------------------
        string Order(string query) => Titles(Send("/api/workshop/query?q=ZZQX&" + query, tokA));
        check(Order("sort=10") == "Gamma|beta|Alpha|100%_done" && Order("sort=0") == Order("sort=10"), "http: sort 10 and 0 (votes up desc, then update) give the served order");
        check(Order("sort=19") == "100%_done|beta|Gamma|Alpha", "http: sort 19 = last update desc, title, id (got " + Order("sort=19") + ")");
        check(Order("sort=1") == "beta|Gamma|Alpha|100%_done", "http: sort 1 = created desc");
        check(Order("sort=9") == "100%_done|beta|Alpha|Gamma", "http: sort 9 = votes up ascending (got " + Order("sort=9") + ")");
        service.SubscribeWorkshopItem(tokA, A); service.SubscribeWorkshopItem(tokC, A); service.SubscribeWorkshopItem(tokA, G);
        check(Order("sort=12") == "Alpha|100%_done|Gamma|beta", "http: sort 12 = subscribers desc (local count while no Steam snapshot), then the served order (got " + Order("sort=12") + ")");
        var afterSubscribe = Send("/api/workshop/query?q=ZZQX&sort=12", tokA).Json.GetProperty("items")[0];
        check(afterSubscribe.GetProperty("subscribers").GetInt32() == 2 && afterSubscribe.GetProperty("stats").GetProperty("0").GetInt64() == 2 && afterSubscribe.GetProperty("stats").GetProperty("3").GetInt64() == 2, "http: subscribers count and stats 0/3 follow the subscriptions");
        service.UnsubscribeWorkshopItem(tokC, A);
        check(Send("/api/workshop/query?q=ZZQX&sort=12", tokA).Json.GetProperty("items")[0].GetProperty("subscribers").GetInt32() == 1, "http: subscribers drop after an unsubscribe");
        check(Order("sort=3") == Order("sort=12") && Order("sort=999") == Order("sort=12") && Order("sort=11") == Order("sort=12"), "http: trend, text-search and unknown sort codes fall back to subscribers desc");

        // ---- query: paging ----------------------------------------------------------------------------
        var p1 = Send("/api/workshop/query?q=ZZQX&pageSize=3", tokA);
        var cursor = p1.Json.GetProperty("nextCursor").GetString()!;
        var p2 = Send("/api/workshop/query?q=ZZQX&pageSize=3&cursor=" + Uri.EscapeDataString(cursor), tokA);
        check(p1.Json.GetProperty("items").GetArrayLength() == 3 && cursor.Length > 0 && p2.Json.GetProperty("items").GetArrayLength() == 1 && p2.Json.GetProperty("nextCursor").GetString() == string.Empty && p2.Json.GetProperty("total").GetInt32() == 4 && Titles(p1) + "|" + Titles(p2) == Order(""),
            "http: cursor continues where the page ended and the last page has no cursor");
        check(Titles(Send("/api/workshop/query?q=ZZQX&pageSize=2&page=2", tokA)) == string.Join("|", Order("").Split('|').Skip(2)), "http: page is 1-based");
        using (var db = factory.CreateDbContext())
        {
            var servable = db.WorkshopItems.AsNoTracking().Where(r => r.Hosted).AsEnumerable().Count(r => IsServable(r, 570));
            var allPages = Send("/api/workshop/query?pageSize=1000", tokA);
            check(allPages.Json.GetProperty("total").GetInt32() == servable && allPages.Json.GetProperty("items").GetArrayLength() == Math.Min(50, servable), $"http: total equals the servable hosted rows ({servable}) and the page is capped at 50");
        }

        // ---- query: filters ----------------------------------------------------------------------------
        newMinute();
        int Total(string query) => Send("/api/workshop/query?" + query, tokA).Json.GetProperty("total").GetInt32();
        check(Total("q=ZZQX&tags=Bot%20Script") == 4 && Total("q=ZZQX&tags=bot%20script") == 4 && Total("q=ZZQX&requiredTag=Bot%20Script") == 4, "http: the required tag 'Bot Script' matches every hosted bot script, case-insensitively");
        check(Total("q=ZZQX&tags=Fun") == 1 && Total("q=ZZQX&tags=Fun,Missing") == 0 && Total("q=ZZQX&tags=Fun,Missing&tagsAny=1") == 1 && Total("q=ZZQX&exclude=Fun") == 3 && Total("q=ZZQX&exclude=Bot%20Script") == 0, "http: tags all/any/exclude");
        check(Total("q=100%25_") == 1 && Total("q=ZZQX%20%25") == 0 && Total("q=ZZQX%20_lpha") == 0 && Total("q=%27%20OR%201%3D1%20--") == 0 && Total("q=ZZQX%20alpha") == 1 && Total("q=desc%20of%20ZZQX%20alpha") == 1,
            "http: text search is a plain case-insensitive substring match (% and _ are ordinary characters, SQL text matches nothing)");
        check(Total("q=ZZQX&updatedFrom=2000") == 3 && Total("q=ZZQX&updatedTo=1999") == 1 && Total("q=ZZQX&updatedFrom=1500&updatedTo=2500") == 2, "http: update time range");
        foreach (var m in new[] { -1, 0, 1, 2, 10 }) check(Total("q=ZZQX&matchingType=" + m) == 4, $"http: matching type {m} counts as items");
        foreach (var m in new[] { 3, 4, 5, 6, 7, 8, 9, 11, 12, 13 }) if (Total("q=ZZQX&matchingType=" + m) != 0) check(false, $"http: matching type {m} must be empty");
        check(true, "http: matching types 3-9 and 11-13 are empty");
        check(Total("q=ZZQX&appId=730") == 0 && Total("q=ZZQX&appId=570") == 4 && Total("q=ZZQX&kind=map") == 0 && Total("q=ZZQX&kind=botscript") == 4, "http: app 570 only, kind botscript only");
        var totalOnly = Send("/api/workshop/query?q=ZZQX&totalOnly=1", tokA).Json;
        check(totalOnly.GetProperty("total").GetInt32() == 4 && totalOnly.GetProperty("items").GetArrayLength() == 0, "http: totalOnly returns the count without items");

        // ---- query: by ids -----------------------------------------------------------------------------
        var ids = Send($"/api/workshop/query?ids={C},{A},{Hidden},{Banned},{ClientRow},{A},999999999", tokA).Json;
        check(string.Join(",", ids.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("publishedFileId").GetUInt64())) == $"{C},{A},{ClientRow}" && ids.GetProperty("total").GetInt32() == 3,
            "http: ids= keeps the request order, drops duplicates, hidden, banned and unknown ids, and adds the caller's own client row");
        var idsForC = Send($"/api/workshop/query?ids={A},{ClientRow}", tokC).Json;
        check(idsForC.GetProperty("total").GetInt32() == 1, "http: another account does not get a client row it neither owns nor subscribed");
        var clientRowItem = ids.GetProperty("items")[2];
        check(!clientRowItem.GetProperty("hosted").GetBoolean() && !clientRowItem.TryGetProperty("package", out _) && clientRowItem.GetProperty("votesUp").GetUInt32() == 0, "http: a client row has no package and no votes");
        check(Total($"ids={A}&appId=480") == 0, "http: ids on another app yields nothing");

        // ---- query: user lists -------------------------------------------------------------------------
        service.SubscribeWorkshopItem(tokA, C);
        service.SubscribeWorkshopItem(tokA, Hidden); // refused: hidden
        service.SubscribeWorkshopItem(tokA, B);
        using (var db = factory.CreateDbContext())
        {
            var when = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var (id, offset) in new[] { (A, 1), (G, 2), (C, 3), (B, 4) })
            {
                var s = db.WorkshopSubscriptions.Single(x => x.SteamId == aliceSteamId && x.PublishedFileId == id);
                s.SubscribedAtUtc = when.AddMinutes(offset);
            }

            db.SaveChanges();
        }

        static string IdsOf(HttpAnswer a) => string.Join(",", a.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("publishedFileId").GetUInt64()));
        check(IdsOf(Send($"/api/workshop/query?list=subscribed&accountId={accountA}&userSort=4", tokA)) == $"{B},{C},{G},{A}", "http: subscribed with sort 4 = subscription date descending (the ascending snapshot inverted)");
        check(IdsOf(Send("/api/workshop/query?list=subscribed&userSort=2", tokA)) == $"{G},{A},{B},{C}", "http: subscribed with sort 2 = title ascending");
        check(IdsOf(Send("/api/workshop/query?list=subscribed&userSort=3", tokA)) == $"{G},{B},{C},{A}", "http: subscribed with sort 3 = last update descending");
        check(IdsOf(Send("/api/workshop/query?list=subscribed&userSort=99", tokA)) == $"{B},{C},{G},{A}" && IdsOf(Send("/api/workshop/query?list=subscribed", tokA)) == $"{B},{C},{G},{A}", "http: other or missing sort values use subscription date descending");
        check(Send($"/api/workshop/query?list=subscribed&accountId={accountC}", tokA).Json.GetProperty("total").GetInt32() == 0 && Send($"/api/workshop/query?list=subscribed&accountId={accountA}", tokC).Json.GetProperty("total").GetInt32() == 0, "http: cross-account list=subscribed is empty");
        SetHostedRow(factory, G, r => r.Visibility = WorkshopConstants.VisibilityPrivate);
        check(IdsOf(Send("/api/workshop/query?list=subscribed&userSort=4", tokA)) == $"{B},{C},{A}", "http: a subscription to an item that is hidden later disappears from the list");
        SetHostedRow(factory, G, r => r.Visibility = WorkshopConstants.VisibilityPublic);
        check(Send("/api/workshop/query?list=favorited", tokA).Json.GetProperty("total").GetInt32() == 0 && Send($"/api/workshop/query?list=favorited&accountId={accountA}", tokA).Json.GetProperty("items").GetArrayLength() == 0, "http: favorited is empty");
        check(IdsOf(Send($"/api/workshop/query?list=published&accountId={accountA}&userSort=3", tokA)) == ClientRow.ToString() && Send("/api/workshop/query?list=published", tokC).Json.GetProperty("total").GetInt32() == 0 && Send($"/api/workshop/query?list=published&accountId={accountA}", tokC).Json.GetProperty("total").GetInt32() == 0,
            "http: published = the caller's own client rows only (never hosted items), empty for others");

        // ---- query: malformed ----------------------------------------------------------------------------
        newMinute();
        var malformed = new[]
        {
            "page=0", "page=abc", "page=-1", "page=99999999999", "pageSize=0", "pageSize=x", "sort=x", "sort=-5", "userSort=1.5", "matchingType=zz", "cursor=!!!", "cursor=" + Uri.EscapeDataString(Convert.ToBase64String(Encoding.ASCII.GetBytes("-5"))),
            "ids=1,x", "ids=0", "ids=" + new string('9', 30), "ids=1;2", "list=bogus", "accountId=-1", "accountId=99999999999", "appId=x", "tagsAny=maybe", "totalOnly=2", "updatedFrom=-1", "unknown=1",
            "q=" + new string('a', 200), "q=a&q=b", "page=1&page=2", "tags=" + new string('t', 100), "ids=" + A + "&list=subscribed"
        };
        var notBad = malformed.Where(p => Send("/api/workshop/query?" + p, tokA).Status != 400).ToList();
        check(notBad.Count == 0, "http: every malformed parameter set answers 400" + (notBad.Count == 0 ? string.Empty : " (not 400: " + string.Join(" ; ", notBad.Select(p => p[..Math.Min(30, p.Length)])) + ")"));
        var tooManyIds = string.Join(",", Enumerable.Range(1, WorkshopQueryLimits.MaxIds + 1));
        check(Send("/api/workshop/query?ids=" + tooManyIds, tokA).Status is 400 or 414 or 431, "http: more ids than the cap is refused");
        check(Send("/api/workshop/query?pageSize=500", tokA).Json.GetProperty("items").GetArrayLength() <= 50, "http: pageSize above 50 is capped, not an error");

        // ---- GET item and subscription DTOs ------------------------------------------------------------
        check(service.GetWorkshopItemForClient(tokA, A) is ApiHostedWorkshopItem hostedDto && hostedDto.Package?.Sha256 == rowA.ContentSha256 && service.GetWorkshopItemForClient(tokA, ClientRow) is ApiWorkshopItem && service.GetWorkshopItemForClient(tokA, Hidden) == null && service.GetWorkshopItemForClient(tokA, Banned) == null,
            "item: GET item answers the vote-free DTO with its package for hosted rows, the old DTO for client rows, nothing for hidden/banned");
        check(service.GetWorkshopSubscriptions(tokA)!.Any(s => s.PublishedFileId == A && s.Hosted?.Package != null) && service.SubscribeWorkshopItem(tokC, A).Subscription?.Hosted?.Package?.Revision == rowA.Revision, "item: subscriptions and the subscribe answer carry the hosted DTO with its package");

        // ---- package ------------------------------------------------------------------------------------
        newMinute();
        var prow = GetRow(factory, packageId);
        var packagePath = $"/api/workshop/items/{packageId}/package";
        var etag = "\"" + prow.ContentSha256 + "\"";
        var full = Send($"{packagePath}?rev={prow.Revision}", tokA);
        var fullHash = Convert.ToHexString(SHA256.HashData(full.Body)).ToLowerInvariant();
        check(full.Status == 200 && full.Body.Length == prow.FileSize && fullHash == prow.ContentSha256, $"http: package {packageId}: full download has the stored size ({prow.FileSize}) and SHA-256");
        check(full.Headers.ETag?.ToString() == etag && full.Headers.AcceptRanges.Contains("bytes") && full.ContentHeaders.ContentType?.MediaType == "application/zip" && full.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) && nosniff.Contains("nosniff") && full.ContentHeaders.ContentLength == prow.FileSize,
            "http: package: strong ETag = content hash, Accept-Ranges, Content-Length, zip type, nosniff");
        check(full.ContentHeaders.ContentDisposition?.FileName is { } fn && fn.Trim('"') == $"{packageId}_r{prow.Revision}.zip", "http: package: the download name comes from numeric id and revision only");
        check(Send(packagePath, tokA).Status == 200 && Send(packagePath, tokA).Headers.ETag?.ToString() == etag, "http: package: a missing rev serves the current revision");
        var part = Send($"{packagePath}?rev={prow.Revision}", tokA, r => r.Headers.Range = new RangeHeaderValue(10, 99));
        check(part.Status == 206 && part.Body.SequenceEqual(full.Body.Skip(10).Take(90)) && part.ContentHeaders.ContentRange?.ToString() == $"bytes 10-99/{prow.FileSize}", "http: package: Range bytes=10-99 -> 206 with the exact slice");
        var resume = prow.FileSize / 2;
        var rest = Send($"{packagePath}?rev={prow.Revision}", tokA, r => r.Headers.Range = new RangeHeaderValue(resume, null));
        check(rest.Status == 206 && full.Body.Take((int)resume).Concat(rest.Body).SequenceEqual(full.Body), "http: package: resuming from the middle and joining equals the full file");
        var tail = Send($"{packagePath}?rev={prow.Revision}", tokA, r => r.Headers.Range = new RangeHeaderValue(null, 50));
        check(tail.Status == 206 && tail.Body.SequenceEqual(full.Body.TakeLast(50)), "http: package: suffix range returns the last bytes");
        var ifRangeOk = Send($"{packagePath}?rev={prow.Revision}", tokA, r => { r.Headers.Range = new RangeHeaderValue(5, 20); r.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(etag)); });
        var ifRangeStale = Send($"{packagePath}?rev={prow.Revision}", tokA, r => { r.Headers.Range = new RangeHeaderValue(5, 20); r.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"" + new string('0', 64) + "\"")); });
        check(ifRangeOk.Status == 206 && ifRangeOk.Body.Length == 16 && ifRangeStale.Status == 200 && ifRangeStale.Body.Length == prow.FileSize, "http: package: If-Range with the ETag resumes (206), with a stale ETag restarts (200 full)");
        check(Send($"{packagePath}?rev={prow.Revision}", tokA, r => r.Headers.Range = new RangeHeaderValue(prow.FileSize + 5, null)).Status == 416, "http: package: an unsatisfiable range -> 416");
        check(Send($"{packagePath}?rev={prow.Revision}", tokA, r => r.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(etag))).Status == 304, "http: package: If-None-Match with the ETag -> 304");
        var stale = Send($"{packagePath}?rev={prow.Revision + 1}", tokA);
        check(stale.Status == 410 && stale.Json.GetProperty("currentRevision").GetInt32() == prow.Revision, "http: package: a wrong revision -> 410 with the current revision");
        var badRevs = new[] { "rev=abc", "rev=0", "rev=-1", "rev=99999999999", "rev=1&rev=2", "rev=1.5", "rev=%20" };
        check(badRevs.All(r => Send($"{packagePath}?{r}", tokA).Status == 400), "http: package: malformed rev -> 400");

        newMinute();
        var hostile = new[] { "abc", "0", "-1", "1;2", "..%2f..%2fsteam.db", "%2e%2e", "99999999999999999999999", "1%00", "6100001%20", "6100001%2f..", "٦١٠٠٠٠١", "6100001.zip" };
        var served = hostile.Where(h => { var s = Send($"/api/workshop/items/{h}/package?rev=1", tokA).Status; return s is 200 or 206 || s >= 500; }).ToList();
        check(served.Count == 0, "http: package: hostile ids are never served" + (served.Count == 0 ? string.Empty : " (served: " + string.Join(",", served) + ")"));
        foreach (var notServed in new ulong[] { Hidden, Banned, ClientRow, 999_999_999 })
            check(Send($"/api/workshop/items/{notServed}/package?rev=1", tokA).Status == 404, $"http: package of {notServed} (hidden/banned/client row/unknown) -> 404");
        check(Send($"/api/workshop/items/{A}/package?rev={rowA.Revision}", tok480).Status == 403, "http: package: a session of another app is refused");

        // Files outside the item folder are never read: break the stored file, tamper the row.
        var aDir = storage.RevisionDirectory(570, A, rowA.Revision);
        File.Move(Path.Combine(aDir, "package.zip"), Path.Combine(aDir, "package.bak"));
        check(Send($"/api/workshop/items/{A}/package?rev={rowA.Revision}", tokA).Status == 404, "http: package: a missing file -> 404 (no fallback path)");
        File.Move(Path.Combine(aDir, "package.bak"), Path.Combine(aDir, "package.zip"));
        SetHostedRow(factory, A, r => r.FileSize += 1);
        check(Send($"/api/workshop/items/{A}/package?rev={rowA.Revision}", tokA).Status == 404, "http: package: a file whose length differs from the row is not served");
        SetHostedRow(factory, A, r => r.FileSize = rowA.FileSize);
        SetHostedRow(factory, A, r => r.Visibility = WorkshopConstants.VisibilityPrivate);
        check(Send($"/api/workshop/items/{A}/package?rev={rowA.Revision}", tokA).Status == 404, "http: package: a hidden item is not served");
        SetHostedRow(factory, A, r => r.Visibility = WorkshopConstants.VisibilityPublic);
        check(Send($"/api/workshop/items/{A}/package?rev={rowA.Revision}", tokA).Status == 200, "http: package: public again -> served");

        // ---- preview (no token) --------------------------------------------------------------------------
        newMinute();
        var pv = Send($"/api/workshop/items/{A}/preview?rev={rowA.Revision}");
        check(pv.Status == 200 && pv.Body.SequenceEqual(Png()) && pv.ContentHeaders.ContentType?.MediaType == "image/png" && pv.Headers.TryGetValues("X-Content-Type-Options", out var pnosniff) && pnosniff.Contains("nosniff") && pv.ContentHeaders.ContentDisposition?.DispositionType == "inline" && pv.Headers.CacheControl?.Public == true && pv.Headers.CacheControl?.MaxAge == TimeSpan.FromHours(1),
            "http: preview: no token needed, exact stored png, nosniff, inline, cache headers");
        var rowB = GetRow(factory, B);
        var pvB = Send($"/workshop/preview/{B}/{rowB.Revision}");
        check(pvB.Status == 200 && pvB.ContentHeaders.ContentType?.MediaType == "image/jpeg" && pvB.Body.SequenceEqual(Jpg()), "http: preview: the plan's /workshop/preview/{id}/{rev} address serves the stored jpeg");
        check(Send($"/api/workshop/items/{A}/preview").Status == 200 && Send($"/api/workshop/items/{C}/preview").Status == 200, "http: preview: rev optional");
        var pvD = Send($"/api/workshop/items/{C}/preview");
        check(pvD.Status == 200 && pvD.ContentHeaders.ContentType?.MediaType == "image/png" && pvD.Body.Length > 100 && pvD.Body.Length < 16384 && pvD.Body.Take(8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) && pvD.Headers.TryGetValues("X-Content-Type-Options", out var dns) && dns.Contains("nosniff") && pvD.Headers.CacheControl?.MaxAge == TimeSpan.FromHours(1) && pvD.Body.Length <= WorkshopClientLimits.PreviewMaxBytes,
            "http: preview: an item without a stored preview serves the built-in default png (nosniff, cached, size-capped)");
        foreach (var notServed in new ulong[] { Hidden, Banned, ClientRow, 999_999_999 })
            check(Send($"/api/workshop/items/{notServed}/preview").Status == 404, $"http: preview of {notServed} (hidden/banned/client row/unknown) -> 404");
        var fuzz = new List<string>
        {
            $"/api/workshop/items/{A}/preview?rev=99", $"/api/workshop/items/{A}/preview?rev=0", $"/api/workshop/items/{A}/preview?rev=-1", $"/api/workshop/items/{A}/preview?rev=99999999999", $"/api/workshop/items/{A}/preview?rev=abc",
            $"/api/workshop/items/{A}/preview?rev=1&rev=2", $"/api/workshop/items/{A}/preview.png", $"/api/workshop/items/{A}/preview/..", $"/api/workshop/items/{A}%2fpreview", $"/api/workshop/items/..%2f{A}/preview",
            "/api/workshop/items/abc/preview", "/api/workshop/items/0/preview", "/api/workshop/items/-1/preview", "/api/workshop/items/99999999999999999999999/preview", "/api/workshop/items/%2e%2e/preview", $"/api/workshop/items/{A}%00/preview",
            $"/workshop/preview/{A}/{rowA.Revision}.png", $"/workshop/preview/{A}/{rowA.Revision}/..%2fpackage", $"/workshop/preview/{A}/..", $"/workshop/preview/{A}/%2e%2e%2f%2e%2e%2fsteam.db", $"/workshop/preview/{A}/abc", $"/workshop/preview/..%5c..%5c{A}/1",
            // the cache-busting key m (and any other unknown key) is ignored: the stored file is still the only thing served, a wrong rev still 404s
            $"/api/workshop/items/{A}/preview?rev={rowA.Revision}&m=7", $"/api/workshop/items/{A}/preview?rev={rowA.Revision}&m=..%2f..%2fsteam.db", $"/api/workshop/items/{A}/preview?rev={rowA.Revision}&m=1&m=2&x=%00",
            $"/api/workshop/items/{A}/preview?rev=99&m={rowA.MetaRev}", $"/api/workshop/items/{A}/preview?m=preview.svg&file=../package.zip", $"/workshop/preview/{A}/{rowA.Revision}?m=9&path=C:/Windows/win.ini",
            $"/workshop/preview/{A}/{rowA.Revision}%2fpreview.svg", "/workshop/preview/9999999999999999999999/1", $"/workshop/preview/{A}/99999999999", $"/workshop/preview/{A}/-1"
        };
        var storedA = Png();
        var badFuzz = fuzz.Where(url => { var answer = Send(url); return !(answer.Status is 404 or 400 or 405 || (answer.Status == 200 && answer.Body.SequenceEqual(storedA))); }).ToList();
        check(badFuzz.Count == 0, "http: preview fuzz on id/rev/extension only ever gives 404/400 or the stored file" + (badFuzz.Count == 0 ? string.Empty : " (bad: " + string.Join(" ; ", badFuzz) + ")"));
        check(Send($"/api/workshop/items/{A}/preview?rev={rowA.Revision}&m=7").Body.SequenceEqual(storedA) && Send($"/api/workshop/items/{A}/preview?rev=99&m=7").Status == 404, "http: preview: the m= key changes nothing about what is served, and a wrong rev still gives 404");
        // Tamper with what is stored: the extension and type come from the row's stored name only.
        var tampered = new[] { "preview.svg", "../package.zip", "preview.png/../package.zip", "..\\..\\steam.db", "PREVIEW.PNG" }
            .Where(name => { SetHostedRow(factory, A, r => r.PreviewFile = name); return Send($"/api/workshop/items/{A}/preview").Status != 404; }).ToList();
        check(tampered.Count == 0, "http: preview: a stored name other than preview.png/preview.jpg is never served");
        SetHostedRow(factory, A, r => r.PreviewFile = "preview.png");
        File.WriteAllText(Path.Combine(aDir, "preview.png"), "<svg onload=alert(1)>");
        check(Send($"/api/workshop/items/{A}/preview").Status == 404, "http: preview: content that is not a png under a .png name -> 404");
        File.WriteAllBytes(Path.Combine(aDir, "preview.png"), Png().Concat(new byte[(int)WorkshopClientLimits.PreviewMaxBytes]).ToArray());
        check(Send($"/api/workshop/items/{A}/preview").Status == 404, "http: preview: a file over the 2 MB cap -> 404");
        File.WriteAllBytes(Path.Combine(aDir, "preview.png"), Png());
        check(Send($"/api/workshop/items/{A}/preview").Status == 200, "http: preview: restored -> served");

        // A new revision invalidates the old one.
        var reimport = import.ImportFolder(fx, new WorkshopImportRequest { PublishedFileId = B, Title = "ZZQX beta", TimeUpdated = 2000 });
        check(reimport.Success && reimport.Revision == rowB.Revision + 1 && Send($"/api/workshop/items/{B}/package?rev={rowB.Revision}", tokA).Status == 410 && Send($"/api/workshop/items/{B}/preview?rev={rowB.Revision}").Status == 404 && Send($"/api/workshop/items/{B}/package?rev={reimport.Revision}", tokA).Status == 200,
            "http: after a re-import the old revision answers 410 (package) / 404 (preview) and the new one is served");

        // ---- limits ---------------------------------------------------------------------------------------
        newMinute();
        var tokLimit = Session("hc_limit");
        var statuses = Enumerable.Range(0, WorkshopClientLimits.QueryPerMinute + 5).Select(_ => Send("/api/workshop/query?totalOnly=1", tokLimit).Status).ToList();
        check(statuses.Take(WorkshopClientLimits.QueryPerMinute).All(s => s == 200) && statuses.Skip(WorkshopClientLimits.QueryPerMinute).All(s => s == 429), "http: query rate limit: 429 after the per-minute budget, per token");
        check(Send("/api/workshop/query?totalOnly=1", tokA).Status == 200, "http: the limit is per token (another token still works)");
        newMinute();
        check(Send("/api/workshop/query?totalOnly=1", tokLimit).Status == 200, "http: the budget returns in the next minute");
        var gate = new WorkshopRateLimiter(() => 5000);
        var e1 = gate.TryEnter("k", 2);
        var e2 = gate.TryEnter("k", 2);
        var e3 = gate.TryEnter("k", 2);
        gate.Leave("k");
        var e4 = gate.TryEnter("k", 2);
        check(e1 && e2 && !e3 && e4, "limiter: the concurrency gate refuses over the cap and frees on leave");
        var pvStatuses = Enumerable.Range(0, WorkshopClientLimits.PreviewPerMinutePerAddress + 3).Select(_ => Send($"/api/workshop/items/{A}/preview").Status).ToList();
        check(pvStatuses.Take(WorkshopClientLimits.PreviewPerMinutePerAddress).All(s => s == 200) && pvStatuses.Skip(WorkshopClientLimits.PreviewPerMinutePerAddress).All(s => s == 429), "http: preview rate limit per address -> 429 after the budget");
    }
}
