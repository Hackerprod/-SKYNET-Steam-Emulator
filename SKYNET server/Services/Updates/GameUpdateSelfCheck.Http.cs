using System.Net;
using SKYNET_server.Services.Localization;
using System.Reflection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Services.Workshop;
using SKYNET_server.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Updates;

// Part of `--verify-updates`: the game updates handlers of /admin/dota through the REAL Razor Pages pipeline (routing, the admin gate, the
// antiforgery filter, the handlers, the audit table), in-process on a loopback port, with the fake steamcmd of the checks above.
public static partial class GameUpdateSelfCheck
{
    private const ulong AdminId = 76561197960287930UL;
    private const ulong UserId = 76561197960287931UL;

    private static void RunHttp(string work, Action<bool, string> check)
    {
        var dir = Path.Combine(work, "http");
        Directory.CreateDirectory(dir);
        var factory = new GameCoordinatorFactory(Path.Combine(dir, "steam.db"));
        var audit = new AdminAuditService(factory);
        var rig = new Rig(work, "httpgame") { Forward = (actor, action, target, detail) => audit.Record(actor, action, target, detail) };

        var state = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
        void SetField(string name, object value) => typeof(SteamApiStateService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(state, value);
        var sync = new object();
        var apiState = new ApiState();
        var sessions = new Dictionary<string, ApiSession>(StringComparer.Ordinal);
        SetField("_sync", sync);
        SetField("_sessions", sessions);
        SetField("_events", new List<ApiQueuedEvent>());
        SetField("_flushSignal", new ManualResetEventSlim(false));
        SetField("_presenceTimeout", TimeSpan.FromSeconds(90));
        SetField("_sessionTimeout", TimeSpan.FromMinutes(30));
        SetField("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
        SetField("_gameServerLeases", new Dictionary<ulong, DateTime>());
        SetField("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
        SetField("_logger", NullLogger<SteamApiStateService>.Instance);
        SetField("_state", apiState);
        SetField("_nextEventSequence", 1000L);
        void AddWeb(string token, string name, ulong steamId, bool admin)
        {
            lock (sync)
            {
                apiState.WebAccounts[name] = new ApiWebAccount { Username = name, SteamId = steamId, IsAdmin = admin };
                sessions[token] = new ApiSession { AccessToken = token, SteamId = steamId, WebSession = true, ProcessRole = "client", ExpiresAtUtc = DateTime.UtcNow.AddHours(1), LastSeenUtc = DateTime.UtcNow };
            }
        }

        AddWeb("tok-admin", "alice", AdminId, true);
        AddWeb("tok-user", "carol", UserId, false);

        long AuditMax()
        {
            using var context = factory.CreateDbContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(Id), 0) FROM AdminAudit";
            return Convert.ToInt64(command.ExecuteScalar());
        }

        Directory.CreateDirectory(Path.Combine(dir, "content"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Path.Combine(dir, "content"),
            ApplicationName = typeof(SteamApiStateService).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSkynetLocalization();
        builder.Services.AddRazorPages();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dir, "dpkeys")));
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(audit);
        builder.Services.AddSingleton(rig.Service);
        builder.Services.AddSingleton(new ContentService(Path.Combine(dir, "contentdata"), new ContentOptions(), new ContentGate(), rig.Service, new StaticProbe(), () => 0, _ => ("1", 1, string.Empty)));
        var app = builder.Build();
        app.UseSkynetLocalization();
        app.MapRazorPages();
        app.MapGet("/_token", (HttpContext context, IAntiforgery antiforgery) => Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken ?? string.Empty));
        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
            var cookieName = SteamApiStateService.WebSessionCookieName;

            HttpRequestMessage Req(HttpMethod method, string url, string? session, bool ajax, HttpContent? content = null, string? extraCookie = null, string? antiforgery = null)
            {
                var request = new HttpRequestMessage(method, url) { Content = content };
                var cookies = new List<string>();
                if (session != null) cookies.Add($"{cookieName}={session}");
                if (extraCookie != null) cookies.Add(extraCookie);
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
                if (ajax) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                if (antiforgery != null) request.Headers.Add("RequestVerificationToken", antiforgery);
                return request;
            }

            (HttpStatusCode Status, string Body, HttpResponseMessage Response) Send(HttpRequestMessage request)
            {
                var response = http.SendAsync(request).GetAwaiter().GetResult();
                return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult(), response);
            }

