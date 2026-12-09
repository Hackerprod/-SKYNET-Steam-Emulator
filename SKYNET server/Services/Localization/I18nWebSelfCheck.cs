using System.Globalization;
using System.Net;
using System.Resources;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;

using Microsoft.Net.Http.Headers;
using SKYNET_server.Models;
using SKYNET_server.Resources;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// `--verify-i18n-web`: the web UI language end to end. The language choice table (cookie, Accept-Language), the /lang endpoint
/// (cookie attributes, open-redirect cases), the resources (Spanish satellite present and loadable, key and placeholder parity, English
/// fallback, key usage in the pages and scripts), the layout through the real Razor pipeline (nav, switcher, dictionary for scripts),
/// background threads staying English, and number/date formatting that does not change with the language.
/// Uses its own temporary data and a loopback port; never a running server.
/// </summary>
public static partial class I18nWebSelfCheck
{
    // Keys whose Spanish text is legitimately identical to the English one (a name or a loanword shared by both).
    private static readonly HashSet<string> SameInBoth = new(StringComparer.Ordinal) { "Layout.Nav.Admin", "Error.Page.Title", "Games.Index.HoursValue", "Stats.Index.BadgeOk", "Js.Admin.Index.RoleAdmin", "Admin.Workshop.Stat.Rev", "Admin.Workshop.Stat.Subs", "Js.Admin.Gc.ErrorLine", "Backends.View.ModeError", "Captures.Source.Gc", "Js.Backends.ModeWebSocket", "Js.Admin.Gc.AppLabel", "Admin.GcConsole.ColApp", "Admin.Gc.ColApp", "Js.Admin.Gc.StatusError", "Backends.View.ModeWebSocket", "Captures.View.HostPlaceholder", "Js.Captures.FieldSocket", "Js.Backends.ModeError", "Admin.GcConsole.ColBytes", "Js.Backends.AppIds", "Js.Backends.StateError", "Layout.Nav.Backends", "Setup.Step.Dota", "Setup.Review.EditDotaSr" };

