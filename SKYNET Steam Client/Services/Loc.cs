using System.Globalization;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// UI language of the launcher. WPF-free and thread-safe: no reference to Application.Resources, so worker threads, the headless launch and the
/// self-checks all use it. English is always available (it is the neutral source, in code: <see cref="LocStrings"/>); Spanish is a second table
/// and a missing Spanish key falls back to English; an unknown key returns itself. The language is "en" until something calls
/// <see cref="SetLanguage"/> (only App.OnStartup does), so every self-check and headless context stays English.
/// Placeholders are positional, <c>{0}</c> style, formatted with the invariant culture (numbers and sizes look the same in both languages).
/// This is the interface language only; the per-game steam_api.ini Language setting is unrelated.
/// </summary>
public static class Loc
{
    public const string English = "en", Spanish = "es";

    // The two tables are replaced as a whole (never mutated) so readers need no lock.
    private sealed class Catalog
    {
        public Catalog(IReadOnlyDictionary<string, string> en, IReadOnlyDictionary<string, string> es) { En = en; Es = es; }
        public IReadOnlyDictionary<string, string> En { get; }
        public IReadOnlyDictionary<string, string> Es { get; }
    }

    private static volatile Catalog _catalog = new(LocStrings.En, LocStrings.Es);
    private static volatile string _language = English;
    private static readonly object _gate = new();

    /// <summary>"en" or "es".</summary>
    public static string Language => _language;

    /// <summary>Raised after the language really changed (not when set to the current value), on the thread that called <see cref="SetLanguage"/>, in the order the languages were set.</summary>
    public static event Action? LanguageChanged;

    /// <summary>Selects the language: "es", "es-*" and "es_*" (any case) are Spanish, anything else English (same rule as <see cref="Detect(string?)"/>). Returns true when it changed.</summary>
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

    /// <summary>Text of a key in the current language: Spanish when selected and present, else English, else the key itself. Never throws.</summary>
    public static string T(string key)
    {
        if (key == null) return "";
        var c = _catalog;
        if (_language == Spanish && c.Es.TryGetValue(key, out var es) && es.Length > 0) return es;
        return c.En.TryGetValue(key, out var en) ? en : key;
    }

    /// <summary>Same with <c>{0}</c>-style arguments (invariant culture). A malformed template returns the unformatted text instead of throwing.</summary>
    public static string T(string key, params object?[] args)
    {
        var text = T(key);
        if (args == null || args.Length == 0) return text;
        try { return string.Format(CultureInfo.InvariantCulture, text, Resolve(args, false)); }
        catch (Exception) { return text; }   // malformed template or an argument whose ToString() throws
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

    /// <summary>Name of a language in that language itself ("English", "Espa\u00f1ol"), the same text whichever language is active; for the language selector. Unknown codes give English.</summary>
    public static string NativeName(string? language)
    {
        var c = _catalog;
        var t = Detect(language) == Spanish ? c.Es : c.En;
        return t.TryGetValue("Loc.NativeName", out var n) && n.Length > 0 ? n : (language ?? English);
    }

    // ---- first-launch detection

    /// <summary>
    /// Language for a system UI culture name: "es" and "es-*" give "es", everything else "en" (Catalan, Galician and Basque included: they get
    /// English). Null, empty and the invariant culture give "en". Pure; reads nothing from the machine.
    /// </summary>
    public static string Detect(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName)) return English;
        var name = cultureName.Trim();
        var dash = name.IndexOfAny(new[] { '-', '_' });
        var first = dash < 0 ? name : name.Substring(0, dash);
        return string.Equals(first, Spanish, StringComparison.OrdinalIgnoreCase) ? Spanish : English;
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
    internal static IReadOnlyDictionary<string, string> SpanishTable => _catalog.Es;

    /// <summary>Self-check only: swaps the tables for the lifetime of the returned scope (language back to English on dispose).</summary>
    internal static IDisposable OverrideForCheck(IReadOnlyDictionary<string, string> en, IReadOnlyDictionary<string, string> es)
    {
        var old = _catalog;
        _catalog = new Catalog(en, es);
        return new Restore(old);
    }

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
