using System.Net;
using SKYNET_server.Services.Localization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services;

// Part of `--verify-gc-switch`: the coordinators section of the admin page /admin through the REAL Razor Pages pipeline (routing, the admin gate,
// the antiforgery filter, the page handlers), in-process on a loopback port, over the same service graph the checks above use.
public static partial class GcSwitchSelfCheck
{
    static partial void RunHttp(Fixture f, Action<bool, string> check, Action<string> write)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Path.Combine(f.Work, "content"),
            ApplicationName = typeof(SteamApiStateService).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSkynetLocalization();
        builder.Services.AddRazorPages();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(f.Work, "dpkeys")));
        builder.Services.AddSingleton(f.State);
        builder.Services.AddSingleton(f.Catalog);
        builder.Services.AddSingleton(f.Audit);
        var packager = new Plugins.PluginPackager(Path.Combine(f.Work, "plugindata")).AddKind(new Plugins.GcPluginKind(f.GcRoot, f.Switch));
        builder.Services.AddSingleton(packager);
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
            // MAX(Id), not COUNT: the table is capped, so its row count can stay the same while rows are added.
            long Audit() => f.ScalarLong("SELECT COALESCE(MAX(Id), 0) FROM AdminAudit");

            HttpRequestMessage Req(HttpMethod method, string url, string? sessionToken, bool ajax, HttpContent? content = null, string? extraCookie = null, string? antiforgery = null)
            {
                var request = new HttpRequestMessage(method, url) { Content = content };
                var cookies = new List<string>();
                if (sessionToken != null) cookies.Add($"{cookieName}={sessionToken}");
                if (extraCookie != null) cookies.Add(extraCookie);
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
                if (ajax) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                if (antiforgery != null) request.Headers.Add("RequestVerificationToken", antiforgery);
                return request;
            }

            FormUrlEncodedContent Form(uint appId, bool enabled) => new(new Dictionary<string, string> { ["appId"] = appId.ToString(), ["enabled"] = enabled ? "true" : "false" });

            // The antiforgery cookie and token of an administrator, as the page itself hands them out.
            string? antiforgeryCookie = null;
            string? antiforgeryToken = null;
            using (var tokenResponse = http.SendAsync(Req(HttpMethod.Get, "/_token", "tok-admin", false)).GetAwaiter().GetResult())
            {
                antiforgeryToken = tokenResponse.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (tokenResponse.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    antiforgeryCookie = setCookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase));
                }
            }

            check(!string.IsNullOrEmpty(antiforgeryToken) && antiforgeryCookie != null, "http: the harness obtains a real antiforgery cookie and token");

            f.Catalog.SetEnabled(Sample, true, new AdminActor("alice", PlayerSteamId));
            var auditStart = Audit();

            // Anonymous and non-admin readers.
            using (var anonymous = http.SendAsync(Req(HttpMethod.Get, "/admin", null, false)).GetAwaiter().GetResult())
            {
                check(anonymous.StatusCode == HttpStatusCode.Redirect && anonymous.Headers.Location!.ToString().Contains("login", StringComparison.OrdinalIgnoreCase), "http: an anonymous GET of the page redirects to the login");
            }

            using (var nonAdmin = http.SendAsync(Req(HttpMethod.Get, "/admin", "tok-user", false)).GetAwaiter().GetResult())
            {
                check(nonAdmin.StatusCode == HttpStatusCode.Redirect && nonAdmin.Headers.Location!.ToString().Contains("login", StringComparison.OrdinalIgnoreCase), "http: a non-admin web user is redirected to the login");
            }

            using (var stateAnonymous = http.SendAsync(Req(HttpMethod.Get, "/admin?handler=GcState", null, true)).GetAwaiter().GetResult())
            using (var stateNonAdmin = http.SendAsync(Req(HttpMethod.Get, "/admin?handler=GcState", "tok-user", true)).GetAwaiter().GetResult())
            {
                check(stateAnonymous.StatusCode == HttpStatusCode.Unauthorized && stateNonAdmin.StatusCode == HttpStatusCode.Unauthorized, "http: the state snapshot is 401 JSON for anonymous and non-admin callers");
            }

            // Admin reads the snapshot (lock-free path).
            using (var state = http.SendAsync(Req(HttpMethod.Get, "/admin?handler=GcState", "tok-admin", true)).GetAwaiter().GetResult())
            {
                var json = state.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                check(state.StatusCode == HttpStatusCode.OK && json.Contains("\"appId\":570", StringComparison.Ordinal) && json.Contains("\"appId\":4242", StringComparison.Ordinal) && json.Contains("\"rows\"", StringComparison.Ordinal), "http: an administrator gets the rows of the installed coordinators");
            }

            // POSTs that must never reach Set.
            using (var noCookie = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", null, true, Form(Sample, false), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            using (var noCookiePlain = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", null, false, Form(Sample, false))).GetAwaiter().GetResult())
            using (var nonAdminPost = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-user", true, Form(Sample, false), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                check(noCookie.StatusCode == HttpStatusCode.Unauthorized && noCookiePlain.StatusCode == HttpStatusCode.Redirect && nonAdminPost.StatusCode == HttpStatusCode.Unauthorized
                      && f.Switch.IsEnabled(Sample) && Audit() == auditStart, "http: a POST with no cookie, or from a non-admin, is answered by the gate (401 JSON / redirect) and Set is never called");
            }

            // CSRF: an administrator's POST without (or with a wrong) antiforgery token is refused by the real filter.
            using (var noToken = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, false))).GetAwaiter().GetResult())
            using (var cookieOnly = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, false), antiforgeryCookie)).GetAwaiter().GetResult())
            using (var wrongToken = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, false), antiforgeryCookie, "not-a-token")).GetAwaiter().GetResult())
            {
                check(noToken.StatusCode == HttpStatusCode.BadRequest && cookieOnly.StatusCode == HttpStatusCode.BadRequest && wrongToken.StatusCode == HttpStatusCode.BadRequest && f.Switch.IsEnabled(Sample) && Audit() == auditStart,
                    "http: an administrator's POST without a valid antiforgery token is 400 and changes nothing");
            }

            // Body cap: refused before anything is parsed (administrator and not), nothing changes.
            var big = new FormUrlEncodedContent(new Dictionary<string, string> { ["appId"] = Sample.ToString(), ["enabled"] = "false", ["pad"] = new string('x', 40 * 1024) });
            using (var tooBig = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, big, antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                var tooBigBody = tooBig.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                check((int)tooBig.StatusCode >= 400 || !tooBigBody.Contains("\"success\":true", StringComparison.Ordinal), $"http: a body over the page cap is not processed ({(int)tooBig.StatusCode})");
                check(f.Switch.IsEnabled(Sample) && Audit() == auditStart, "http: the oversized request changed nothing");
            }

            // The real thing: an administrator with the token.
            using (var ok = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, false), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                var body = ok.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var last = f.Audit.Recent(1)[0];
                check(ok.StatusCode == HttpStatusCode.OK && body.Contains("\"success\":true", StringComparison.Ordinal) && !f.Switch.IsEnabled(Sample) && last.Action == "gc.disable" && last.ActorName == "alice" && last.ActorSteamId == PlayerSteamId,
                    "http: an administrator with a valid token disables a coordinator; the audit row names the administrator");
            }

            using (var again = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, false), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                var body = again.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                check(body.Contains("Already disabled", StringComparison.Ordinal) && Audit() == auditStart + 1, "http: switching to the state it is already in answers 'Already disabled' and writes no audit row");
            }

            using (var unknown = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(31337, false), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                var body = unknown.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                check(body.Contains("\"success\":false", StringComparison.Ordinal) && f.Switch.IsEnabled(31337) && Audit() == auditStart + 1, "http: an app without a coordinator is refused (success=false)");
            }

            using (var enable = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, Form(Sample, true), antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult())
            {
                var body = enable.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                check(body.Contains("\"success\":true", StringComparison.Ordinal) && f.Switch.IsEnabled(Sample), "http: enabling again works and the answer carries the new state");
            }

            // Strict parsing: a malformed value never switches anything (a bad "enabled" must not mean false).
            var beforeBad = Audit();
            var bad = new List<(string Name, FormUrlEncodedContent Body)>
            {
                ("enabled=banana", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "banana") })),
                ("enabled empty", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "") })),
                ("enabled absent", new(new[] { KeyValuePair.Create("appId", "4242") })),
                ("enabled duplicated", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "false"), KeyValuePair.Create("enabled", "false") })),
                ("enabled=0", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "0") })),
                ("enabled=1", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "1") })),
                ("enabled=FALSE", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "FALSE") })),
                ("enabled=True", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("enabled", "True") })),
                ("appId not numeric", new(new[] { KeyValuePair.Create("appId", "abc"), KeyValuePair.Create("enabled", "false") })),
                ("appId negative", new(new[] { KeyValuePair.Create("appId", "-1"), KeyValuePair.Create("enabled", "false") })),
                ("appId unknown", new(new[] { KeyValuePair.Create("appId", "31337"), KeyValuePair.Create("enabled", "false") })),
                ("appId absent", new(new[] { KeyValuePair.Create("enabled", "false") })),
                ("appId duplicated", new(new[] { KeyValuePair.Create("appId", "4242"), KeyValuePair.Create("appId", "570"), KeyValuePair.Create("enabled", "false") })),
            };
            var allRefused = true;
            var which = string.Empty;
            foreach (var (name, body) in bad)
            {
                using var response = http.SendAsync(Req(HttpMethod.Post, "/admin?handler=GcSet", "tok-admin", true, body, antiforgeryCookie, antiforgeryToken)).GetAwaiter().GetResult();
                var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!text.Contains("\"success\":false", StringComparison.Ordinal) || !f.Switch.IsEnabled(Sample) || !f.Switch.IsEnabled(Dota) || Audit() != beforeBad)
                {
                    allRefused = false;
                    which += name + "; ";
                }
            }

            check(allRefused, "http: malformed appId/enabled (banana, empty, absent, duplicated, 0/1, FALSE/True, non-numeric, negative) is refused with success=false and changes nothing, no audit row" + (which.Length > 0 ? " :: " + which : ""));

            Plugins.PluginSelfCheck.RunHttp(f, http, (method, url, token, content, cookie, antiforgery) => Req(method, url, token, true, content, cookie, antiforgery), antiforgeryCookie, antiforgeryToken, check);
        }
        finally
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
