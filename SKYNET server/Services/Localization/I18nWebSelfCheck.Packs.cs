using System.Globalization;
using System.Net;
using System.Text.Json;

namespace SKYNET_server.Services.Localization;

/// <summary>Drop-in language packs: a fake Russian pack in a temporary folder proves discovery, the menu, the cookie, Accept-Language, per-key English fallback and the rejection of hostile codes.</summary>
public static partial class I18nWebSelfCheck
{
    private const string RuNative = "Русский";
    private const string RuChange = "Сменить язык";
    private const string RuUsers = "Пользователи";

    /// <summary>Writes the fake packs and discovers them. The caller restores the defaults with <see cref="LanguagePacks.Initialize"/>.</summary>
    private static List<string> InstallFakePacks(string work, out string dir)
    {
        dir = Path.Combine(work, "packs");
        Directory.CreateDirectory(dir);
        var ru = new Dictionary<string, string>
        {
            [LanguagePacks.NativeNameKey] = RuNative,
            [LanguagePacks.EnglishNameKey] = "Russian",
            ["Layout.Lang.Change"] = RuChange,
            ["Layout.Nav.Users"] = RuUsers,
            ["Js.Layout.ConfirmDefault"] = "Подтвердить",
            ["Setup.Stepper.Caption"] = "Шаг {5} {0", // a bad placeholder on a page that formats its text
            ["Common.Label.Level"] = "Уровень {1}",
            ["Auth.Login.Title"] = "Вход {0}", // a broken template (an argument the English text does not take) must never crash a page
        };
        File.WriteAllText(Path.Combine(dir, "ru.json"), JsonSerializer.Serialize(ru));
        File.WriteAllText(Path.Combine(dir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(dir, "de.json"), JsonSerializer.Serialize(new Dictionary<string, string> { ["Layout.Nav.Users"] = "Benutzer" })); // no native name: skipped
        File.WriteAllText(Path.Combine(dir, "zz-evil-name.json"), JsonSerializer.Serialize(new Dictionary<string, string> { [LanguagePacks.NativeNameKey] = "Evil" })); // not a language code
        File.WriteAllText(Path.Combine(dir, "x.json"), JsonSerializer.Serialize(new Dictionary<string, string> { [LanguagePacks.NativeNameKey] = "Nowhere" })); // not a language code (one letter)
        var named = JsonSerializer.Serialize(new Dictionary<string, string> { [LanguagePacks.NativeNameKey] = "Hostile" });
        foreach (var bad in new[] { "en", "con", "xyz", "dup", "Not A Code" }) File.WriteAllText(Path.Combine(dir, bad + ".json"), named);
        var second = Path.Combine(work, "packs2");
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(second, "ru.json"), JsonSerializer.Serialize(new Dictionary<string, string> { [LanguagePacks.NativeNameKey] = "Second", ["Layout.Nav.Users"] = "Второй" })); // same code again: the first one wins
        var log = new List<string>();
        LanguagePacks.Initialize(extraPackDirectories: new[] { dir, second }, log: log.Add);
        return log;
    }

