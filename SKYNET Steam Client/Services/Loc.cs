using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// UI language of the launcher. WPF-free and thread-safe: no reference to Application.Resources, so worker threads, the headless launch and the
/// self-checks all use it. English is always available (it is the neutral source, in code: <see cref="LocStrings"/>). Every other language is a table
/// found at start-up: the built-in Spanish table and any drop-in pack <c>languages\&lt;code&gt;.json</c> next to the exe (<see cref="LoadDropIns"/>);
/// a key a language lacks falls back to English, and an unknown key returns itself. The language is "en" until something calls
/// <see cref="SetLanguage"/> (only App.OnStartup does), so every self-check and headless context stays English.
/// Placeholders are positional, <c>{0}</c> style, formatted with the invariant culture (numbers and sizes look the same in both languages).
/// This is the interface language only; the per-game steam_api.ini Language setting is unrelated.
/// </summary>
public static class Loc
{
    public const string English = "en", Spanish = "es";

    private static readonly object _gate = new();

    // The tables are replaced as a whole (never mutated) so readers need no lock. Keys are lower-case language codes; "en" is always present.
    private sealed class Catalog
    {
        public Catalog(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tables)
        {
            Tables = tables;
            En = tables[English];
            Codes = tables.Keys.OrderBy(c => c == English ? 0 : 1).ThenBy(c => c, StringComparer.Ordinal).ToList();
        }
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Tables { get; }
        public IReadOnlyDictionary<string, string> En { get; }
        public IReadOnlyList<string> Codes { get; }
        public IReadOnlyDictionary<string, string>? Table(string code) => Tables.TryGetValue(code, out var t) ? t : null;
    }