    public static bool Run(Action<string> write)
    {
        var failures = 0;
        void Check(bool ok, string name)
        {
            write($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, $"skynet-i18nweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            ChooseTable(Check);
            ReturnUrlRules(Check);
            CheckResources(Check);
            ServiceTexts(Check);
            Lint(Check);
            Background(Check);
            RunHttp(work, Check);
            PackUnits(work, Check);
            RunHttp(Path.Combine(work, "packs-host"), Check, withPacks: true);
        }
        catch (Exception ex)
        {
            write($"FAIL unexpected exception: {ex}");
            failures++;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        write(failures == 0 ? "i18n web self-check: PASS" : $"i18n web self-check: FAIL ({failures})");
        return failures == 0;
    }

    private static IList<StringWithQualityHeaderValue> Accept(string? header)
    {
        IList<StringWithQualityHeaderValue>? list = null;
        if (header != null) StringWithQualityHeaderValue.TryParseList(new[] { header }, out list);
        return list ?? new List<StringWithQualityHeaderValue>();
    }

    private static void ChooseTable(Action<bool, string> check)
    {
        void Case(string? cookie, string? accept, string expected, string label)
        {
            var got = SkynetLocalization.Choose(cookie, Accept(accept));
            check(got == expected, $"language choice: {label} -> {expected} (got {got})");
        }

        Case(null, null, "en", "no cookie, no header");
        Case("es", null, "es", "cookie es");
        Case("en", "es-MX", "en", "cookie en wins over Accept-Language es-MX");
        Case("es", "en-US,en;q=0.9", "es", "cookie es wins over Accept-Language en-US");
        Case("ES", null, "es", "cookie in capitals is accepted");
        Case("fr", "es", "es", "invalid cookie value is ignored, Accept-Language decides");
        Case("", "es", "es", "empty cookie is ignored");
        Case("es;evil", null, "en", "cookie with garbage is ignored");
        Case(null, "es-MX", "es", "Accept-Language es-MX");
        Case(null, "es", "es", "Accept-Language es");
        Case(null, "es-ES", "es", "Accept-Language es-ES");
        Case(null, "ES-ar", "es", "Accept-Language ES-ar (case)");
        Case(null, "en-US", "en", "Accept-Language en-US");
        Case(null, "pt-BR", "en", "Accept-Language pt-BR (unsupported)");
        Case(null, "pt-BR,pt;q=0.9,es;q=0.5", "es", "unsupported first, es later");
        Case(null, "*", "en", "Accept-Language *");
        Case(null, "es;q=0", "en", "es with q=0 is refused");
        Case(null, "en;q=0.4,es;q=0.8", "es", "q-values: es ranks higher");
        Case(null, "es;q=0.3,en;q=0.9", "en", "q-values: en ranks higher");
        Case(null, "es-MX;q=0.8,es;q=0.7,en;q=0.1", "es", "q-values: several es entries before en");
        Case(null, ";;;,,,q=", "en", "garbage header");
        Case(null, new string('x', 5000), "en", "very long garbage header");
        Case(null, "es" + string.Concat(Enumerable.Repeat(",xx", 40)), "es", "many entries, es first");
        Case(null, "fr,de,it,ja,ko,zh,ru,ar,hi,tr,pl,nl,sv,da,fi,no,cs,hu,es", "en", "es beyond the entries that are examined");
        check(SkynetLocalization.NormalizeLanguage(" Es ") == "es" && SkynetLocalization.NormalizeLanguage("es-MX") == null && SkynetLocalization.NormalizeLanguage(null) == null, "NormalizeLanguage: trims, only en|es");
        check(SkynetLocalization.Languages.SequenceEqual(new[] { "en", "es" }), "supported languages are exactly en and es");
    }

    private static void ReturnUrlRules(Action<bool, string> check)
    {
        void Local(string? url, bool expected, string label) =>
            check(SkynetLocalization.IsLocalReturnUrl(url) == expected, $"return URL {label}: {(expected ? "local" : "rejected")}");

        Local("/", true, "root");
        Local("/Users/Index?x=1&y=2", true, "path with query");
        Local("/a/b%2Fc", true, "encoded characters stay encoded");
        Local("", false, "empty");
        Local(null, false, "null");
        Local("//evil.example", false, "protocol-relative");
        Local("/\\evil.example", false, "slash backslash");
        Local("\\\\evil.example", false, "double backslash");
        Local("/a\\b", false, "backslash inside");
        Local("https://evil.example", false, "absolute https");
        Local("http:evil.example", false, "scheme without slashes");
        Local("javascript:alert(1)", false, "javascript scheme");
        Local("evil.example/x", false, "no leading slash");
        Local("/\t/evil.example", false, "tab trick");
        Local("/\r\nSet-Cookie: x=y", false, "CRLF");
        Local("/ x", false, "space");
        Local("/é", false, "non-ASCII");
        Local("/" + new string('a', 3000), false, "too long");
    }

    private static void CheckResources(Action<bool, string> check)
    {
        var rm = new ResourceManager(typeof(SharedResource));
        var en = CultureInfo.GetCultureInfo("en");
        var es = CultureInfo.GetCultureInfo("es");

        // Deploy gate: the Spanish satellite assembly must sit next to the server (build output and publish output alike) and load.
        var assemblyName = typeof(SharedResource).Assembly.GetName().Name!;
        var satellite = Path.Combine(AppContext.BaseDirectory, "es", assemblyName + ".resources.dll");
        check(File.Exists(satellite), $"deploy: Spanish satellite assembly present (es/{assemblyName}.resources.dll)");
        check(rm.GetString("Layout.Nav.Users", es) == "Usuarios", "deploy: the Spanish resources load (Layout.Nav.Users = Usuarios)");

        var enSet = rm.GetResourceSet(CultureInfo.InvariantCulture, true, false); // the English texts live in the main assembly (invariant)
        var esSet = rm.GetResourceSet(es, true, false);
        check(enSet != null && esSet != null, "resources: English and Spanish sets load");
        if (enSet == null || esSet == null) return;
        var enMap = enSet.Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        var esMap = esSet.Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        var onlyEn = enMap.Keys.Except(esMap.Keys).ToList();
        var onlyEs = esMap.Keys.Except(enMap.Keys).ToList();
        check(onlyEn.Count == 0, $"parity: every English key exists in Spanish{(onlyEn.Count > 0 ? " (missing: " + string.Join(", ", onlyEn) + ")" : "")}");
        check(onlyEs.Count == 0, $"parity: no Spanish-only keys{(onlyEs.Count > 0 ? " (" + string.Join(", ", onlyEs) + ")" : "")}");
        check(enMap.Values.All(v => v.Length > 0) && esMap.Values.All(v => v.Length > 0), "parity: no empty values");
        var names = new Regex(@"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*){2,}$");
        check(enMap.Keys.All(k => names.IsMatch(k)), "key names follow Area.Page.Key");
        var placeholders = new Regex(@"\{(\d+)\}");
        string Ph(string s) => string.Join(",", placeholders.Matches(s).Select(m => m.Groups[1].Value).OrderBy(x => x));
        check(enMap.All(e => !esMap.TryGetValue(e.Key, out var s) || Ph(s) == Ph(e.Value)), "parity: the {n} placeholders match in both languages");
        var identical = enMap.Where(e => esMap.TryGetValue(e.Key, out var s) && s == e.Value && !SameInBoth.Contains(e.Key)).Select(e => e.Key).ToList();
        check(identical.Count == 0, $"Spanish differs from English except the allow-list{(identical.Count > 0 ? " (identical: " + string.Join(", ", identical) + ")" : "")}");
        check(esMap.Values.Any(v => v.Contains('ñ') || v.Contains('ó') || v.Contains('é')), "Spanish text keeps its accents");

        // Missing keys never throw: English first (unsupported culture), then the key itself.
        check(SkynetClientText.Text("Layout.Nav.Users", CultureInfo.GetCultureInfo("fr")) == "Users", "fallback: a culture without resources gets English");
        check(SkynetClientText.Text("No.Such.Key") == "No.Such.Key", "fallback: a missing key returns the key");
        check(SkynetClientText.Text("Layout.Nav.Users") == "Users", "fallback: the default text is English whatever the thread culture is");

        // Script dictionary: only "Js." keys, per language, safe inside a <script>, Spanish where translated.
        var text = new SkynetClientText();
        var jsEn = JsonSerializer.Deserialize<Dictionary<string, string>>(text.Json("en"))!;
        var jsEs = JsonSerializer.Deserialize<Dictionary<string, string>>(text.Json("es"))!;
        check(jsEn.Count > 0 && jsEn.Keys.SequenceEqual(jsEs.Keys) && jsEn.Keys.All(k => k.StartsWith("Js.", StringComparison.Ordinal)), $"script dictionary: only Js.* keys, same keys in both languages ({jsEn.Count})");
        check(jsEs["Js.Layout.ConfirmDefault"] == "Confirmar" && jsEn["Js.Layout.ConfirmDefault"] == "Confirm", "script dictionary: Spanish and English values");
        check(!text.Json("es").Contains('<') && !text.Json("es").Contains('>') && !text.Json("es").Contains((char)0x2028), "script dictionary: nothing that could close a <script>");
        check(text.Json("zz") == text.Json("en"), "script dictionary: an unknown language gets English");
        check(enMap.Keys.Where(k => k.StartsWith("Js.", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(jsEn.Keys), "script dictionary: it holds exactly the Js.* resources");

        // Every key used by the pages and scripts exists, and none is an orphan. Needs the source tree (skipped from a publish folder).
        var root = FindSourceRoot();
        if (root == null)
        {
            check(true, "key usage: SKIPPED (source tree not found next to this build)");
            return;
        }

        var used = new HashSet<string>(StringComparer.Ordinal);
        var usedByScript = new HashSet<string>(StringComparer.Ordinal);
        var razorKey = new Regex(@"\bL\[\s*""([^""]+)""");
        var codeKey = new Regex(@"\bUiText\.T\(\s*""([^""]+)""");
        var scriptKey = new Regex(@"['""](Js\.[A-Za-z0-9.]+)['""]");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Pages"), "*.cshtml", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(file);
            foreach (Match m in razorKey.Matches(content)) used.Add(m.Groups[1].Value);
            foreach (Match m in scriptKey.Matches(content)) usedByScript.Add(m.Groups[1].Value);
        }

        // Keys that page models and services ask for in code (messages, titles).
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "Pages"), "*.cs", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(Path.Combine(root, "Services", "Localization"), "*.cs")))
        {
            foreach (Match m in codeKey.Matches(File.ReadAllText(file))) used.Add(m.Groups[1].Value);
        }

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "wwwroot", "js"), "*.js", SearchOption.TopDirectoryOnly))
        {
            foreach (Match m in scriptKey.Matches(File.ReadAllText(file))) usedByScript.Add(m.Groups[1].Value);
        }

        var missing = used.Concat(usedByScript).Where(k => !enMap.ContainsKey(k)).Distinct().ToList();
        check(missing.Count == 0, $"key usage: every key used in pages and scripts exists{(missing.Count > 0 ? " (missing: " + string.Join(", ", missing) + ")" : "")} ({used.Count} in pages, {usedByScript.Count} in scripts)");
        // Svc.* (English service texts) and Data.Value.* (state values) are looked up by their English text at display, so no source names them.
        bool Dynamic(string k) => k.StartsWith("Svc.", StringComparison.Ordinal) || k.StartsWith("Data.Value.", StringComparison.Ordinal);
        var unusedJs = enMap.Keys.Where(k => k.StartsWith("Js.", StringComparison.Ordinal) && !usedByScript.Contains(k) && !used.Contains(k)).ToList();
        var unusedPage = enMap.Keys.Where(k => !k.StartsWith("Js.", StringComparison.Ordinal) && !used.Contains(k) && !Dynamic(k)).ToList();
        check(unusedJs.Count == 0 && unusedPage.Count == 0, $"key usage: no orphan keys{(unusedJs.Count + unusedPage.Count > 0 ? " (" + string.Join(", ", unusedJs.Concat(unusedPage)) + ")" : "")}");
        check(usedByScript.All(k => k.StartsWith("Js.", StringComparison.Ordinal)), "key usage: scripts only ask for Js.* keys");
    }

    private static string? FindSourceRoot()
    {
        var current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Pages", "Shared", "_Layout.cshtml"))) return current.FullName;
            var nested = Path.Combine(current.FullName, "SKYNET server");
            if (File.Exists(Path.Combine(nested, "Pages", "Shared", "_Layout.cshtml"))) return nested;
            current = current.Parent;
        }

        return null;
    }

    private static void Background(Action<bool, string> check)
    {
        // A hostile process default (what a Spanish Windows would give) is pinned back to English for new threads and tasks.
        var before = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("es-ES");
            SkynetLocalization.PinDefaults();
            string? onThread = null;
            var t = new Thread(() => onThread = CultureInfo.CurrentUICulture.Name);
            t.Start();
            t.Join(TimeSpan.FromSeconds(10));
            var onTask = Task.Run(() => CultureInfo.CurrentUICulture.Name).GetAwaiter().GetResult();
            check(onThread == "en" && onTask == "en", $"background: new threads and tasks run with an English UI culture ({onThread}/{onTask})");
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentUICulture = before;
        }
    }

    private static void RunHttp(string work, Action<bool, string> check, bool withPacks = false)
    {
        Directory.CreateDirectory(work);
        if (withPacks) InstallFakePacks(work, out _);
        var fixture = new GcSwitchSelfCheck.Fixture(work);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = Path.Combine(work, "content"),
            ApplicationName = typeof(SteamApiStateService).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // The layout reads the web profile, which needs the game catalog (the fixture's state is built without it).
        typeof(SteamApiStateService).GetField("_gameCatalog", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(fixture.State, new GameCatalogService(builder.Environment, builder.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<GameCatalogService>.Instance));
        // The signed-in header needs the administrator's user record.
        var apiState = (ApiState)typeof(SteamApiStateService).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(fixture.State)!;
        lock (fixture.StateSync)
        {
            apiState.Users[76561197960287930UL] = new ApiUser { SteamId = 76561197960287930UL, PersonaName = "alice" };
            apiState.Users[76561197960287931UL] = new ApiUser { SteamId = 76561197960287931UL, PersonaName = "carol", PersonaState = 1 };
            apiState.Users[76561197960287932UL] = new ApiUser { SteamId = 76561197960287932UL, PersonaName = "dave" };
            apiState.Users[76561197960287933UL] = new ApiUser { SteamId = 76561197960287933UL, PersonaName = "erin" };
        }

        builder.Services.AddSkynetLocalization();
        builder.Services.AddRazorPages();
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(work, "dpkeys")));
        builder.Services.AddSingleton(fixture.State);
        var setupGate = new SetupGate(work);
        setupGate.Evaluate(() => false); // pending: the wizard page is served
        builder.Services.AddSingleton(setupGate);
        var gameServerSettings = new GameServerSettingsService(builder.Environment, builder.Configuration, Microsoft.Extensions.Logging.Abstractions.NullLogger<GameServerSettingsService>.Instance);
        builder.Services.AddSingleton(gameServerSettings);
        typeof(SteamApiStateService).GetField("_gameServerSettings", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(fixture.State, gameServerSettings);
        builder.Services.AddSingleton(fixture.Catalog);
        builder.Services.AddSingleton(fixture.Audit);
        var adminRig = AddAdminServices(builder.Services, work, fixture);
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            // A failing page shows its exception in the response body, so a failed check says why.
            try { await next(); }
            catch (Exception ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 500;
                await context.Response.WriteAsync(ex.ToString());
            }
        });
        app.UseSkynetLocalization();
        app.MapSkynetLang();
        app.MapLegacyRoutes();
        app.MapRazorPages();
        Updates.ContentClientApi.Map(app.MapGroup("/api"));
        app.MapGroup("/api").MapFileExplorer();
        // What a request thread sees: both cultures, formatted values, and the same from a task started inside the request.
        app.MapGet("/_probe", async () =>
        {
            var when = new DateTime(2026, 3, 4, 15, 6, 7, DateTimeKind.Utc);
            var inRequest = $"{CultureInfo.CurrentCulture.Name}|{CultureInfo.CurrentUICulture.Name}|{1234567.891m.ToString("N2")}|{when.ToString("G")}|{0.5:P0}";
            var inTask = await Task.Run(() => $"{CultureInfo.CurrentCulture.Name}|{1234567.891m.ToString("N2")}");
            return Results.Text(inRequest + "#" + inTask);
        });
        app.StartAsync().GetAwaiter().GetResult();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };

            HttpRequestMessage Req(HttpMethod method, string url, string? cookie = null, string? acceptLanguage = null, HttpContent? content = null, string? session = null)
            {
                var request = new HttpRequestMessage(method, url) { Content = content };
                var cookies = new List<string>();
                if (session != null) cookies.Add($"{SteamApiStateService.WebSessionCookieName}={session}");
                if (cookie != null) cookies.Add($"{SkynetLocalization.CookieName}={cookie}");
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
                if (acceptLanguage != null) request.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
                return request;
            }

            (HttpStatusCode Status, string Body, HttpResponseMessage Response) Send(HttpRequestMessage request)
            {
                var response = http.SendAsync(request).GetAwaiter().GetResult();
                return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult(), response);
            }

            if (withPacks)
            {
                try { PackHttp(Req, Send, check); } finally { LanguagePacks.Initialize(); }
                return;
            }

            // ---- /lang ----------------------------------------------------------------------------------------------------------
            var set = Send(Req(HttpMethod.Get, "/lang?lang=es&returnUrl=%2FUsers%2FIndex%3Fa%3D1"));
            var cookieHeader = set.Response.Headers.TryGetValues("Set-Cookie", out var sc) ? sc.FirstOrDefault() ?? "" : "";
            var lower = cookieHeader.ToLowerInvariant();
            check(set.Status == HttpStatusCode.Redirect && set.Response.Headers.Location?.OriginalString == "/Users/Index?a=1", $"/lang: redirects to the local return URL ({(int)set.Status} {set.Response.Headers.Location})");
            check(lower.StartsWith("skynet_lang=es;") && lower.Contains("path=/") && lower.Contains("samesite=lax") && lower.Contains("max-age=31536000") && lower.Contains("httponly") && !lower.Contains("domain="), $"/lang: cookie attributes ({cookieHeader})");
            check(set.Response.Headers.CacheControl?.NoStore == true, "/lang: the redirect is not cacheable");

            var upper = Send(Req(HttpMethod.Get, "/lang?lang=EN&returnUrl=/"));
            check(upper.Response.Headers.TryGetValues("Set-Cookie", out var sc2) && sc2.First().StartsWith("skynet_lang=en;"), "/lang: the value is normalized (EN -> en)");

            var post = Send(Req(HttpMethod.Post, "/lang", content: new FormUrlEncodedContent(new Dictionary<string, string> { ["lang"] = "es", ["returnUrl"] = "/Games/Index" })));
            check(post.Status == HttpStatusCode.Redirect && post.Response.Headers.Location?.OriginalString == "/Games/Index" && post.Response.Headers.Contains("Set-Cookie"), "/lang: POST form works too");

            foreach (var bad in new[] { "//evil.example", "/\\evil.example", "https://evil.example/", "http:evil.example", "javascript:alert(1)", "evil.example", "\\\\evil.example", "/\t/evil.example", "" })
            {
                var r = Send(Req(HttpMethod.Get, "/lang?lang=es&returnUrl=" + Uri.EscapeDataString(bad)));
                check(r.Status == HttpStatusCode.Redirect && r.Response.Headers.Location?.OriginalString == "/", $"/lang: open redirect refused for '{bad.Replace("\t", "\\t")}' (went to {r.Response.Headers.Location})");
            }

            // Malformed, oversized and chunked bodies are a plain 400 without a cookie and without exception text.
            var badMultipart = new StringContent("--x\r\ngarbage-without-end", System.Text.Encoding.ASCII, "multipart/form-data");
            badMultipart.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
            var rBad = Send(Req(HttpMethod.Post, "/lang", content: badMultipart));
            check(rBad.Status == HttpStatusCode.BadRequest && !rBad.Response.Headers.Contains("Set-Cookie") && !rBad.Body.Contains("Exception"), $"/lang: a malformed multipart body is a 400 without a cookie or exception text ({(int)rBad.Status})");
            var big = Send(Req(HttpMethod.Post, "/lang", content: new StringContent("lang=es&returnUrl=/&pad=" + new string('a', 20000), System.Text.Encoding.ASCII, "application/x-www-form-urlencoded")));
            check(big.Status == HttpStatusCode.BadRequest && !big.Response.Headers.Contains("Set-Cookie"), $"/lang: an oversized body is a 400 ({(int)big.Status})");
            var chunkedContent = new PushStreamLikeContent("lang=es&returnUrl=/&pad=" + new string('a', 20000));
            // The server may answer 400/413 or drop the connection while the client is still sending; either way no cookie is set and the language is not changed.
            string chunkedOutcome;
            try
            {
                var chunked = Send(Req(HttpMethod.Post, "/lang", content: chunkedContent));
                chunkedOutcome = (chunked.Status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge && !chunked.Response.Headers.Contains("Set-Cookie")) ? "rejected" : $"accepted {(int)chunked.Status}";
            }
            catch (HttpRequestException)
            {
                chunkedOutcome = "rejected";
            }

            check(chunkedOutcome == "rejected" && chunkedContent.Headers.ContentLength is null, $"/lang: an oversized chunked body (no Content-Length) is rejected without a cookie ({chunkedOutcome})");
            var chunkedOk = Send(Req(HttpMethod.Post, "/lang", content: new PushStreamLikeContent("lang=es&returnUrl=/Games")));
            check(chunkedOk.Status == HttpStatusCode.Redirect && chunkedOk.Response.Headers.Location?.OriginalString == "/Games", "/lang: a small chunked body still works");

            var noReturn = Send(Req(HttpMethod.Get, "/lang?lang=es"));
            check(noReturn.Response.Headers.Location?.OriginalString == "/", "/lang: no return URL goes to /");
            var badLang = Send(Req(HttpMethod.Get, "/lang?lang=fr&returnUrl=/"));
            check(badLang.Status == HttpStatusCode.BadRequest && !badLang.Response.Headers.Contains("Set-Cookie"), "/lang: an unsupported language is a 400 and sets no cookie");
            var noLang = Send(Req(HttpMethod.Get, "/lang"));
            check(noLang.Status == HttpStatusCode.BadRequest && !noLang.Response.Headers.Contains("Set-Cookie"), "/lang: a missing language is a 400 and sets no cookie");

            // ---- Vary: pages that depend on the language say so; API-like and redirect responses do not -------------------------------------
            var htmlResponse = Send(Req(HttpMethod.Get, "/Error"));
            var varyValues = htmlResponse.Response.Headers.TryGetValues("Vary", out var vv) ? string.Join(",", vv) : "";
            check(varyValues.Contains("Cookie") && varyValues.Contains("Accept-Language"), $"Vary: an HTML page sends Cookie and Accept-Language ({varyValues})");
            check(!Send(Req(HttpMethod.Get, "/_probe")).Response.Headers.Contains("Vary") && !set.Response.Headers.Contains("Vary"), "Vary: a text response and the /lang redirect do not");

            // ---- the culture a request gets --------------------------------------------------------------------------------------
            string Culture(string? cookie, string? accept) => Send(Req(HttpMethod.Get, "/_probe", cookie, accept)).Body.Split('#')[0].Split('|')[1];

            check(Culture(null, null) == "en", "request culture: default is en");
            check(Culture("es", "en-US") == "es", "request culture: cookie es over Accept-Language en-US");
            check(Culture("en", "es-MX") == "en", "request culture: cookie en over Accept-Language es-MX");
            check(Culture(null, "es-MX,es;q=0.9,en;q=0.5") == "es", "request culture: Accept-Language es-MX");
            check(Culture(null, "pt-BR") == "en" && Culture(null, "*") == "en" && Culture(null, "zz;;;garbage") == "en", "request culture: pt-BR, * and garbage give en");

            var enProbe = Send(Req(HttpMethod.Get, "/_probe", "en")).Body;
            var esProbe = Send(Req(HttpMethod.Get, "/_probe", "es")).Body;
            string Format(string probe) => string.Join("|", probe.Split('#')[0].Split('|').Where((_, i) => i != 1)) + "#" + probe.Split('#')[1];
            check(Format(enProbe) == Format(esProbe) && enProbe.Contains("1,234,567.89") && enProbe.Contains("3/4/2026 3:06:07 PM"), $"formatting: numbers and dates are the same in en and es ({Format(esProbe)})");
            check(esProbe.Split('#')[1].StartsWith("en|1,234,567.89"), "formatting: a task started inside an es request still formats like en");

            // ---- the layout through the real pipeline ---------------------------------------------------------------------------
            string Page(string? cookie, string? accept, string? session = null) => WebUtility.HtmlDecode(Send(Req(HttpMethod.Get, "/Error", cookie, accept, session: session)).Body); // Razor writes accents as &#xF1;
            var pageEn = Page(null, null);
            check(pageEn.Contains("<html lang=\"en\">") && pageEn.Contains(">Dashboard</a>") && pageEn.Contains(">Login</a>") && pageEn.Contains("An error occurred while processing your request."), "layout en: lang, nav, login and the error page in English");
            check(pageEn.Contains("English</span>") && pageEn.Contains(">Español</a>") && pageEn.Contains("aria-current=\"true\">English</a>"), "layout en: switcher shows the current language and both choices");
            var pageEs = Page("es", null);
            check(pageEs.Contains("<html lang=\"es\">") && pageEs.Contains(">Inicio</a>") && pageEs.Contains(">Usuarios</a>") && pageEs.Contains(">Iniciar sesión</a>") && pageEs.Contains("Ocurrió un error al procesar tu solicitud.") && pageEs.Contains("aria-label=\"Abrir menú\""), "layout es: lang, nav, login, menu label and the error page in Spanish");
            check(pageEs.Contains("Español</span>") && pageEs.Contains("aria-current=\"true\">Español</a>") && pageEs.Contains("/lang?lang=en&returnUrl=%2FError") && pageEs.Contains("/lang?lang=es&returnUrl=%2FError"), "layout es: switcher links carry the language and the encoded return URL");
            check(pageEs.Contains("class=\"sn-lang-opt sn-lang-opt-box\""), "layout: the mobile menu has the language boxes");
            ScriptTranslator(pageEs, check);
            check(Page(null, "es-MX").Contains("<html lang=\"es\">") && Page("en", "es-MX").Contains("<html lang=\"en\">"), "layout: Accept-Language decides without a cookie, the cookie wins with one");
            check(Page("fr", null).Contains("<html lang=\"en\">"), "layout: an invalid cookie value is ignored");
            var dictEs = ExtractDictionary(pageEs);
            var dictEn = ExtractDictionary(pageEn);
            check(dictEs != null && dictEs["Js.Layout.ConfirmDefault"] == "Confirmar" && dictEs["Js.Common.RequestFailed"].StartsWith("La solicitud falló", StringComparison.Ordinal), "layout es: window.SN.dict is emitted in Spanish");
            check(dictEn != null && dictEn["Js.Layout.ConfirmDefault"] == "Confirm" && dictEn.Keys.All(k => k.StartsWith("Js.", StringComparison.Ordinal)), "layout en: window.SN.dict is emitted in English and holds only Js.* keys");
            check(pageEs.Contains("SN.lang = 'es'") && pageEs.IndexOf("window.SN = window.SN", StringComparison.Ordinal) < pageEs.IndexOf("CallHelper.js", StringComparison.Ordinal), "layout: SN is defined before the shared scripts");
            check(!(dictEs?.Keys.Any(k => !k.StartsWith("Js.", StringComparison.Ordinal)) ?? true), "layout: page-only strings are not leaked into the script dictionary");
            var adminEs = Page("es", null, "tok-admin");
            check(adminEs.Contains(">En línea</p>") && adminEs.Contains("title=\"Cerrar sesión\"") && adminEs.Contains(">Admin</a>") && adminEs.Contains(">Backends</a>"), "layout es (admin): Online and sign out translated, admin developer links keep their names");

            // ---- an existing admin JSON response is identical under both languages --------------------------------------------------
            string AdminState(string lang)
            {
                var request = Req(HttpMethod.Get, "/admin?handler=GcState", lang, null, session: "tok-admin");
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                var result = Send(request);
                return result.Status == HttpStatusCode.OK ? Regex.Replace(result.Body, "\"nowUtc\":\"[^\"]*\"", "\"nowUtc\":\"-\"") : $"HTTP {(int)result.Status}"; // the clock is the only volatile field
            }

            RenderPages(http, fixture, check);
            AdminPages(http, fixture, adminRig, check);

            var jsonEn = AdminState("en");
            var jsonEs = AdminState("es");
            check(jsonEn.Length > 20 && !jsonEn.StartsWith("HTTP") && jsonEn == jsonEs, $"formatting: /admin?handler=GcState is byte-identical under en and es ({jsonEn.Length} chars)");
        }
        finally
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>A form body sent without Content-Length (chunked transfer).</summary>
    private sealed class PushStreamLikeContent : HttpContent
    {
        private readonly byte[] _bytes;

        public PushStreamLikeContent(string text)
        {
            _bytes = System.Text.Encoding.ASCII.GetBytes(text);
            Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/x-www-form-urlencoded");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static Dictionary<string, string>? ExtractDictionary(string html)
    {
        var m = Regex.Match(html, @"SN\.dict = (\{.*?\});", RegexOptions.Singleline);
        return m.Success ? JsonSerializer.Deserialize<Dictionary<string, string>>(m.Groups[1].Value) : null;
    }

    /// <summary>Runs the layout's real SN.t through node (when installed): placeholders replaced in one pass, unknown keys and missing arguments left alone.</summary>
    private static void ScriptTranslator(string html, Action<bool, string> check)
    {
        var m = Regex.Match(html, @"(SN\.t = function.*?\n        \};)", RegexOptions.Singleline);
        check(m.Success, "script: the layout defines SN.t");
        if (!m.Success) return;
        var script = "var SN = { dict: { 'a.b': 'x {0} y {1} z {0} {2}', 'c.d': '{1} {0}' } };\n" + m.Groups[1].Value + "\n"
            + "var out = [SN.t('a.b', 'A{1}', 'B'), SN.t('c.d', '{0}', 'q'), SN.t('no.key', 1), SN.t('a.b', 'p')];\nconsole.log(JSON.stringify(out));";
        try
        {
            var file = Path.Combine(Path.GetTempPath(), $"skynet-snt-{Guid.NewGuid():N}.js");
            File.WriteAllText(file, script);
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("node", $"--max-old-space-size=128 \"{file}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                using var process = System.Diagnostics.Process.Start(psi)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(20000)) { try { process.Kill(true); } catch { /* gone */ } check(false, "script: SN.t under node timed out"); return; }
                var expected = "[\"x A{1} y B z A{1} {2}\",\"q {0}\",\"no.key\",\"x p y {1} z p {2}\"]";
                check(stdout.GetAwaiter().GetResult().Trim() == expected, $"script: SN.t replaces placeholders in one pass (an argument containing {{1}} stays as typed)");
            }
            finally { try { File.Delete(file); } catch { /* best effort */ } }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            check(true, "script: SN.t check SKIPPED (node not installed)");
        }
    }
}