            string? afCookie = null;
            string? afToken;
            using (var tokenResponse = http.SendAsync(Req(HttpMethod.Get, "/_token", "tok-admin", false)).GetAwaiter().GetResult())
            {
                afToken = tokenResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (tokenResponse.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    afCookie = setCookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase));
                }
            }

            check(!string.IsNullOrEmpty(afToken) && afCookie != null, "http: the harness obtains a real antiforgery cookie and token");
            FormUrlEncodedContent Form(params (string Key, string Value)[] fields) => new(fields.ToDictionary(f => f.Key, f => f.Value));
            const string Page = "/admin/dota";
            var auditStart = AuditMax();

            // Readers: anonymous and non-admin.
            var anonStatus = Send(Req(HttpMethod.Get, Page + "?handler=UpdateStatus", null, true));
            var userStatus = Send(Req(HttpMethod.Get, Page + "?handler=UpdateStatus", "tok-user", true));
            var anonPage = Send(Req(HttpMethod.Get, Page, null, false));
            check(anonStatus.Status == HttpStatusCode.Unauthorized && userStatus.Status == HttpStatusCode.Unauthorized && anonPage.Status == HttpStatusCode.Redirect && anonPage.Response.Headers.Location!.ToString().Contains("login", StringComparison.OrdinalIgnoreCase)
                  && !anonStatus.Body.Contains("installed", StringComparison.OrdinalIgnoreCase),
                "http: the status is 401 JSON for anonymous and non-admin callers (and the page redirects to the login); nothing about the game is leaked");

            // POSTs that must never reach the service.
            var posts = new[] { "CheckUpdate" };
            var bad = new List<string>();
            foreach (var handler in posts)
            {
                var anon = Send(Req(HttpMethod.Post, $"{Page}?handler={handler}", null, true, Form(("verify", "false")), afCookie, afToken));
                var anonPlain = Send(Req(HttpMethod.Post, $"{Page}?handler={handler}", null, false, Form(("verify", "false"))));
                var user = Send(Req(HttpMethod.Post, $"{Page}?handler={handler}", "tok-user", true, Form(("verify", "false")), afCookie, afToken));
                if (anon.Status != HttpStatusCode.Unauthorized || anonPlain.Status != HttpStatusCode.Redirect || user.Status != HttpStatusCode.Unauthorized) bad.Add(handler);
            }

            check(bad.Count == 0 && rig.Runner.Requests.Count == 0 && AuditMax() == auditStart, "http: every update POST from no session or a non-admin is answered by the gate (401 JSON / redirect); the service is never reached" + (bad.Count == 0 ? string.Empty : " (" + string.Join(",", bad) + ")"));

            // CSRF.
            var noToken = Send(Req(HttpMethod.Post, Page + "?handler=CheckUpdate", "tok-admin", true, Form()));
            var cookieOnly = Send(Req(HttpMethod.Post, Page + "?handler=CheckUpdate", "tok-admin", true, Form(), afCookie));
            var wrong = Send(Req(HttpMethod.Post, Page + "?handler=CheckUpdate", "tok-admin", true, Form(), afCookie, "not-a-token"));
            check(noToken.Status == HttpStatusCode.BadRequest && cookieOnly.Status == HttpStatusCode.BadRequest && wrong.Status == HttpStatusCode.BadRequest && rig.Runner.Requests.Count == 0 && AuditMax() == auditStart,
                "http: an administrator's POST without a valid antiforgery token is 400 and starts nothing");

            // Admin: status, check, start with forged fields, cancel.
            var status = Send(Req(HttpMethod.Get, Page + "?handler=UpdateStatus", "tok-admin", true));
            check(status.Status == HttpStatusCode.OK && status.Body.Contains("\"installedInner\":27105673", StringComparison.Ordinal) && status.Body.Contains("\"installedOuter\":27133699", StringComparison.Ordinal)
                  && status.Response.Headers.CacheControl?.NoStore == true && !status.Body.Contains(work.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase),
                "http: an administrator gets the status (both manifests, no-store, no absolute path)");

            var checkPost = Send(Req(HttpMethod.Post, Page + "?handler=CheckUpdate", "tok-admin", true, Form(), afCookie, afToken));
            check(checkPost.Status == HttpStatusCode.OK && checkPost.Body.Contains("\"success\":true", StringComparison.Ordinal) && checkPost.Body.Contains("\"phase\":\"checking\"", StringComparison.Ordinal)
                  && checkPost.Body.Contains("\"content\":{", StringComparison.Ordinal),
                "http: Check now starts the check (and the index when it is missing or old, as part of it) and answers with both statuses");
            rig.Runner.Lines(File.ReadAllText(FixturePath("app_info_print_570.txt")).Split('\n'));
            rig.Runner.Finish();
            rig.Idle();

            rig.Runner.Requests.Clear();
            var gone = new[] { "StartUpdate", "CancelUpdate", "BuildIndex", "ContentStatus" }.Select(h => Send(Req(HttpMethod.Post, $"{Page}?handler={h}", "tok-admin", true, Form(("verify", "true")), afCookie, afToken))).ToList();
            check(gone.All(g => g.Status != HttpStatusCode.OK && !g.Body.Contains("\"success\":true", StringComparison.Ordinal)) && rig.Runner.Requests.Count == 0,
                "http: the StartUpdate, CancelUpdate, BuildIndex and ContentStatus handlers are gone: an administrator's POST starts nothing");

            // Audit rows: the four kinds, with the actor and no secrets or paths.
            List<AdminAuditEntry> rows;
            rows = audit.Recent(100).Where(r => r.Id > auditStart).OrderBy(r => r.Id).ToList();
            var actions = rows.Select(r => r.Action).ToList();
            check(actions.Contains("game.update.check") && !actions.Contains("game.update.start") && rows.All(r => r.ActorName == "alice" && r.Target == "app:570"),
                "audit: game.update.check is recorded with the administrator and app:570");
            check(rows.All(r => r.Detail.Length <= 30 && !r.Detail.Contains(":\\") && !r.Detail.Contains("steamcmd", StringComparison.OrdinalIgnoreCase) && !r.Detail.Contains(work, StringComparison.OrdinalIgnoreCase))
                  && rows.Any(r => r.Action == "game.update.check" && r.Detail == "ok"),
                "audit: the detail is the outcome only (ok/refused): no path, no steamcmd text");
        }
        finally
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
