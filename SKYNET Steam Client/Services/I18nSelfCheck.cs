using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// `SKYNET Steam Client.exe --verify-i18n [--out file]`: self-check of the interface language infrastructure (<see cref="Loc"/>, the
/// first-launch detection, the config key). No window, no config load, nothing on disk; it runs before App loads the real config.
/// </summary>
internal static partial class I18nSelfCheck
{
    private static int _n, _bad;
    private static TextWriter _out = Console.Out;

    private static void Check(bool ok, string what) { _n++; if (!ok) _bad++; _out.WriteLine((ok ? "i18n ok: " : "i18n FAIL: ") + what); _out.Flush(); }

    private sealed class Throwing { public override string ToString() => throw new InvalidOperationException("boom"); }

    private static Dictionary<string, string> D(params string[] kv)
    {
        var d = new Dictionary<string, string>();
        for (var i = 0; i + 1 < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }

    public static int Run(string[] args)
    {
        string? outFile = null;
        string? srcDir = null, shotsDir = null;
        for (var i = 0; i < args.Length - 1; i++) { if (args[i] == "--out") outFile = args[i + 1]; if (args[i] == "--src") srcDir = args[i + 1]; if (args[i] == "--shots") shotsDir = args[i + 1]; }
        _out = outFile != null ? new StreamWriter(outFile, false, new UTF8Encoding(false)) { AutoFlush = true } : new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var real = Path.Combine(ConfigStore.RootDir, "config.json");
        var before = Stamp(real) + "|" + Stamp(Path.Combine(ConfigStore.RootDir, "launcher.log"));
        try { All(); Packs(); Ui(srcDir, shotsDir); }
        catch (Exception ex) { Check(false, "the check itself threw: " + ex); }
        finally { Loc.SetLanguage("en"); }
        Check(Stamp(real) + "|" + Stamp(Path.Combine(ConfigStore.RootDir, "launcher.log")) == before, "guard: the real launcher config path was not touched (this check never uses ConfigStore.Load/Save, only its JSON options)");
        _out.WriteLine("i18n: " + _n + " checks, " + _bad + " problems");
        _out.Flush();
        return _bad == 0 ? 0 : 1;
    }

    private static string Stamp(string path)
    {
        try { var f = new FileInfo(path); return f.Exists ? f.Length + "/" + f.LastWriteTimeUtc.Ticks : "absent"; } catch { return "unreadable"; }
    }

    private static void All()
    {
        // default
        Check(Loc.Language == "en", "default: the language is English until something sets it");

        // detection table
        var table = new (string? Name, string Want)[]
        {
            ("es", "es"), ("es-ES", "es"), ("es-MX", "es"), ("es-419", "es"), ("ES-ar", "es"), ("en-US", "en"), ("pt-BR", "en"), ("ca-ES", "en"),
            ("gl-ES", "en"), ("eu-ES", "en"), ("de", "en"), ("fr-FR", "en"), ("zh-Hans-CN", "en"), ("esperanto", "en"), ("", "en"), ("  ", "en"), (null, "en"),
        };
        foreach (var (name, want) in table) Check(Loc.Detect(name) == want, "detect: '" + (name ?? "null") + "' => " + want);
        Check(Loc.Detect(CultureInfo.InvariantCulture) == "en" && Loc.Detect((CultureInfo?)null) == "en", "detect: the invariant culture and null culture => en");
        Check(Loc.Detect(new CultureInfo("es-MX")) == "es" && Loc.Detect(new CultureInfo("ca-ES")) == "en", "detect: CultureInfo overload agrees with the name overload");

        // real tables: Spanish keys exist in English, placeholders and plural pairs agree
        var en = Loc.EnglishTable; var es = Loc.SpanishTable;
        var ph = new Regex(@"\{(\d+)\}");
        string Ph(string s) => string.Join(",", ph.Matches(s).Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        Check(es.Keys.All(en.ContainsKey), "tables: every Spanish key exists in English");
        Check(es.All(kv => kv.Value.Trim().Length > 0) && en.All(kv => kv.Value.Length > 0), "tables: no empty value");
        Check(es.All(kv => Ph(kv.Value) == Ph(en[kv.Key])), "tables: the placeholder sets of each Spanish text match English");
        Check(en.Keys.Where(k => k.EndsWith(".one")).All(k => en.ContainsKey(k.Substring(0, k.Length - 4) + ".other")) && en.Keys.Where(k => k.EndsWith(".other")).All(k => en.ContainsKey(k.Substring(0, k.Length - 6) + ".one")), "tables: plural keys come in .one/.other pairs");
        Check(Loc.T("Loc.NativeName") == "English", "tables: the infrastructure key resolves in English");

        // fallback, placeholders, plural: with a synthetic catalog
        using (Loc.OverrideForCheck(
            D("k.hi", "Hello", "k.only_en", "English only", "k.fmt", "{0} of {1}", "k.bad", "oops {", "g.one", "{0} game", "g.other", "{0} games", "g.more", "{0} item(s), {1}"),
            D("k.hi", "Hola", "k.fmt", "{0} de {1}", "k.empty", "x", "g.one", "{0} juego", "g.other", "{0} juegos")))
        {
            Check(Loc.T("k.hi") == "Hello" && Loc.T("k.fmt", 2, 5) == "2 of 5", "english: text and {0} placeholders");
            Loc.SetLanguage("es");
            Check(Loc.T("k.hi") == "Hola" && Loc.T("k.fmt", 2, 5) == "2 de 5", "spanish: text and placeholders");
            Check(Loc.T("k.only_en") == "English only", "fallback: a key missing in Spanish gives the English text");
            Check(Loc.T("no.such.key") == "no.such.key" && Loc.T("") == "", "fallback: an unknown key gives the key, never throws");
            Check(Loc.T("k.fmt") == "{0} de {1}" && Loc.T("k.fmt", 1) == "{0} de {1}", "format: fewer arguments than placeholders does not throw");
            Loc.SetLanguage("en");
            Check(Loc.T("k.bad", 1) == "oops {", "format: a malformed template returns the unformatted text");
            Check(Loc.T("k.fmt", new Throwing(), 1) == "{0} of {1}", "format: an argument whose ToString() throws returns the unformatted text, never throws");
            Check(Loc.T("k.fmt", 1234567.5, "x") == "1234567.5 of x", "format: numbers are invariant (no thousands separator or culture decimal)");
            var old = CultureInfo.CurrentCulture;
            try { CultureInfo.CurrentCulture = new CultureInfo("es-ES"); Check(Loc.T("k.fmt", 1.5, 2) == "1.5 of 2", "format: a Spanish thread culture does not change the output"); }
            finally { CultureInfo.CurrentCulture = old; }
            Check(Loc.N("g.one", "g.other", 1) == "1 game" && Loc.N("g.one", "g.other", 0) == "0 games" && Loc.N("g.one", "g.other", 2) == "2 games" && Loc.N("g.one", "g.other", -1) == "-1 games", "plural: 1 is one, 0/2/negative are other (English)");
            Loc.SetLanguage("es");
            Check(Loc.N("g.one", "g.other", 1) == "1 juego" && Loc.N("g.one", "g.other", 3) == "3 juegos", "plural: same rule in Spanish");
            Check(Loc.N("g.more", "g.more", 4, "z") == "4 item(s), z", "plural: extra arguments follow the count as {1}");
            Loc.SetLanguage("en");

            // events
            var fired = 0; Action h = () => fired++;
            Loc.LanguageChanged += h;
            try
            {
                Loc.SetLanguage("es"); Loc.SetLanguage("es"); Loc.SetLanguage("ES");
                Check(fired == 1 && Loc.Language == "es", "event: switching to es fires once, setting es again does not");
                Loc.SetLanguage("fr"); Loc.SetLanguage(null);
                Check(fired == 2 && Loc.Language == "en", "event: an unsupported or null language means en and fires once");
                Action bad = () => throw new InvalidOperationException("bad subscriber");
                var after = 0; Action later = () => after++;
                Loc.LanguageChanged += bad; Loc.LanguageChanged += later;
                try
                {
                    Check(Loc.SetLanguage("es") && Loc.Language == "es" && after == 1, "event: a throwing subscriber does not break the switch nor stop the later subscribers");
                }
                finally { Loc.LanguageChanged -= bad; Loc.LanguageChanged -= later; }
                Loc.SetLanguage("en");

                // ordering: concurrent setters, the events arrive as the languages were applied
                var seq = new List<string>(); Action rec = () => { lock (seq) seq.Add(Loc.Language); };
                Loc.LanguageChanged += rec;
                try
                {
                    var setters = Enumerable.Range(0, 4).Select(t => Task.Run(() => { for (var i = 0; i < 2000; i++) Loc.SetLanguage(((i + t) & 1) == 0 ? "es" : "en"); })).ToArray();
                    var ok = Task.WaitAll(setters, 20000);
                    List<string> copy; lock (seq) copy = new List<string>(seq);
                    var alternates = true; for (var i = 1; i < copy.Count; i++) if (copy[i] == copy[i - 1]) alternates = false;
                    Check(ok && copy.Count > 0 && alternates && copy[copy.Count - 1] == Loc.Language, "event: concurrent SetLanguage calls raise events in order (strictly alternating, last one matches the final language)");
                }
                finally { Loc.LanguageChanged -= rec; }
                Loc.SetLanguage("en");
            }
            finally { Loc.LanguageChanged -= h; }

            // thread safety smoke: readers while another thread flips the language
            var errors = 0; var stop = false;
            var flipper = new Thread(() => { var i = 0; while (!Volatile.Read(ref stop)) Loc.SetLanguage((i++ & 1) == 0 ? "es" : "en"); }) { IsBackground = true };
            flipper.Start();
            var readers = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 20000; i++)
                {
                    var t = Loc.T("k.hi"); var f = Loc.T("k.fmt", i, 1); var p = Loc.N("g.one", "g.other", i % 3);
                    if ((t != "Hello" && t != "Hola") || !(f == i + " of 1" || f == i + " de 1") || !(p.EndsWith("game") || p.EndsWith("games") || p.EndsWith("juego") || p.EndsWith("juegos"))) Interlocked.Increment(ref errors);
                }
            })).ToArray();
            var done = Task.WaitAll(readers, 20000);
            Volatile.Write(ref stop, true); flipper.Join(5000);
            Check(done && errors == 0, "threads: concurrent readers while the language flips never see a torn or failed result");
        }
        Check(Loc.Language == "en", "scope: the override restored English");

        // config round trip and the start-up rule
        var o = ConfigStore.JsonOpts;
        var withKey = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(new AppConfig { UiLanguage = "es" }, o), o)!;
        var jsonNo = JsonSerializer.Serialize(new AppConfig(), o);
        var without = JsonSerializer.Deserialize<AppConfig>(jsonNo, o)!;
        var oldFile = JsonSerializer.Deserialize<AppConfig>("{\"serverUrl\":\"http://x/\",\"games\":[]}", o)!;
        Check(withKey.UiLanguage == "es" && JsonSerializer.Serialize(withKey, o).Contains("\"uiLanguage\": \"es\""), "config: uiLanguage round-trips under the camelCase key 'uiLanguage'");
        Check(without.UiLanguage == null && oldFile.UiLanguage == null && oldFile.ServerUrl == "http://x/", "config: a config without the key reads as null (never chosen)");
        Check(!jsonNo.Contains("\"language\""), "config: the per-game Language setting is a different key and is not touched");

        var saves = 0;
        var cfg = new AppConfig();
        Loc.ApplyStartup(cfg, new CultureInfo("es-MX"), () => saves++);
        Check(cfg.UiLanguage == "es" && saves == 1 && Loc.Language == "es", "startup: key absent + Spanish Windows => detected, persisted once, applied");
        Loc.SetLanguage("en");
        cfg = new AppConfig(); saves = 0;
        Loc.ApplyStartup(cfg, new CultureInfo("de-DE"), () => saves++);
        Check(cfg.UiLanguage == "en" && saves == 1 && Loc.Language == "en", "startup: key absent + German Windows => en persisted (so a later Windows change does not re-detect)");
        cfg = new AppConfig { UiLanguage = "en" }; saves = 0;
        Loc.ApplyStartup(cfg, new CultureInfo("es-ES"), () => saves++);
        Check(cfg.UiLanguage == "en" && saves == 0 && Loc.Language == "en", "startup: a saved value wins over the system language and is not rewritten");
        cfg = new AppConfig { UiLanguage = "es" }; saves = 0;
        Loc.ApplyStartup(cfg, new CultureInfo("en-US"), () => saves++);
        Check(cfg.UiLanguage == "es" && saves == 0 && Loc.Language == "es", "startup: a saved es wins over an English system");
        Loc.SetLanguage("en");
        cfg = new AppConfig { UiLanguage = "klingon" }; saves = 0;
        Loc.ApplyStartup(cfg, new CultureInfo("es-ES"), () => saves++);
        Check(cfg.UiLanguage == "klingon" && saves == 0 && Loc.Language == "en", "startup: an unknown hand-edited value means English and is left alone");
        foreach (var hand in new[] { "es-MX", "ES_es", "ES", " es " })
        {
            Loc.SetLanguage("en"); cfg = new AppConfig { UiLanguage = hand }; saves = 0;
            Loc.ApplyStartup(cfg, new CultureInfo("en-US"), () => saves++);
            Check(cfg.UiLanguage == hand && saves == 0 && Loc.Language == "es", "startup: a hand-edited '" + hand + "' means Spanish and is left alone");
        }
        foreach (var junk in new[] { "esperanto", "e", "en-ES", "_es", "xx_es" })
        {
            Loc.SetLanguage("en"); cfg = new AppConfig { UiLanguage = junk }; saves = 0;
            Loc.ApplyStartup(cfg, new CultureInfo("es-ES"), () => saves++);
            Check(cfg.UiLanguage == junk && saves == 0 && Loc.Language == "en", "startup: a hand-edited '" + junk + "' means English and is left alone");
        }
        Check(Loc.Detect("es_MX") == "es" && Loc.Detect("ES_es") == "es" && Loc.Detect("en_US") == "en", "detect: an underscore separator is accepted like the dash");
        Loc.SetLanguage("en");
        cfg = new AppConfig { UiLanguage = "es" };
        Loc.ApplyStartup(cfg, null, () => throw new IOException("disk"));
        Check(Loc.Language == "es", "startup: a failing save does not stop the language from applying");
        cfg = new AppConfig();
        Loc.SetLanguage("en");
        Loc.ApplyStartup(cfg, new CultureInfo("es-ES"), () => throw new IOException("disk"));
        Check(cfg.UiLanguage == "es" && Loc.Language == "es", "startup: detection applies even when persisting fails");
        Loc.SetLanguage("en");
    }
}
