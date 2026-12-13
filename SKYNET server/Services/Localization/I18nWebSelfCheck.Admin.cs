using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SKYNET_server.Models;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Resources;
using SKYNET_server.Services.Updates;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// The daily admin pages (admin Index, Dota with its cards, Workshop) through the real Razor pipeline in both languages: every state of the
/// game update card, the import rows, the JSON the page scripts show, the code that replaced the reads of English text, and the wire fields
/// that must not change with the language.
/// </summary>
public static partial class I18nWebSelfCheck
{
    private const ulong AdminAlice = 76561197960287930UL;

    private sealed class QuietRunner : IWorkshopProcessRunner
    {
        public WorkshopProcessResult Run(WorkshopProcessRequest request) => new(0, false, false, string.Empty);
    }

    private sealed class IdleProbe : IGameProcessProbe
    {
        public GameProcessScan Scan(string installRoot, string exeRelativePath) => new(false, false);
        public GameProcessScan ScanProcess(string exePath) => new(false, false);
    }

    private sealed class AdminRig
    {
        public required GameUpdateSelfCheck.Rig Game { get; init; }
        public required ContentService Content { get; init; }
        public required WorkshopAdminService Workshop { get; init; }
        public required string Dir { get; init; }
    }

    /// <summary>The services the Dota and Workshop pages need, built on fakes (no steamcmd, no network).</summary>
    private static AdminRig AddAdminServices(IServiceCollection services, string work, GcSwitchSelfCheck.Fixture fixture)
    {
        var dir = Path.Combine(work, "admin");
        Directory.CreateDirectory(dir);
        var importLock = typeof(SteamApiStateService).GetField("_importLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (importLock != null && importLock.GetValue(fixture.State) == null) importLock.SetValue(fixture.State, new object()); // the fixture's state is built without its constructor
        var game = new GameUpdateSelfCheck.Rig(work, "i18n-game");
        // The Dota folder is the rig's fake one, never a detected install of this PC.
        typeof(SteamApiStateService).GetField("_dotaPathDetectionTried", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(fixture.State, true);
        var apiState = (ApiState)typeof(SteamApiStateService).GetField("_state", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(fixture.State)!;
        lock (fixture.StateSync) { apiState.DotaCosmetics.DotaPath = game.Root; }
        var content = new ContentService(Path.Combine(dir, "contentdata"), new ContentOptions(), new ContentGate(), game.Service, new IdleProbe(), () => 0, _ => ("1", 1, string.Empty));
        var storage = new WorkshopStorage(dir);
        var import = new WorkshopImportService(fixture.Factory, storage, () => AdminAlice);
        var steam = new SteamCmdService(import, new SteamCmdOptions { ExePath = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe", Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 }, new QuietRunner());
        var workshop = new WorkshopAdminService(fixture.Factory, import, steam, null, null, default, new List<WorkshopSuggestion> { new(4390001, "Fixture one", "A fixture script"), new(4390002, "Fixture two", "") });
        services.AddSingleton(new Plugins.PluginPackager(Path.Combine(dir, "plugindata")).AddKind(new Plugins.GcPluginKind(fixture.GcRoot, fixture.Switch)));
        services.AddSingleton(game.Service);
        services.AddSingleton(content);
        services.AddSingleton(storage);
        services.AddSingleton(workshop);
        services.AddSingleton(new WorkshopRateLimiter());
        services.AddSingleton<GameCoordinatorTraceService>(); // the GC console page
        var steamCmdLocator = new SteamCmdLocator(null, Path.Combine(dir, "steamcmd"), null, () => string.Empty, _ => false, null);
        services.AddSingleton(steamCmdLocator);
        services.AddSingleton(new SteamCmdProvisioner(steamCmdLocator, new QuietRunner(), new SteamCmdGate()));
        return new AdminRig { Game = game, Content = content, Workshop = workshop, Dir = dir };
    }

    /// <summary>The English words an English service text leaves in a Spanish sentence (stop words a Spanish sentence never contains).</summary>
    private static readonly Regex EnglishWords = new(@"\b(the|and|is|was|were|could|not|please|first|again|cannot|you|this|that|with|from|for|of|to|your|has|have|been)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static List<string> TableLeftovers(string visible, List<KeyValuePair<string, string>> table) =>
        table.Where(e => Regex.IsMatch(visible, @"(?<![\p{L}\p{N}])" + Regex.Escape(e.Value) + @"(?![\p{L}\p{N}])")).Select(e => e.Key).Distinct().ToList();

    private static void AdminPages(HttpClient http, GcSwitchSelfCheck.Fixture fixture, AdminRig rig, Action<bool, string> check)
    {
        var rm = new System.Resources.ResourceManager(typeof(SharedResource));
        var es = System.Globalization.CultureInfo.GetCultureInfo("es");
        var table = SkynetClientText.EnglishEntries()
            .Where(e => e.Value.Length >= 5 && !e.Value.Contains('{') && rm.GetString(e.Key, es) != e.Value && !e.Key.StartsWith("Svc.", StringComparison.Ordinal))
            .ToList();

        Browser Fresh(string lang) => new(http, lang, "tok-admin");
        string Html(string lang, string url)
        {
            var result = Fresh(lang).Get(url);
            return result.Status == HttpStatusCode.OK ? WebUtility.HtmlDecode(result.Body) : $"HTTP {(int)result.Status}: {result.Body[..Math.Min(400, result.Body.Length)]}";
        }

        void Render(string label, string url, string expectedTitleEs, Func<string, string>? strip = null)
        {
            var en = Html("en", url);
            var spanish = Html("es", url);
            var ok = en.StartsWith("<!DOCTYPE") && spanish.StartsWith("<!DOCTYPE");
            if (ok) DumpPage(label, spanish);
            check(ok, $"admin {label}: renders in both languages{(en.StartsWith("<!DOCTYPE") ? string.Empty : " (" + en[..Math.Min(300, en.Length)] + ")")}{(spanish.StartsWith("<!DOCTYPE") ? string.Empty : " (" + spanish[..Math.Min(300, spanish.Length)] + ")")}");
            if (!ok) return;
            var left = TableLeftovers(VisibleText(Regex.Replace(strip == null ? spanish : strip(spanish), Regex.Escape(rig.Game.Dir) + "[^<]*", " ")), table); // a folder of the temporary data is not text
            var context = left.Count == 0 ? string.Empty : string.Join(" | ", VisibleText(spanish).Split((char)10).Where(l => left.Any(k => l.Contains(table.First(t => t.Key == k).Value))).Select(l => l.Trim()).Take(3));
            check(left.Count == 0, $"admin {label}: no English text of the resource table left in the Spanish page{(left.Count > 0 ? " (" + string.Join(", ", left.Take(8)) + ": " + context + ")" : "")}");
            check(en != spanish && spanish.Contains("<html lang=\"es\">") && VisibleText(en) != VisibleText(spanish), $"admin {label}: the Spanish page differs from the English one");
            var title = Regex.Match(spanish, @"<title>(.*?) - SKYNETEMU</title>", RegexOptions.Singleline).Groups[1].Value;
            check(title == expectedTitleEs, $"admin {label}: the title is {expectedTitleEs} ({title})");
        }

        // ---- admin Index ---------------------------------------------------------------------------------------------------------
        Render("/admin", "/admin", "Admin", html => Regex.Replace(html, "<div id=\"coordinators\".*?<div id=\"adminModal\"", "<div id=\"adminModal\"", RegexOptions.Singleline)); // the game coordinators section is a developer page and stays English
        var indexEs = Html("es", "/admin");
        var indexParts = new[] { "Panel de control local", "Nuevo usuario", "aria-label=\"Renombrar a ", "data-role=\"admin\"" };
        check(indexParts.All(indexEs.Contains), $"admin /admin: Spanish dashboard, role badges keep a code the script reads (data-role) (missing: {string.Join(" | ", indexParts.Where(p => !indexEs.Contains(p)))})");
        var banned = "Zero" + "Tier";
        check(!indexEs.Contains(banned) && !Html("en", "/admin").Contains(banned), "admin /admin: the advertised-IP help names no particular network product");

        // ---- Dota: every state of the update card ------------------------------------------------------------------------------
        var game = rig.Game;
        var alice = new AdminActor("alice", AdminAlice);
        var statusFields = new[] { "problem", "phaseText", "cancelNote", "lastResultMessage", "hint" };

        string StatusJson(string lang) => Fresh(lang).Send(HttpMethod.Get, "/admin/dota?handler=UpdateStatus", null, new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest" }).Body;
        void State(string label, bool expectTranslated)
        {
            Render($"/admin/dota ({label})", "/admin/dota", "Dota");
            var en = Pj(StatusJson("en"))!["status"]!.AsObject();
            var spanish = Pj(StatusJson("es"))!["status"]!.AsObject();
            var rawJson = JsonSerializer.Serialize(new { success = true, status = game.Service.GetSnapshot(570) }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            check(Pj(StatusJson("en"))!.AsObject().Where(p => p.Key != "content").All(p => p.Value!.ToJsonString() == Pj(rawJson)![p.Key]!.ToJsonString()), $"admin Dota ({label}): the English status JSON is byte-identical to the service snapshot");
            var bad = new List<string>();
            foreach (var (name, node) in en)
            {
                var other = spanish[name]!;
                if (statusFields.Contains(name) || name == "warnings") continue;
                if (node!.ToJsonString() != other.ToJsonString()) bad.Add(name);
            }

            check(bad.Count == 0, $"admin Dota ({label}): every data field of the status JSON is the same in both languages{(bad.Count > 0 ? " (" + string.Join(", ", bad) + ")" : "")}");
            var texts = new List<(string, string, string)>();
            foreach (var name in statusFields) texts.Add((name, en[name]!.GetValue<string>(), spanish[name]!.GetValue<string>()));
            var enWarnings = en["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToList();
            var esWarnings = spanish["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).ToList();
            check(enWarnings.Count == esWarnings.Count, $"admin Dota ({label}): the same number of warnings");
            for (var i = 0; i < Math.Min(enWarnings.Count, esWarnings.Count); i++) texts.Add(("warning " + i, enWarnings[i], esWarnings[i]));
            var untranslated = texts.Where(t => t.Item2.Length > 0 && (t.Item3 == t.Item2 || EnglishWords.IsMatch(t.Item3))).Select(t => t.Item1 + ": " + t.Item3).ToList();
            var emptied = texts.Where(t => (t.Item2.Length == 0) != (t.Item3.Length == 0)).Select(t => t.Item1).ToList();
            check(untranslated.Count == 0 && emptied.Count == 0, $"admin Dota ({label}): the service texts of the status are translated in Spanish and empty where English is empty{(untranslated.Count + emptied.Count > 0 ? " (" + string.Join(" | ", untranslated.Concat(emptied)) + ")" : "")}");
            if (expectTranslated) check(texts.Any(t => t.Item2.Length > 0), $"admin Dota ({label}): the state has texts to translate");
        }

        State("idle", true);

        // The snapshot embedded in the page for its first paint is the translated copy, not the service's English one.
        foreach (var (lang, expectedStart) in new[] { ("en", "This copy is also registered"), ("es", "Esta copia también está registrada") })
        {
            var m = Regex.Match(Html(lang, "/admin/dota"), @"var initial = (\{.*?\});", RegexOptions.Singleline);
            var embedded = m.Success ? Pj(m.Groups[1].Value)["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).FirstOrDefault() ?? string.Empty : string.Empty;
            check(embedded.StartsWith(expectedStart, StringComparison.Ordinal), $"admin Dota ({lang}): the update snapshot embedded in the page is in {lang} ({embedded[..Math.Min(40, embedded.Length)]})");
        }

        foreach (var (lang, line) in new[] { ("en", "Update Dota 2 with the Steam client on this PC, then press Check."), ("es", "Actualiza Dota 2 con el cliente de Steam de este PC y pulsa Comprobar.") })
        {
            var page = Html(lang, "/admin/dota");
            check(page.Contains(line, StringComparison.Ordinal) && !page.Contains("updStartBtn", StringComparison.Ordinal) && !page.Contains("handler=StartUpdate", StringComparison.Ordinal) && page.Contains("updCheckBtn", StringComparison.Ordinal),
                $"admin Dota ({lang}): the card has Check and the Steam-client instruction in place of the steamcmd Update and Verify buttons");
        }

        File.Delete(game.OuterAcf); // from here on a server that only has steamcmd's own record
        var real = File.ReadAllText(GameUpdateSelfCheck.FixturePath("app_info_print_570.txt"));
        check(game.Service.StartCheck(570).Accepted, "admin Dota: a check starts");
        game.Wait(() => game.Runner.Started);
        State("checking", true);
        game.Runner.Lines(real.Split('\n'));
        game.Runner.Finish();
        game.Idle();
        State("check done, newer build", true);

        check(game.Service.StartUpdate(570, false, alice).Accepted, "admin Dota: an update starts");
        game.Wait(() => game.Runner.Started);
        game.Runner.Lines("Update state (0x61) downloading, progress: 0.00 (0 / 1000000)");
        game.Runner.Lines("Update state (0x61) downloading, progress: 50.50 (500000 / 1000000)");
        game.Wait(() => game.Service.GetSnapshot(570).BytesDone == 500000);
        State("downloading", true);
        game.Runner.Lines("Update state (0x101) committing, progress: 0.00 (0 / 4493)");
        game.Wait(() => game.Service.GetSnapshot(570).Phase == "committing");
        State("committing", true);
        game.WriteInnerBuild(27133699);
        game.WriteClientVersion(7008);
        game.Runner.Lines("Success! App '570' fully installed.");
        game.Runner.Finish(0, "Success! App '570' fully installed.");
        game.Idle();
        var done = game.Service.GetSnapshot(570);
        check(done.LastResultKind == "success" && done.LastResultMessage.Contains("The cosmetic catalog was refreshed"), "admin Dota: the update finished with the catalog refreshed");
        State("success, catalog refreshed", true);
        var composed = Pj(StatusJson("es"))!["status"]!["lastResultMessage"]!.GetValue<string>();
        check(composed.StartsWith("Actualización terminada: de la build ", StringComparison.Ordinal) && composed.Contains("La versión del cliente ahora es 7008.") && composed.Contains("El catálogo de cosméticos se refrescó ("), $"admin Dota: a success message built from several sentences is translated sentence by sentence ({composed})");

        game.Catalog = () => new ApiDotaItemImportResult { Success = false, Message = "another catalog import is running" };
        game.Service.StartUpdate(570, false, alice);
        game.Wait(() => game.Runner.Started);
        File.WriteAllText(game.InnerAcf, File.ReadAllText(game.InnerAcf).Replace("27133699", "27133700", StringComparison.Ordinal));
        game.Runner.Lines("Success! App '570' fully installed.");
        game.Runner.Finish(0, "Success! App '570' fully installed.");
        game.Idle();
        State("success, catalog refresh failed", true);
        var failedCatalog = Pj(StatusJson("es"))!["status"]!.AsObject();
        check(failedCatalog["lastResultMessage"]!.GetValue<string>().Contains("hay otra importación del catálogo en curso") && failedCatalog["hint"]!.GetValue<string>().StartsWith("Pulsa Actualizar objetos", StringComparison.Ordinal), $"admin Dota: the failed catalog refresh and its hint are translated, including the reason inside the sentence ({failedCatalog["lastResultMessage"]} / {failedCatalog["hint"]})");

        game.Service.StartUpdate(570, false, alice);
        game.Free = 3L * 1073741824;
        game.Runner.Finish(8, "Error! App '570' state is 0x202 after update job.\nDisk write failure");
        game.Idle();
        State("failure, disk full", true);

        game.Free = 500L * 1073741824;
        game.SteamCmdScan = new GameProcessScan(true, false);
        var refused = game.Service.StartCheck(570);
        game.SteamCmdScan = new GameProcessScan(false, false);
        check(!refused.Accepted, "admin Dota: a check is refused while a steamcmd process of the steamcmd folder is running");

        // The handlers a script calls: the message follows the language, the data does not; the wire of the English text is the service's own.
        string TokenOf(Browser b) => Token_(b.Get("/admin/dota").Body);
        rig.Content.StartIndex(570, false, alice); // an index that is current: a Check then asks only steamcmd, which is busy here
        rig.Content.IndexThread(570)?.Join(30000);
        foreach (var lang in new[] { "en", "es" })
        {
            var browser = Fresh(lang);
            var token = TokenOf(browser);
            var ajax = new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest", ["RequestVerificationToken"] = token };
            game.SteamCmdScan = new GameProcessScan(true, false);
            var start = browser.Send(HttpMethod.Post, "/admin/dota?handler=CheckUpdate", new Dictionary<string, string>(), ajax);
            game.SteamCmdScan = new GameProcessScan(false, false);
            check(start.Body.StartsWith("{"), $"admin Dota JSON ({lang}): the start answer is JSON ({(int)start.Status} {start.Body[..Math.Min(200, start.Body.Length)]})");
            var body = Pj(start.Body)!;
            var expected = lang == "en" ? refused.Message : null;
            var message = body["message"]!.GetValue<string>();
            check(body["success"]!.GetValue<bool>() == false && (lang == "en" ? message == refused.Message : message != refused.Message && !EnglishWords.IsMatch(message)) && body["status"]!["running"] != null, $"admin Dota JSON ({lang}): a refused check says so in {lang}, success=false, the status travels with it ({message})");
            var import = browser.Send(HttpMethod.Post, "/admin/dota?handler=ImportDotaItems", new Dictionary<string, string>(), ajax);
            var importJson = Pj(import.Body)!.AsObject();
            check(importJson["success"]!.GetValue<bool>() == false && importJson.ContainsKey("importNever") && importJson.ContainsKey("hasImportDetails") && importJson.ContainsKey("lastImportAt") && importJson["message"]!.GetValue<string>().StartsWith(lang == "en" ? "Could not import catalog: " : "No se pudo importar el catálogo: ", StringComparison.Ordinal), $"admin Dota JSON ({lang}): the import answer carries the never-imported flag the script reads, and its message is in {lang}");
            var detect = browser.Send(HttpMethod.Post, "/admin/dota?handler=AutoDetectDotaClientVersion", new Dictionary<string, string>(), ajax);
            var detectMessage = Pj(detect.Body)["message"]!.GetValue<string>();
            check(detectMessage == (lang == "en" ? "ClientVersion set to 7008." : "ClientVersion definida en 7008."), $"admin Dota JSON ({lang}): a message the page builds around a number is in {lang} ({detectMessage})");
        }


        // Browse errors come from the folder browser service, now behind the shared /api/admin/fs/browse endpoint
        // (Dota.cshtml.cs's own OnGetBrowse was retired when the admin Dota page moved to the file-explorer component).
        foreach (var (lang, expectedError) in new[] { ("en", "Path is empty."), ("es", "La ruta está vacía.") })
        {
            var browse = Fresh(lang).Get("/api/admin/fs/browse?path=%00");
            var m = browse.Body.Contains("\"message\"") ? Pj(browse.Body)!["message"]!.GetValue<string>() : browse.Body;
            check(browse.Status == HttpStatusCode.BadRequest && m is not null && (m == expectedError || m == "Invalid characters in path." || m == "Caracteres no válidos en la ruta."), $"admin fs/browse JSON ({lang}): a folder browser error is shown in {lang} ({m})");
        }

        // ---- the content index card -----------------------------------------------------------------------------------------------
        Render("/admin/dota (index card)", "/admin/dota", "Dota");
        var contentEn = StatusJson("en");
        var contentEs = StatusJson("es");
        var contentRaw = JsonSerializer.Serialize(rig.Content.GetSnapshot(570), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        check(Pj(contentEn)!["content"]!.ToJsonString() == Pj(contentRaw)!.ToJsonString(), "admin Dota (index card): the English index status travels with the check status and equals the service snapshot");
        var cEn = Pj(contentEn)!["content"]!.AsObject();
        var cEs = Pj(contentEs)!["content"]!.AsObject();
        check(cEn.Where(p => p.Key is not ("problem" or "message")).All(p => p.Value!.ToJsonString() == cEs[p.Key]!.ToJsonString()), "admin Dota (index card): every data field is the same in both languages");

        // The localized copy loses no field: every property survives a round trip in English, and the Spanish copy differs only in display texts.
        check(SnapshotRoundTrip(), "admin Dota: the translated snapshot copies every property of the service snapshot (a new property cannot be forgotten)");

        // ---- Workshop -----------------------------------------------------------------------------------------------------------
        var source = Path.Combine(rig.Dir, "ws-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "hero_selection.lua"), "function Think() end");
        var source2 = Path.Combine(rig.Dir, "ws-source2");
        Directory.CreateDirectory(source2);
        File.WriteAllText(Path.Combine(source2, "hero_selection.lua"), "function Think() end");
        File.WriteAllText(Path.Combine(source2, "evil.exe"), "MZ");
        var first = rig.Workshop.ImportFolder(source, "5050501", "First script", "GPL-3.0", "from here");
        var second = rig.Workshop.ImportFolder(source2, "5050502", "Second script", "", "", true);
        check(first.Success && second.Success, $"admin Workshop: two items imported for the page ({first.Message} / {second.Message})");
        rig.Workshop.SetVisibility(5050501, true);
        using (var db = fixture.Factory.CreateDbContext())
        {
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050601, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = AdminAlice, Title = "Client row" });
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050602, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = AdminAlice, Title = string.Empty });
            db.SaveChanges();
        }

        Render("/admin/workshop", "/admin/workshop", "Workshop");
        Render("/admin/gcconsole", "/admin/gcconsole", "Consola del GC");
        Render("/backends", "/backends", "Backends");
        var wsEs = Html("es", "/admin/workshop");
        var wsParts = new[] { "Elementos alojados", "2 elementos.", "Filas registradas por clientes", "Omitido 1 archivo (tipo no permitido):", "(sin título)" };
        check(wsParts.All(wsEs.Contains), $"admin Workshop: Spanish list, plurals, conflict section, skipped files and empty title (missing: {string.Join(" | ", wsParts.Where(p => !wsEs.Contains(p)))})");
        var wsEn = Html("en", "/admin/workshop");
        check(wsEn.Contains("2 items. Hidden items are never served") && wsEn.Contains("Skipped 1 file (type not allowed):") && wsEn.Contains("subscribers</p>") && wsEn.Contains("(no title)"), "admin Workshop: English plurals and texts are as before");

        // The conflict flag, through the real handler.
        foreach (var lang in new[] { "en", "es" })
        {
            var browser = Fresh(lang);
            var token = Token_(browser.Get("/admin/workshop").Body);
            var ajax = new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest", ["RequestVerificationToken"] = token };
            var conflict = browser.Send(HttpMethod.Post, "/admin/workshop?handler=ImportFolder", new Dictionary<string, string> { ["folderPath"] = source, ["itemId"] = "5050601", ["title"] = "t" }, ajax);
            var cj = Pj(conflict.Body)!;
            var cm = cj["message"]!.GetValue<string>();
            check(cj["success"]!.GetValue<bool>() == false && cj["conflict"]!.GetValue<bool>() && (lang == "en" ? cm.Contains("a row a client registered") : cm.Contains("una fila registrada por un cliente")), $"admin Workshop JSON ({lang}): the conflict flag is set and the message is in {lang} ({cm[..Math.Min(80, cm.Length)]})");
            var other = browser.Send(HttpMethod.Post, "/admin/workshop?handler=ImportFolder", new Dictionary<string, string> { ["folderPath"] = "", ["itemId"] = "" }, ajax);
            var oj = Pj(other.Body)!;
            check(oj["success"]!.GetValue<bool>() == false && oj["conflict"]!.GetValue<bool>() == false, $"admin Workshop JSON ({lang}): another refusal does not set the conflict flag ({oj["message"]})");
            var ok = browser.Send(HttpMethod.Post, "/admin/workshop?handler=Visibility", new Dictionary<string, string> { ["id"] = "5050502", ["makePublic"] = "true" }, ajax);
            var okJson = Pj(ok.Body)!;
            check(okJson["success"]!.GetValue<bool>() && okJson["message"]!.GetValue<string>() == (lang == "en" ? "The item is public." : "El elemento es público."), $"admin Workshop JSON ({lang}): a done action answers in {lang} ({okJson["message"]})");
        }

        // A real fetch answer and the polled status share the message path.
        var fetchEn = Fresh("en").Send(HttpMethod.Get, "/admin/workshop?handler=FetchStatus", null, new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest" }).Body;
        var fetchEs = Fresh("es").Send(HttpMethod.Get, "/admin/workshop?handler=FetchStatus", null, new Dictionary<string, string> { ["X-Requested-With"] = "XMLHttpRequest" }).Body;
        check(fetchEn == fetchEs, $"admin Workshop JSON: an idle fetch status is the same in both languages ({fetchEn})");
        var busy = new WorkshopFetchStatus { State = "done", ItemId = 1, Message = "Busy: another steamcmd job is running.", Outcome = "Busy" };
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = es;
            var json = JsonSerializer.Serialize(Pages.Admin.WorkshopModel.FetchJson(busy));
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
            var jsonEn = JsonSerializer.Serialize(Pages.Admin.WorkshopModel.FetchJson(busy));
            check(json.Contains("Ocupado: hay otro trabajo de steamcmd en curso.") && jsonEn.Contains("Busy: another steamcmd job is running.") && json.Replace("Ocupado: hay otro trabajo de steamcmd en curso.", "x") == jsonEn.Replace("Busy: another steamcmd job is running.", "x"), "admin Workshop JSON: the fetch status message is translated and its other fields are not");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }

        // The item row sentence.
        var build = new WorkshopDotaBuild(new DateTime(2025, 5, 7, 0, 0, 0, DateTimeKind.Utc), 6860);
        uint At(int day) => (uint)new DateTimeOffset(new DateTime(2025, 5, day, 12, 0, 0, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var samples = new (uint, WorkshopDotaBuild?)[] { (0, build), (At(1), build), (At(7), build), (At(20), build), (At(20), null), (At(20), new WorkshopDotaBuild(build.DateUtc, 0)) };
        var same = true;
        var spanishOk = true;
        try
        {
            foreach (var (unix, b) in samples)
            {
                System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
                same &= AdminText.Compatibility(unix, b) == WorkshopCompatibility.Describe(unix, b);
                System.Globalization.CultureInfo.CurrentUICulture = es;
                var spanish = AdminText.Compatibility(unix, b);
                spanishOk &= unix == 0 || !Regex.IsMatch(spanish, @"\d{2}/\d{2}/\d{4}"); // one date format in the sentence
                spanishOk &= unix == 0 ? spanish.Length == 0 : spanish.StartsWith("Elemento actualizado por última vez el 2025-05-", StringComparison.Ordinal) && !EnglishWords.IsMatch(spanish) && !spanish.Contains('{') && !spanish.Contains("May");
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }

        check(same, "admin Workshop: the item sentence in English is the service's own sentence (before, around, after, no build, no client version)");
        check(spanishOk, "admin Workshop: the item sentence in Spanish has no English words and a numeric build date");

        // Counts of one: the services write "1 files" and "1 skipped"; the Spanish reads "1 archivo" and "1 omitido".
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = es;
            string T(string s) => UiText.Message(s);
            const string Tail = ". It is hidden until you show it.";
            var one = T("Imported item 5 as revision 1 (1 files)" + Tail);
            var many = T("Imported item 5 as revision 1 (3 files)" + Tail);
            var droppedOne = T("Imported item 5 as revision 1 (2 files; 1 skipped (type not allowed): a.exe)" + Tail);
            var droppedMany = T("Fetched item 5 as revision 1 (1 files; 2 skipped (type not allowed): a.exe, b.exe)" + Tail);
            var head = T("Fetched item 5 as revision 1 (1 files). It is public now.");
            check(one.Contains("(1 archivo)") && many.Contains("(3 archivos)") && droppedOne.Contains("2 archivos") && droppedOne.Contains("; 1 omitido (tipo") && droppedMany.Contains("(1 archivo; 2 omitidos (tipo") && head.Contains("(1 archivo).") && head.EndsWith("Ahora es público.", StringComparison.Ordinal),
                $"admin Spanish plurals: one reads 1 archivo / 1 omitido, many keep the plural ({one} / {droppedOne} / {droppedMany} / {head})");
            var reuse = T("Indexed 9 files (3 read, 6 unchanged). Reused 5 MB from the game's own VPK checksums; read 6 MB.");
            var spot = T("Indexed 9 files (9 read, 0 unchanged). A spot-check of the reused chunks did not match, so the whole game was read.");
            check(reuse == "Indexados 9 archivos (3 leídos, 6 sin cambios). Reutilizados 5 MB de las sumas VPK del propio juego; leídos 6 MB." && spot.Contains("se leyó el juego entero") && !EnglishWords.IsMatch(spot),
                $"admin Spanish index message: the reuse and spot-check sentences are translated ({reuse} / {spot})");
            var waitCancel = T("The index was cancelled. Launchers wait until a Check succeeds.");
            var waitFail = T("The last index failed (A file could not be read (is it locked?): a.bin). Launchers wait until a Check succeeds.");
            check(waitCancel.StartsWith("Se canceló el índice.", StringComparison.Ordinal) && waitFail.Contains("esperan") && !EnglishWords.IsMatch(waitCancel) && !EnglishWords.IsMatch(waitFail),
                $"admin Spanish index message: the launchers-wait texts are translated ({waitCancel} / {waitFail})");
            var gameOpenCheck = T("Checking for a new build... The game or a dedicated server is open, so the index is not updated. Close it and press Check.");
            check(gameOpenCheck == "Buscando una build nueva... El juego o un servidor dedicado está abierto, así que el índice no se actualiza. Ciérralo y pulsa Comprobar.",
                $"admin Spanish check toast: a Check with a game open says the index part was not done ({gameOpenCheck})");
            var ids = SkynetClientText.EnglishEntries().Select(e => (e.Key, Text: rm.GetString(e.Key, es) ?? string.Empty)).Where(e => Regex.IsMatch(e.Text, @"\bids?\b")).Select(e => e.Key).ToList();
            check(ids.Count == 0, $"Spanish writes ID in capitals everywhere{(ids.Count > 0 ? " (" + string.Join(", ", ids.Take(5)) + ")" : "")}");
            check(T("steamcmd was not found at the configured path.") == "No se encontró steamcmd en la ruta configurada." && T("Import refused: only app 570 is supported") == "Importación rechazada: solo se admite la app 570" && T("The last index failed (A file disappeared while indexing: x.pak) and the previous one is still served. You can try again.").Contains("Un archivo desapareció durante la indexación: x.pak"), "admin Spanish: fixed service sentences and reasons nested in a sentence are translated");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }

        // ---- no read of English text left in the admin scripts (source) -------------------------------------------------------------
        var root = FindSourceRoot();
        if (root != null)
        {
            var scripts = new[] { "Admin/Index.cshtml", "Admin/Dota.cshtml", "Admin/Dota/_Updates.cshtml", "Admin/Workshop.cshtml" };
            var textReads = new List<string>();
            foreach (var relative in scripts)
            {
                var lineNo = 0;
                foreach (var line in File.ReadAllLines(Path.Combine(root, "Pages", relative.Replace('/', Path.DirectorySeparatorChar))))
                {
                    lineNo++;
                    if (Regex.IsMatch(line, @"\b(message|textContent|text)\b[^;]*\.(indexOf|includes|startsWith|endsWith|match|search)\(") || Regex.IsMatch(line, @"\.(message|textContent|lastImportAt|lastResultMessage|phaseText)\s*(===|!==|==|!=)\s*['""]") || Regex.IsMatch(line, @"\b(textContent|innerText)\b(\.\w+\([^)]*\))*\s*(===|!==|==|!=)\s*['""]"))
                    {
                        textReads.Add($"{relative}:{lineNo}");
                    }
                }
            }

            check(textReads.Count == 0, $"admin scripts: nothing reads a message or a displayed text to decide what to do{(textReads.Count > 0 ? " (" + string.Join(", ", textReads) + ")" : "")}");
            check(Regex.IsMatch("if (x.message.indexOf('a') >= 0) {", @"\b(message|textContent|text)\b[^;]*\.(indexOf|includes|startsWith|endsWith|match|search)\(") && Regex.IsMatch("x.lastImportAt !== 'never'", @"\.(message|textContent|lastImportAt|lastResultMessage|phaseText)\s*(===|!==|==|!=)\s*['""]") && Regex.IsMatch("var wasAdmin = badge && badge.textContent.trim() === 'Admin';", @"\b(textContent|innerText)\b(\.\w+\([^)]*\))*\s*(===|!==|==|!=)\s*['""]") && Regex.IsMatch("if (el.innerText == 'x') {", @"\b(textContent|innerText)\b(\.\w+\([^)]*\))*\s*(===|!==|==|!=)\s*['""]"), "admin scripts: the text-read rule sees what it is for (a badge text compared with a literal too)");
        }

        // ---- the launcher API is the same under both languages ----------------------------------------------------------------------
        foreach (var path in new[] { "/api/updates/570/info", "/api/updates/570/manifest/1", "/api/updates/999/info" })
        {
            (HttpStatusCode, string) Get(string lang)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("Authorization", "Bearer tok-user");
                request.Headers.Add("Cookie", $"{SkynetLocalization.CookieName}={lang}");
                request.Headers.TryAddWithoutValidation("Accept-Language", lang == "es" ? "es-ES,es;q=0.9" : "en-US");
                var response = http.SendAsync(request).GetAwaiter().GetResult();
                return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }

            var a = Get("en");
            var b = Get("es");
            check(a.Item1 == b.Item1 && a.Item2 == b.Item2 && (int)a.Item1 < 500, $"launcher API {path}: status and body are byte-identical under en and es ({(int)a.Item1}, {a.Item2.Length} chars)");
        }
    }

    private static JsonNode Pj(string body)
    {
        if (!body.StartsWith('{') && !body.StartsWith('[')) throw new InvalidOperationException("a JSON answer was expected, got: " + body[..Math.Min(300, body.Length)]);
        return JsonNode.Parse(body)!;
    }

    private static string Token_(string html) => Regex.Match(html, @"__RequestVerificationToken[^>]*value=""([^""]+)""").Groups[1].Value;

    /// <summary>Every public property of both snapshots is copied by the localizing copy (sample values, English).</summary>
    private static bool SnapshotRoundTrip()
    {
        object Fill(Type type)
        {
            var instance = Activator.CreateInstance(type)!;
            foreach (var property in type.GetProperties().Where(p => p.SetMethod != null))
            {
                var t = property.PropertyType;
                object? value = t == typeof(string) ? "x" + property.Name : t == typeof(bool) ? true : t == typeof(int) ? 7 : t == typeof(long) ? 8L : t == typeof(uint) ? 9u : t == typeof(ulong) ? 10UL : t == typeof(double) ? 11.5 : t == typeof(IReadOnlyList<string>) ? new List<string> { "w1", "w2" } : null;
                if (value == null) return null!;
                property.SetValue(instance, value);
            }

            return instance;
        }

        bool Same(object a, object b) => JsonSerializer.Serialize(a, a.GetType()) == JsonSerializer.Serialize(b, b.GetType());
        var update = (GameUpdateSnapshot)Fill(typeof(GameUpdateSnapshot));
        var content = (ContentSnapshot)Fill(typeof(ContentSnapshot));
        return update != null && content != null && Same(update, AdminText.Localize(update)) && Same(content, AdminText.Localize(content));
    }
}
