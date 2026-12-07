using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKYNET_server.Resources;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// The translated pages through the real Razor pipeline in both languages: they render, the Spanish output keeps no English text from
/// the resource table, the language menu is on the pages without the app shell, the status toast style does not depend on the language,
/// and the JSON a page's own script shows is in the language of the request.
/// </summary>
public static partial class I18nWebSelfCheck
{
    private const ulong Alice = 76561197960287930UL;
    private const ulong Carol = 76561197960287931UL;
    private const ulong Dave = 76561197960287932UL;
    private const ulong Erin = 76561197960287933UL;

    /// <summary>One browser: a cookie jar over the shared client.</summary>
    private sealed class Browser
    {
        private readonly HttpClient _http;
        public readonly Dictionary<string, string> Cookies = new(StringComparer.Ordinal);

        public Browser(HttpClient http, string? lang, string? session)
        {
            _http = http;
            if (lang != null) Cookies[SkynetLocalization.CookieName] = lang;
            if (session != null) Cookies[SteamApiStateService.WebSessionCookieName] = session;
        }

        public (HttpStatusCode Status, string Body, string? Location) Send(HttpMethod method, string url, Dictionary<string, string>? form = null, Dictionary<string, string>? headers = null)
        {
            var request = new HttpRequestMessage(method, url);
            if (Cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}")));
            if (form != null) request.Content = new FormUrlEncodedContent(form);
            if (headers != null) foreach (var h in headers) request.Headers.Add(h.Key, h.Value);
            var response = _http.SendAsync(request).GetAwaiter().GetResult();
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
            {
                foreach (var line in set)
                {
                    var pair = line.Split(';', 2)[0];
                    var eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    var value = pair[(eq + 1)..];
                    if (value.Length == 0) Cookies.Remove(pair[..eq]); else Cookies[pair[..eq]] = value;
                }
            }

            return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult(), response.Headers.Location?.OriginalString);
        }