    private static void PackUnits(string work, Action<bool, string> check)
    {
        try
        {
            var log = InstallFakePacks(work, out _);
            var codes = SkynetLocalization.Languages.ToList();
            check(codes.SequenceEqual(new[] { "en", "es", "ru" }), $"language packs: discovered en, es and the drop-in ru ({string.Join(",", codes)})");
            check(LanguagePacks.NativeName("ru") == RuNative && LanguagePacks.NativeName("es") == "Español" && LanguagePacks.NativeName("en") == "English", "language packs: native names (built-in and drop-in)");
            check(log.Any(l => l.Contains("broken.json")) && log.Any(l => l.Contains("de.json")) && log.Any(l => l.Contains("zz-evil-name.json")) && log.Any(l => l.Contains("x.json")), $"language packs: malformed, nameless, misnamed and one-letter-code packs are skipped with a log line ({log.Count} lines)");
            check(log.Any(l => l.Contains("en.json") && l.Contains("cannot be replaced")) && SkynetClientText.Text("Layout.Nav.Games", CultureInfo.GetCultureInfo("en")) == "Games", "language packs: an en.json pack is skipped, English cannot be replaced");
            check(new[] { "con.json", "xyz.json", "dup.json", "Not A Code.json" }.All(f => log.Any(l => l.Contains(f) && l.Contains("skipped"))) && !codes.Any(c => c is "con" or "xyz" or "dup"), "language packs: codes that are not real languages are rejected (con, xyz, dup, a name with spaces)");
            check(log.Any(l => l.Contains("ru.json") && l.Contains("already provides")) && LanguagePacks.NativeName("ru") == RuNative && SkynetClientText.Text("Layout.Nav.Users", CultureInfo.GetCultureInfo("ru")) == RuUsers, "language packs: two files for one code log a line and the first wins");
            check(SkynetLocalization.NormalizeLanguage(" RU ") == "ru" && SkynetLocalization.NormalizeLanguage("de") == null && SkynetLocalization.NormalizeLanguage("fr") == null, "language packs: only discovered codes are valid");
            foreach (var hostile in new[] { "../es", "ru/..", "..\\ru", "ru\0", "ru%2f..", "r u", "ru-", "con:", new string('r', 30), "/etc/passwd", "ru.json", "ru\r\nSet-Cookie: x=1" })
            {
                check(SkynetLocalization.NormalizeLanguage(hostile) == null, $"language packs: hostile code rejected ({hostile.Replace("\0", "\\0").Replace("\r\n", "\\r\\n")})");
            }

            void Case(string? cookie, string? accept, string expected, string label) =>
                check(SkynetLocalization.Choose(cookie, Accept(accept)) == expected, $"language packs choice: {label} -> {expected}");
            Case("ru", null, "ru", "cookie ru");
            Case(null, "ru-RU,ru;q=0.9,en;q=0.5", "ru", "Accept-Language ru-RU");
            Case(null, "en;q=0.4,ru;q=0.8,es;q=0.6", "ru", "q-values rank ru first");
            Case(null, "es-MX;q=0.9,ru;q=0.5", "es", "es outranks ru");
            Case(null, "de,fr;q=0.8,ru;q=0.1", "ru", "unsupported languages are skipped");
            Case(null, "ru;q=0", "en", "ru with q=0 is refused");
            Case("de", "ru", "ru", "an undiscovered cookie value is ignored");

            var ru = CultureInfo.GetCultureInfo("ru");
            var es = CultureInfo.GetCultureInfo("es");
            check(SkynetClientText.Text("Layout.Lang.Change", ru) == RuChange, "language packs: a pack text is used");
            check(SkynetClientText.Text("Layout.Nav.Games", ru) == SkynetClientText.Text("Layout.Nav.Games", CultureInfo.GetCultureInfo("en")), "language packs: a key the pack lacks falls back to English");
            check(SkynetClientText.Text("Layout.Nav.Users", es) == "Usuarios", "language packs: Spanish is untouched by another pack");
            check(SkynetClientText.Text("No.Such.Key", ru) == "No.Such.Key", "language packs: a missing key returns the key");
            var text = new SkynetClientText();
            var jsRu = JsonSerializer.Deserialize<Dictionary<string, string>>(text.Json("ru"))!;
            var jsEn = JsonSerializer.Deserialize<Dictionary<string, string>>(text.Json("en"))!;
            check(jsRu["Js.Layout.ConfirmDefault"] == "Подтвердить" && jsRu.Keys.SequenceEqual(jsEn.Keys), "language packs: the script dictionary uses the pack with the same keys as English");
            using (new CultureScope(ru))
            {
                var level = new SkynetStringLocalizer<SKYNET_server.Resources.SharedResource>()["Common.Label.Level", 7].Value;
                check(level == "Level 7", $"language packs: a bad placeholder in a pack falls back to the English template ({level})");
                var broken = UiText.T("Auth.Login.Title");
                check(broken.Length > 0, $"language packs: a pack text with a bad placeholder never throws ({broken})");
            }

            // The template export holds every English key plus the two meta keys, and loads back as a pack.
            var template = Path.Combine(work, "template", "xx-template.json");
            LanguagePacks.ExportTemplate(template);
            var exported = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(template))!;
            check(exported.ContainsKey(LanguagePacks.NativeNameKey) && SkynetClientText.EnglishEntries().All(e => exported.TryGetValue(e.Key, out var v) && v == e.Value), $"language packs: the exported template holds every English text ({exported.Count} keys)");
        }
        finally
        {
            LanguagePacks.Initialize();
        }
    }

    /// <summary>
    /// Developer aid: with SKYNET_VERIFY_DUMP=&lt;folder&gt; every Spanish page the check renders is written there as a standalone HTML file (static assets
    /// pointing at wwwroot), so a browser can screenshot it at phone width. Nothing happens without the variable.
    /// </summary>
    private static void DumpPage(string label, string html)
    {
        var folder = Environment.GetEnvironmentVariable("SKYNET_VERIFY_DUMP");
        var root = FindSourceRoot();
        if (string.IsNullOrWhiteSpace(folder) || root == null) return;
        Directory.CreateDirectory(folder);
        var name = System.Text.RegularExpressions.Regex.Replace(label.Trim('/'), @"[^A-Za-z0-9]+", "_").Trim('_');
        var assets = new Uri(Path.Combine(root, "wwwroot") + Path.DirectorySeparatorChar).AbsoluteUri;
        html = System.Text.RegularExpressions.Regex.Replace(html, @"(href|src)=""/(css|lib|js|favicon)", m => $"{m.Groups[1].Value}=\"{assets}{m.Groups[2].Value}");
        File.WriteAllText(Path.Combine(folder, (name.Length == 0 ? "root" : name) + ".html"), html, new System.Text.UTF8Encoding(false));
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _old = CultureInfo.CurrentUICulture;
        public CultureScope(CultureInfo culture) { CultureInfo.CurrentUICulture = culture; }
        public void Dispose() { CultureInfo.CurrentUICulture = _old; }
    }

    /// <summary>The HTTP half, run inside a host started with the fake packs installed.</summary>
    private static void PackHttp(Func<HttpMethod, string, string?, string?, HttpContent?, string?, HttpRequestMessage> req, Func<HttpRequestMessage, (HttpStatusCode Status, string Body, HttpResponseMessage Response)> send, Action<bool, string> check)
    {
        string Page(string? cookie, string? accept) => WebUtility.HtmlDecode(send(req(HttpMethod.Get, "/login", cookie, accept, null, null)).Body);
        var byHeader = Page(null, "ru-RU,ru;q=0.9,en;q=0.5");
        check(byHeader.Contains("<html lang=\"ru\">") && byHeader.Contains(RuChange), "language packs page: Accept-Language ru-RU shows the Russian page with html lang=ru");
        var byCookie = Page("ru", "en-US");
        check(byCookie.Contains("<html lang=\"ru\">") && byCookie.Contains(RuChange), "language packs page: the cookie ru wins over Accept-Language");
        check(byCookie.Contains(RuNative) && byCookie.Contains("Español") && byCookie.Contains(">English<"), "language packs page: the menu lists English, Español and Русский by their own names");
        var enPage = Page("en", null);
        check(enPage.Contains("<html lang=\"en\">") && enPage.Contains(RuNative), "language packs page: the English page also offers the Russian entry");
        check(byCookie.Contains(SkynetClientText.Text("Auth.Common.Subtitle")), "language packs page: a text the pack lacks stays English on the Russian page");
        check(Page("es", "ru").Contains("<html lang=\"es\">"), "language packs page: Spanish still works beside the pack");

        var setup = send(req(HttpMethod.Get, "/setup", "ru", null, null, null));
        check(setup.Status == HttpStatusCode.OK && WebUtility.HtmlDecode(setup.Body).Contains("<html lang=\"ru\">"), $"language packs page: /setup with a hostile placeholder in the pack still renders ({(int)setup.Status})");
        var set = send(req(HttpMethod.Get, "/lang?lang=ru&returnUrl=%2Flogin", null, null, null, null));
        check(set.Status == HttpStatusCode.Redirect && set.Response.Headers.TryGetValues("Set-Cookie", out var c) && c.First().StartsWith("skynet_lang=ru;"), "language packs /lang: ru stores the cookie");
        var upper = send(req(HttpMethod.Get, "/lang?lang=RU", null, null, null, null));
        check(upper.Response.Headers.TryGetValues("Set-Cookie", out var c2) && c2.First().StartsWith("skynet_lang=ru;"), "language packs /lang: RU is normalized to ru");
        foreach (var bad in new[] { "../es", "ru/..", "fr", "de", "ru%00", "..%2f..%2fru", "ru%0d%0aSet-Cookie:%20a=b", "" })
        {
            var r = send(req(HttpMethod.Get, "/lang?lang=" + bad + "&returnUrl=/", null, null, null, null));
            check(r.Status == HttpStatusCode.BadRequest && !r.Response.Headers.Contains("Set-Cookie"), $"language packs /lang: '{bad}' is a 400 without a cookie ({(int)r.Status})");
        }
    }
}
