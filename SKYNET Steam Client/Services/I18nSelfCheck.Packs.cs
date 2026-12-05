using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SKYNET.Client.Services;

/// <summary>Drop-in language packs: a fake Russian pack in a temporary folder (never the launcher's own folder).</summary>
internal static partial class I18nSelfCheck
{
    private const string RuNative = "\u0420\u0443\u0441\u0441\u043a\u0438\u0439";

    private static void Packs()
    {
        var baseDir = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var dir = Path.Combine(string.IsNullOrWhiteSpace(baseDir) ? Path.GetTempPath() : baseDir, "skynet-i18n-packs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var en = Loc.EnglishTable;
            var someKey = en.Keys.First(k => k.StartsWith("Options.", StringComparison.Ordinal) && !en[k].Contains("{"));
            var otherKey = en.Keys.First(k => k != someKey && k != "Loc.NativeName" && !k.EndsWith(".one") && !k.EndsWith(".other") && !en[k].Contains("{"));
            string Json(params string[] kv) { var d = D(kv); return JsonSerializer.Serialize(d); }
            File.WriteAllText(Path.Combine(dir, "ru.json"), Json("Loc.NativeName", RuNative, someKey, "\u041d\u0430\u0441\u0442\u0440\u043e\u0439\u043a\u0438", "Options.Found", "\u041d\u0430\u0439\u0434\u0435\u043d\u043e: {0}"), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "broken.json"), "{ nope");
            File.WriteAllText(Path.Combine(dir, "de.json"), Json(someKey, "Einstellungen"));   // no native name
            File.WriteAllText(Path.Combine(dir, "x.json"), Json("Loc.NativeName", "X"));       // not a language code
            File.WriteAllText(Path.Combine(dir, "list.json"), "[\"a\"]");                       // not an object
            File.WriteAllText(Path.Combine(dir, "pt-BR.json"), Json("Loc.NativeName", "Portugu\u00eas (Brasil)", someKey, "Op\u00e7\u00f5es"));
            var log = new List<string>();
            using (Loc.SnapshotForCheck())
            {
                var count = Loc.LoadDropIns(dir, log.Add);
                Check(count == 2 && Loc.Languages.SequenceEqual(new[] { "en", "es", "pt-br", "ru" }), "packs: ru and pt-BR are discovered, the broken, nameless, misnamed and non-object files are skipped (" + string.Join(",", Loc.Languages) + ")");
                Check(log.Count(l => l.Contains("skipped")) == 4 && log.Any(l => l.Contains("broken.json")) && log.Any(l => l.Contains("de.json")), "packs: every skipped file leaves a log line (" + log.Count + " lines)");
                Check(Loc.NativeName("ru") == RuNative && Loc.NativeName("es") == "Espa\u00f1ol" && Loc.NativeName("en") == "English" && Loc.NativeName("pt-BR") == "Portugu\u00eas (Brasil)", "packs: native names of built-in and drop-in languages");
                Check(Loc.Detect("ru-RU") == "ru" && Loc.Detect("RU") == "ru" && Loc.Detect("ru_RU") == "ru" && Loc.Detect("pt-BR") == "pt-br" && Loc.Detect("pt-PT") == "pt-br" && Loc.Detect("es-MX") == "es" && Loc.Detect("de-DE") == "en" && Loc.Detect(new CultureInfo("ru-RU")) == "ru", "packs: Detect picks the best discovered language by code, then primary subtag, else English");
                Loc.SetLanguage("ru");
                Check(Loc.Language == "ru" && Loc.T(someKey) == "\u041d\u0430\u0441\u0442\u0440\u043e\u0439\u043a\u0438" && Loc.T("Options.Found", "x") == "\u041d\u0430\u0439\u0434\u0435\u043d\u043e: x", "packs: a pack text and its {0} placeholder are used");
                Check(Loc.T(otherKey) == en[otherKey], "packs: a key the pack lacks falls back to English");
                Check(Loc.EnglishText("Options.Found", "x") == "Found: x", "packs: the English copy for logs stays English whatever the language is");
                Check(Loc.T("No.Such.Key") == "No.Such.Key", "packs: an unknown key returns the key");
                Loc.SetLanguage("en");
                Check(Loc.T(someKey) == en[someKey], "packs: English is unchanged by a pack");
                Loc.SetLanguage("es");
                Check(Loc.T(someKey) == Loc.SpanishTable[someKey], "packs: Spanish is unchanged by another pack");
                Loc.SetLanguage("zz");
                Check(Loc.Language == "en", "packs: an unknown language code is English");
                Loc.SetLanguage("en");

                var template = Path.Combine(dir, "template", "template.json");
                Loc.ExportTemplate(template);
                var exported = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(template, Encoding.UTF8))!;
                Check(exported.Count == en.Count && en.All(kv => exported.TryGetValue(kv.Key, out var v) && v == kv.Value), "packs: the exported template is the complete English table (" + exported.Count + " keys)");

                // A bad placeholder in a pack shows the English text, never a literal {0}.
                File.WriteAllText(Path.Combine(dir, "sv.json"), Json("Loc.NativeName", "Svenska", "Options.Found", "Hittade {0} {1}"));
                Loc.LoadDropIns(dir);
                Loc.SetLanguage("sv");
                Check(Loc.Language == "sv" && Loc.T("Options.Found", "x") == "Found: x", "packs: a bad placeholder in a pack falls back to the English template (" + Loc.T("Options.Found", "x") + ")");
                Loc.SetLanguage("en");

                // A pack for a built-in code overrides only the keys it has.
                File.WriteAllText(Path.Combine(dir, "es.json"), Json(someKey, "Opciones propias"));
                Loc.LoadDropIns(dir);
                Loc.SetLanguage("es");
                Check(Loc.T(someKey) == "Opciones propias" && Loc.T(otherKey) == Loc.SpanishTable[otherKey] && Loc.NativeName("es") == "Espa\u00f1ol", "packs: a pack for es overrides only its keys and keeps the native name");
                File.WriteAllText(Path.Combine(dir, "en.json"), Json(someKey, "Hijack"));
                Loc.LoadDropIns(dir);
                Loc.SetLanguage("en");
                Check(Loc.T(someKey) == en[someKey], "packs: English cannot be replaced");
                Check(Loc.LoadDropIns(Path.Combine(dir, "missing-folder"), log.Add) == 0 && Loc.LoadDropIns(null) == 0, "packs: a missing folder is not an error");
            }

            Check(Loc.Languages.SequenceEqual(new[] { "en", "es" }) && Loc.Language == "en", "packs: after the scope only the built-in languages remain");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }
}