    private static Catalog BuiltIn() => new(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal) { [English] = LocStrings.En, [Spanish] = LocStrings.Es });

    private static volatile Catalog _catalog = BuiltIn();
    private static volatile string _language = English;

    /// <summary>The code of the current language: one of <see cref="Languages"/> ("en" until something selects another).</summary>
    public static string Language => _language;

    /// <summary>The codes of every available language (English first, then built-in and drop-in ones).</summary>
    public static IReadOnlyList<string> Languages => _catalog.Codes;

    /// <summary>Raised after the language really changed (not when set to the current value), on the thread that called <see cref="SetLanguage"/>, in the order the languages were set.</summary>
    public static event Action? LanguageChanged;

    /// <summary>Selects the language by <see cref="Detect(string?)"/> (a code, or a culture name such as "es-MX"); anything unknown is English. Returns true when it changed.</summary>
    public static bool SetLanguage(string? language)
    {
        var next = Detect(language);
        // One lock covers the swap and the notification, so events arrive in the order the languages were set (a handler that sets the language
        // again on its own thread re-enters it). Each subscriber is isolated: one that throws never stops the others.
        lock (_gate)
        {
            if (_language == next) return false;
            _language = next;
            var handlers = LanguageChanged;
            if (handlers != null)
                foreach (var h in handlers.GetInvocationList())
                {
                    try { ((Action)h)(); } catch { /* a bad subscriber never breaks the switch */ }
                }
            return true;
        }
    }

    /// <summary>Text of a key in the current language when it has one, else English, else the key itself. Never throws.</summary>
    public static string T(string key)
    {
        if (key == null) return "";
        var c = _catalog;
        if (_language != English && c.Table(_language) is { } table && table.TryGetValue(key, out var own) && own.Length > 0) return own;
        return c.En.TryGetValue(key, out var en) ? en : key;
    }

    /// <summary>Same with <c>{0}</c>-style arguments (invariant culture). A malformed template returns the unformatted text instead of throwing.</summary>
    public static string T(string key, params object?[] args)
    {
        var text = T(key);
        if (args == null || args.Length == 0) return text;
        try { return string.Format(CultureInfo.InvariantCulture, text, Resolve(args, false)); }
        catch (Exception)
        {
            // A broken translation (bad placeholders) shows the English text instead; only when that fails too is the unformatted text returned.
            if (_language != English && _catalog.En.TryGetValue(key, out var en))
            {
                try { return string.Format(CultureInfo.InvariantCulture, en, Resolve(args, false)); } catch (Exception) { }
            }
            return text;   // malformed template or an argument whose ToString() throws
        }
    }

    /// <summary>
    /// The English text of a key with its arguments, whatever the interface language is. For the English copy that code keeps next to a message key
    /// (<c>ApplyResult.Message</c>, <c>UpdateStatus.Detail</c>): logs and the self-checks read English, the window renders the key in the current language.
    /// </summary>
    internal static string EnglishText(string key, params object?[] args)
    {
        var text = _catalog.En.TryGetValue(key ?? "", out var en) ? en : key ?? "";
        if (args == null || args.Length == 0) return text;
        try { return string.Format(CultureInfo.InvariantCulture, text, Resolve(args, true)); }
        catch (Exception) { return text; }
    }

    /// <summary>A <see cref="LocText"/> argument (a message inside a message) is rendered in the language of the outer text; anything else is passed on as it is.</summary>
    private static object?[] Resolve(object?[] args, bool english)
    {
        if (!args.Any(a => a is LocText)) return args;
        return args.Select(a => a is LocText t ? (english ? t.English : t.Display) : a).ToArray();
    }

    /// <summary>Plural pair (one/other, both languages): <paramref name="n"/> == 1 picks <paramref name="keyOne"/>, anything else (0 included) <paramref name="keyOther"/>. {0} is the count; extra arguments follow as {1}...</summary>
    public static string N(string keyOne, string keyOther, long n, params object?[] more)
    {
        var args = new object?[1 + (more?.Length ?? 0)];
        args[0] = n;
        if (more != null) Array.Copy(more, 0, args, 1, more.Length);
        return T(n == 1 ? keyOne : keyOther, args);
    }

    /// <summary>Name of a language in that language itself ("English", "Espa\u00f1ol", "\u0420\u0443\u0441\u0441\u043a\u0438\u0439"), the same text whichever language is active; for the language selector. Unknown codes give English.</summary>
    public static string NativeName(string? language)
    {
        var c = _catalog;
        var t = c.Table(Detect(language)) ?? c.En;
        return t.TryGetValue(NativeNameKey, out var n) && n.Length > 0 ? n : (language ?? English);
    }

    public const string NativeNameKey = "Loc.NativeName";

    // ---- first-launch detection

    /// <summary>
    /// Language for a language code or a system UI culture name: the available language with the same code, else the one with the same primary
    /// subtag ("es-MX" gives "es", "ru-RU" gives "ru" when a Russian pack is installed), else "en" (Catalan, Galician and Basque get English, they are not Spanish).
    /// Null, empty and the invariant culture give "en". The separator may be a dash or an underscore; any case. Pure; reads nothing from the machine.
    /// </summary>
    public static string Detect(string? cultureName) => Detect(cultureName, _catalog);

    private static string Detect(string? cultureName, Catalog catalog)
    {
        if (string.IsNullOrWhiteSpace(cultureName)) return English;
        var name = cultureName!.Trim().Replace('_', '-').ToLowerInvariant();
        if (catalog.Tables.ContainsKey(name)) return name;
        var first = name.Split('-')[0];
        if (catalog.Tables.ContainsKey(first)) return first;
        foreach (var code in catalog.Codes)
            if (code.Split('-')[0] == first) return code;
        return English;
    }

    public static string Detect(CultureInfo? culture) => Detect(culture?.Name);

    /// <summary>
    /// Start-up rule, run once after the config is loaded and before any window or tray exists (never in the headless launch or the self-check
    /// paths). An empty/absent <see cref="AppConfig.UiLanguage"/> is detected from the Windows display language and saved once; a stored value
    /// always wins and is never rewritten (an unknown hand-edited value just means English). Then the language is applied.
    /// </summary>
    public static void ApplyStartup(AppConfig config, CultureInfo? systemUi, Action save)
    {
        if (string.IsNullOrWhiteSpace(config.UiLanguage))
        {
            config.UiLanguage = Detect(systemUi);
            try { save(); } catch { /* best-effort, like the config store */ }
        }
        SetLanguage(config.UiLanguage);
    }

    // ---- checks

    /// <summary>Self-check only: how many handlers are subscribed to <see cref="LanguageChanged"/> (a closed window must leave none behind).</summary>
    internal static int SubscriberCount => LanguageChanged?.GetInvocationList().Length ?? 0;

    /// <summary>True when the key exists in the English table (the complete one): a message code this build does not know is not rendered.</summary>
    internal static bool Has(string key) => key != null && _catalog.En.ContainsKey(key);

    internal static IReadOnlyDictionary<string, string> EnglishTable => _catalog.En;
    internal static IReadOnlyDictionary<string, string> SpanishTable => _catalog.Table(Spanish) ?? new Dictionary<string, string>();
    internal static IReadOnlyDictionary<string, string>? TableOf(string code) => _catalog.Table(code);

    /// <summary>Self-check only: swaps the tables for the lifetime of the returned scope (language back to English on dispose).</summary>
    internal static IDisposable OverrideForCheck(IReadOnlyDictionary<string, string> en, IReadOnlyDictionary<string, string> es)
    {
        var old = _catalog;
        _catalog = new Catalog(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal) { [English] = en, [Spanish] = es });
        return new Restore(old);
    }

    /// <summary>Self-check only: the built-in tables plus the given extra languages, for the lifetime of the returned scope.</summary>
    internal static IDisposable AddForCheck(string code, IReadOnlyDictionary<string, string> table)
    {
        var old = _catalog;
        var tables = old.Tables.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal); tables[code] = table;
        _catalog = new Catalog(tables);
        return new Restore(old);
    }

    // ---- drop-in language packs

    private const long MaxPackBytes = 4 * 1024 * 1024;
    private static readonly Regex PackCode = new Regex("^[a-z]{2,3}(-[a-z0-9]{2,8}){0,2}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Registers the drop-in packs of a folder: every <c>&lt;code&gt;.json</c> is a flat <c>{"Key":"text"}</c> object with the required
    /// <see cref="NativeNameKey"/> (same key names and {0} placeholders as the English table; see <see cref="ExportTemplate"/>). A pack for a built-in
    /// code (es) overrides the keys it has. A malformed file, an invalid code or a pack without a native name is skipped with a line to
    /// <paramref name="log"/>; nothing here throws. Returns the number of packs registered. Meant to run once at start-up, before the language is applied.
    /// </summary>
    public static int LoadDropIns(string? folder, Action<string>? log = null)
    {
        var loaded = 0;
        if (string.IsNullOrWhiteSpace(folder)) return 0;
        string[] files;
        try
        {
            if (!Directory.Exists(folder)) return 0;
            files = Directory.GetFiles(folder, "*.json");
        }
        catch (Exception ex) { log?.Invoke("Language packs: cannot read " + folder + ": " + ex.Message); return 0; }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            var tables = _catalog.Tables.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                try
                {
                    var code = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                    if (!PackCode.IsMatch(code)) { log?.Invoke("Language pack skipped (" + name + "): the file name must be a language code such as ru or pt-BR."); continue; }
                    if (new FileInfo(file).Length > MaxPackBytes) { log?.Invoke("Language pack skipped (" + name + "): larger than " + MaxPackBytes / 1024 + " KB."); continue; }
                    var map = ParsePack(File.ReadAllText(file, System.Text.Encoding.UTF8), out var problem);
                    if (map == null) { log?.Invoke("Language pack skipped (" + name + "): " + problem); continue; }
                    var builtIn = tables.TryGetValue(code, out var existing);
                    if (!map.TryGetValue(NativeNameKey, out var native) || string.IsNullOrWhiteSpace(native))
                    {
                        if (!builtIn) { log?.Invoke("Language pack skipped (" + name + "): the required key " + NativeNameKey + " is missing."); continue; }
                    }
                    else if (native.Trim().Length > 40 || native.Any(char.IsControl)) { log?.Invoke("Language pack skipped (" + name + "): " + NativeNameKey + " must be a short plain name."); continue; }
                    if (code == English) { log?.Invoke("Language pack skipped (" + name + "): English is built in and cannot be replaced."); continue; }
                    var merged = builtIn ? new Dictionary<string, string>(existing!.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var kv in map) if (kv.Value.Length > 0) merged[kv.Key] = kv.Value;
                    tables[code] = merged;
                    loaded++;
                    log?.Invoke("Language pack loaded: " + code + " (" + NativeNameOf(merged, code) + "), " + map.Count + " texts.");
                }
                catch (Exception ex) { log?.Invoke("Language pack skipped (" + name + "): " + ex.Message); }
            }
            if (loaded > 0) _catalog = new Catalog(tables);
        }
        return loaded;
    }

    private static string NativeNameOf(IReadOnlyDictionary<string, string> table, string code) => table.TryGetValue(NativeNameKey, out var n) ? n : code;

    private static Dictionary<string, string>? ParsePack(string json, out string problem)
    {
        problem = "";
        try
        {
            using (var doc = System.Text.Json.JsonDocument.Parse(json, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 4 }))
            {
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) { problem = "the file must be one flat JSON object of text values."; return null; }
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Value.ValueKind != System.Text.Json.JsonValueKind.String || p.Name.Length > 200) continue;
                    var value = p.Value.GetString() ?? "";
                    if (value.Length <= 20000) map[p.Name] = value;
                }
                return map;
            }
        }
        catch (System.Text.Json.JsonException ex) { problem = "not valid JSON (" + ex.Message + ")"; return null; }
    }

    /// <summary>Writes the English table as a ready-to-translate pack (<c>--export-language-template</c>): same keys and placeholders as the program uses.</summary>
    public static void ExportTemplate(string path)
    {
        var map = new SortedDictionary<string, string>(_catalog.En.ToDictionary(kv => kv.Key, kv => kv.Value), StringComparer.Ordinal);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(full, System.Text.Json.JsonSerializer.Serialize(map, options) + Environment.NewLine, new System.Text.UTF8Encoding(false));
    }

    /// <summary>Self-check only: restores the current tables (and English) when disposed, so a pack registered inside the scope is gone afterwards.</summary>
    internal static IDisposable SnapshotForCheck() => new Restore(_catalog);

    private sealed class Restore : IDisposable
    {
        private readonly Catalog _old;
        public Restore(Catalog old) { _old = old; }
        public void Dispose() { _catalog = _old; SetLanguage(English); }
    }
}