        public (HttpStatusCode Status, string Body, string? Location) Get(string url) => Send(HttpMethod.Get, url);
    }

    /// <summary>What a person can read: the text nodes and the text attributes (placeholder, title, aria-label, alt), without scripts, styles and markup.</summary>
    internal static string VisibleText(string html)
    {
        var text = Regex.Replace(html, @"<(script|style)\b.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var attributes = string.Join("\n", Regex.Matches(text, @"\b(?:placeholder|title|aria-label|alt)=""([^""]*)""").Select(m => m.Groups[1].Value));
        return Regex.Replace(text, @"<[^>]*>", "\n") + "\n" + attributes;
    }

    private static string Token(string html) => Regex.Match(html, @"__RequestVerificationToken[^>]*value=""([^""]+)""").Groups[1].Value;

    private static (string Message, string Kind)? Toast(string html)
    {
        var m = Regex.Match(html, @"showToast\((""(?:[^""\\]|\\.)*"")\s*,\s*'(\w+)'\)");
        return m.Success ? (JsonSerializer.Deserialize<string>(m.Groups[1].Value)!, m.Groups[2].Value) : null;
    }

    private static void RenderPages(HttpClient http, GcSwitchSelfCheck.Fixture fixture, Action<bool, string> check)
    {
        // Some relationships so the friend cards and requests render too.
        try
        {
            fixture.AddWebSession("tok-dave", "dave", Dave, admin: false);
            fixture.State.WebFriendAction("tok-admin", Carol, "request");
            fixture.State.WebFriendAction("tok-user", Alice, "accept");
            fixture.State.WebFriendAction("tok-dave", Alice, "request");
            fixture.AddWebSession("tok-erin", "erin", Erin, admin: false);
            fixture.State.WebFriendAction("tok-erin", Alice, "request");
        }
        catch (Exception ex)
        {
            check(false, $"pages: could not prepare the friend fixtures ({ex.GetType().Name}: {ex.Message})");
        }

        // The English texts of the resource table that must not show in a Spanish page.
        var rm = new System.Resources.ResourceManager(typeof(SharedResource));
        var en = System.Globalization.CultureInfo.GetCultureInfo("en");
        var es = System.Globalization.CultureInfo.GetCultureInfo("es");
        var table = SkynetClientText.EnglishEntries()
            .Where(e => e.Value.Length >= 5 && !e.Value.Contains('{') && rm.GetString(e.Key, es) != e.Value && !e.Key.StartsWith("Svc.", StringComparison.Ordinal))
            .ToList();

        var pages = new (string Url, string? Session, string? Extra, bool Shell)[]
        {
            ("/", "tok-admin", null, true), ("/users", "tok-admin", null, true), ("/users?filter=friends", "tok-admin", null, true), ("/users?filter=requests", "tok-admin", null, true), ($"/users/{Carol}", "tok-admin", null, true), ($"/users/{Alice}", "tok-admin", null, true),
            ("/games", "tok-admin", null, true), ("/achievements", "tok-admin", null, true),
            ("/Privacy", "tok-admin", null, true), ("/Error", null, null, true),
            ("/login", null, null, false), ("/register", null, null, false), ("/setup", null, null, false)
        };

        foreach (var (url, session, extra, shell) in pages)
        {
            var label = url.Replace(Carol.ToString(), "{carol}").Replace(Alice.ToString(), "{alice}") + (extra != null ? " (" + extra + ")" : "");
            string Fetch(string lang)
            {
                var browser = new Browser(http, lang, session);
                var result = browser.Get(url);
                return result.Status == HttpStatusCode.OK ? WebUtility.HtmlDecode(result.Body) : $"HTTP {(int)result.Status}: {result.Body[..Math.Min(300, result.Body.Length)]}";
            }

            var pageEn = Fetch("en");
            var pageEs = Fetch("es");
            check(pageEn.StartsWith("<!DOCTYPE") && pageEs.StartsWith("<!DOCTYPE"), $"page {label}: renders in both languages{(pageEn.StartsWith("<!DOCTYPE") ? string.Empty : " (" + pageEn[..Math.Min(250, pageEn.Length)] + ")")}{(pageEs.StartsWith("<!DOCTYPE") ? string.Empty : " (" + pageEs[..Math.Min(250, pageEs.Length)] + ")")}");
            if (!pageEs.StartsWith("<!DOCTYPE")) continue;
            check(pageEs.Contains("<html lang=\"es\">") && pageEn.Contains("<html lang=\"en\">"), $"page {label}: the html lang follows the language");
            DumpPage(label, pageEs);
            var visible = VisibleText(pageEs);
            var leftovers = table.Where(e => Regex.IsMatch(visible, @"(?<![\p{L}\p{N}])" + Regex.Escape(e.Value) + @"(?![\p{L}\p{N}])")).Select(e => e.Key).Distinct().ToList(); // whole words: "Cancel" is a prefix of "Cancelar"
            check(leftovers.Count == 0, $"page {label}: no English text of the resource table left in the Spanish page{(leftovers.Count > 0 ? " (" + string.Join(", ", leftovers.Take(8)) + ")" : "")}");
            var titleEs = Regex.Match(pageEs, @"<title>(.*?) - SKYNETEMU</title>", RegexOptions.Singleline).Groups[1].Value;
            var titleEn = Regex.Match(pageEn, @"<title>(.*?) - SKYNETEMU</title>", RegexOptions.Singleline).Groups[1].Value;
            check(titleEn.Length > 0 && titleEs.Length > 0 && (titleEn != titleEs || titleEn is "Error" or "Social"), $"page {label}: the title is translated ({titleEn} / {titleEs})");
            if (!shell)
            {
                check(pageEs.Contains("class=\"sn-lang-bar\"") && pageEs.Contains("/lang?lang=en&returnUrl=") && pageEs.Contains("aria-current=\"true\">Español</a>") && pageEn.Contains("class=\"sn-lang-bar\"") && pageEn.Contains("/lang?lang=es&returnUrl="), $"page {label}: the language menu is on the page without the app shell");
            }
        }

        // The old Friends page is gone: its address redirects for good to the friends filter of Users.
        var oldFriends = new Browser(http, "en", "tok-admin").Get("/friends");
        check(oldFriends.Status == HttpStatusCode.MovedPermanently && oldFriends.Location == "/users?filter=friends", $"page /friends: permanent redirect to the friends filter of /users ({oldFriends.Status} {oldFriends.Location})");

        // The language menu on a page without the shell keeps the page it came from.
        var login = new Browser(http, "es", null).Get("/login").Body;
        check(login.Contains("returnUrl=%2Flogin"), "page /login: the menu returns to the login page");

        // ---- the status toast keeps its style whatever the language -------------------------------------------------------------
        foreach (var (lang, failure, success, target) in new[] { ("en", "Could not update the relationship. User not found.", "Request accepted.", Dave), ("es", "No se pudo actualizar la relación. Usuario no encontrado.", "Solicitud aceptada.", Erin) })
        {
            var browser = new Browser(http, lang, "tok-admin");
            var token = Token(browser.Get("/users").Body);
            (HttpStatusCode Status, string Body, string? Location) Post(string target, string action)
            {
                var posted = browser.Send(HttpMethod.Post, $"/users?handler={action}", new Dictionary<string, string> { ["TargetSteamId"] = target, ["__RequestVerificationToken"] = token });
                return posted.Status == HttpStatusCode.Redirect ? browser.Get(posted.Location!) : posted;
            }

            var bad = Toast(Post("999", "Remove").Body);
            check(bad is { Kind: "error" } && bad.Value.Message == failure, $"status kind ({lang}): a failed action is an error toast with the message in {lang} ({bad?.Kind} / {bad?.Message})");
            var good = Toast(Post(target.ToString(), "Request").Body);
            check(good is { Kind: "success" } && good.Value.Message == success, $"status kind ({lang}): a done action is a success toast with the message in {lang} ({good?.Kind} / {good?.Message})");
            var ajax = browser.Send(HttpMethod.Post, "/users?handler=Remove", new Dictionary<string, string> { ["TargetSteamId"] = "999" }, new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest", ["RequestVerificationToken"] = token });
            var message = ajax.Body.Contains("\"message\"") ? JsonDocument.Parse(ajax.Body).RootElement.GetProperty("message").GetString() : ajax.Body;
            check(ajax.Status == HttpStatusCode.NotFound && message == (lang == "en" ? "User not found." : "Usuario no encontrado."), $"page JSON ({lang}): the message the page script shows is in {lang} ({message})");
        }

        // ---- the wizard's own JSON, in the language of the request -----------------------------------------------------------------
        foreach (var (lang, shortName, selectExe) in new[] { ("en", "Use 3 to 32 characters for the username.", "Select dota2.exe."), ("es", "Usa de 3 a 32 caracteres para el nombre de usuario.", "Selecciona dota2.exe.") })
        {
            var browser = new Browser(http, lang, null);
            var wizard = browser.Get("/setup").Body;
            check(browser.Cookies.ContainsKey(SetupGate.SessionCookieName) && wizard.Contains("id=\"startBtn\"") && wizard.Contains("id=\"adminForm\"") && wizard.Contains("id=\"dotaLoadItems\"") && wizard.Contains("id=\"dotaBrowse\"") && wizard.Contains("id=\"step-5\"") && !wizard.Contains("id=\"step-6\"") && !wizard.Contains("codeInput"), $"setup page ({lang}): opening it issues the setup session and shows the 5-step wizard (summary first), with no code field");
            var token = Token(wizard);
            var headers = new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest", ["RequestVerificationToken"] = token };
            var validate = browser.Send(HttpMethod.Post, "/setup?handler=Validate", new Dictionary<string, string> { ["step"] = "admin", ["username"] = "ab", ["password"] = "x", ["confirm"] = "y" }, headers);
            string? usernameError = null;
            try { usernameError = JsonDocument.Parse(validate.Body).RootElement.GetProperty("errors").GetProperty("username").GetString(); } catch (Exception) { /* reported below */ }
            check(usernameError == shortName, $"setup JSON ({lang}): the username rule is in {lang} ({usernameError ?? validate.Body})");
            var dota = browser.Send(HttpMethod.Post, "/setup?handler=DotaPath", new Dictionary<string, string> { ["exe"] = Path.Combine(Path.GetTempPath(), "nowhere", "readme.txt") }, headers);
            string? dotaMessage = null;
            try { dotaMessage = JsonDocument.Parse(dota.Body).RootElement.GetProperty("message").GetString(); } catch (Exception) { /* reported below */ }
            check(dota.Status == HttpStatusCode.BadRequest && dotaMessage == selectExe, $"setup JSON ({lang}): a bad Dota path is refused with the message in {lang} ({dota.Status} {dotaMessage ?? dota.Body})");
            var browse = browser.Get("/setup?handler=DotaBrowse&path=");
            var drives = browse.Status == HttpStatusCode.OK ? JsonDocument.Parse(browse.Body).RootElement : default;
            check(drives.ValueKind == JsonValueKind.Object && drives.GetProperty("success").GetBoolean() && drives.GetProperty("entries").GetArrayLength() > 0, $"setup JSON ({lang}): the Dota folder browser lists the drives with the setup session ({browse.Status})");
            var detect = browser.Get("/setup?handler=DotaDetect");
            check(detect.Status == HttpStatusCode.OK && JsonDocument.Parse(detect.Body).RootElement.GetProperty("success").GetBoolean(), $"setup JSON ({lang}): the Dota detection answers with the setup session ({detect.Status})");
            var anonymous = new Browser(http, lang, null);
            check(anonymous.Get("/setup?handler=DotaBrowse&path=").Status == HttpStatusCode.Unauthorized && anonymous.Get("/setup?handler=DotaDetect").Status == HttpStatusCode.Unauthorized, $"setup JSON ({lang}): the Dota browser and detection need the setup session");
            var dotaLong = browser.Send(HttpMethod.Post, "/setup?handler=DotaPath", new Dictionary<string, string> { ["exe"] = new string('a', 600) }, headers);
            check(dotaLong.Status == HttpStatusCode.BadRequest, $"setup JSON ({lang}): a Dota path over 520 characters is refused ({dotaLong.Status})");
        }
    }
}