/// <summary>
/// A message that is a key plus arguments, not yet text: rendered when it is shown (<see cref="Display"/>, the interface language) or logged
/// (<see cref="English"/>, always English). It can be an argument of another message. An empty key is a literal that has no translation.
/// </summary>
public sealed class LocText
{
    public string Key { get; }
    public object?[] Args { get; }
    private readonly bool _lowerFirst;

    public LocText(string key, params object?[] args) : this(key, args, false) { }
    private LocText(string key, object?[] args, bool lowerFirst) { Key = key ?? ""; Args = args ?? Array.Empty<object?>(); _lowerFirst = lowerFirst; }

    /// <summary>Text that only exists in English (a server's words, an exception message): shown as written in every language.</summary>
    public static LocText Literal(string text) => new LocText("", new object?[] { text ?? "" }, false);

    /// <summary>The same message with its first letter in lower case, for a sentence that continues after a comma.</summary>
    public LocText LowerFirst() => new LocText(Key, Args, true);

    /// <summary>The English text, whatever the interface language is (logs, persisted files, the self-checks).</summary>
    public string English => Shape(Key.Length == 0 ? Convert.ToString(Args.Length > 0 ? Args[0] : "", CultureInfo.InvariantCulture) ?? "" : Loc.EnglishText(Key, Args), true);

    /// <summary>The text in the interface language.</summary>
    public string Display => Shape(Key.Length == 0 ? Convert.ToString(Args.Length > 0 ? Args[0] : "", CultureInfo.InvariantCulture) ?? "" : Loc.Has(Key) ? Loc.T(Key, Args) : Loc.EnglishText(Key, Args), Loc.Language == Loc.English);

    // The lower-casing is an English rule (the sentence continues after a comma); the Spanish templates put the text after a colon, so it keeps its capital.
    private string Shape(string s, bool english) => _lowerFirst && english && s.Length > 0 ? char.ToLowerInvariant(s[0]) + s.Substring(1) : s;

    public override string ToString() => English;
}
