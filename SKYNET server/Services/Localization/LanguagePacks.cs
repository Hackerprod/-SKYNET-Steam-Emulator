using System.Globalization;
using System.Resources;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;
using SKYNET_server.Resources;

namespace SKYNET_server.Services.Localization;

/// <summary>One language the web UI can show.</summary>
public sealed record LanguageInfo(string Code, string NativeName, string? EnglishName, CultureInfo Culture, bool BuiltIn);

/// <summary>
/// The single source of truth for the web UI languages. Nothing lists languages by hand: they are discovered at start-up from
/// (1) English (the neutral resource, always present), (2) satellite resource assemblies next to the exe (<c>es\SKYNET server.resources.dll</c>) and
/// (3) drop-in packs: <c>languages\&lt;code&gt;.json</c> next to the exe (flat <c>{"Key":"text"}</c>, with the required key <c>Lang.NativeName</c>,
/// optional <c>Lang.Name</c>). A key a language lacks falls back to English, key by key. A drop-in pack for a built-in code overrides
/// the keys it has. A malformed pack is skipped with a log line, never fatal. Packs are read once at start-up (restart to apply).
/// </summary>
public static class LanguagePacks
{
    public const string NativeNameKey = "Lang.NativeName";
    public const string EnglishNameKey = "Lang.Name";
    public const string FolderName = "languages";
    private const long MaxPackBytes = 4 * 1024 * 1024;
    private const int MaxKeyLength = 200;
    private const int MaxValueLength = 20000;
    private static readonly Regex CodePattern = new("^[a-z]{2,3}(-[a-z0-9]{2,8}){0,2}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static readonly ResourceManager Resources = new(typeof(SharedResource));

    private sealed class State
    {
        public required IReadOnlyList<LanguageInfo> Languages { get; init; }
        public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Packs { get; init; }
    }

    private static volatile State? _state;
    private static readonly object Gate = new();

    private static State Ensure()
    {
        if (_state == null) Initialize();
        return _state!;
    }

    public static IReadOnlyList<LanguageInfo> Languages => Ensure().Languages;

    /// <summary>
    /// Discovers the languages. <paramref name="baseDirectory"/> (default: the application folder) is scanned for satellite assemblies and its
    /// <c>languages</c> folder for packs; <paramref name="extraPackDirectories"/> are scanned for packs too. Safe to call again (self-checks).
    /// </summary>
    public static IReadOnlyList<LanguageInfo> Initialize(string? baseDirectory = null, IEnumerable<string>? extraPackDirectories = null, Action<string>? log = null)
    {
        lock (Gate)
        {
            var languages = new Dictionary<string, LanguageInfo>(StringComparer.OrdinalIgnoreCase);
            var packs = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var english = CultureInfo.GetCultureInfo(SkynetLocalization.DefaultLanguage);
            languages[english.Name] = new LanguageInfo(english.Name, "English", "English", english, true);

            var baseDir = baseDirectory ?? AppContext.BaseDirectory;
            foreach (var code in SatelliteCodes(baseDir))
            {
                try
                {
                    var culture = CultureInfo.GetCultureInfo(code);
                    if (languages.ContainsKey(culture.Name)) continue;
                                        languages[culture.Name] = new LanguageInfo(culture.Name, Capitalize(culture.NativeName), culture.EnglishName, culture, true);
                }
                catch (CultureNotFoundException)
                {
                    // not a language folder
                }
            }

            var seenPacks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string> { Path.Combine(baseDir, FolderName) };
            if (extraPackDirectories != null) dirs.AddRange(extraPackDirectories);
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                LoadDirectory(dir, languages, packs, seenPacks, log);
            }

            var ordered = languages.Values
                .OrderBy(l => l.Code == SkynetLocalization.DefaultLanguage ? 0 : 1)
                .ThenBy(l => l.Code, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _state = new State { Languages = ordered, Packs = packs };
            SkynetClientText.ClearCache();
            return ordered;
        }
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s.Substring(1);

    private static IEnumerable<string> SatelliteCodes(string baseDir)
    {
        string[] dirs;
        try
        {
            if (!Directory.Exists(baseDir)) return Array.Empty<string>();
            dirs = Directory.GetDirectories(baseDir);
        }
        catch
        {
            return Array.Empty<string>();
        }

        var file = (typeof(SharedResource).Assembly.GetName().Name ?? "") + ".resources.dll";
        var found = new List<string>();
        foreach (var dir in dirs)
        {
            var code = Path.GetFileName(dir);
            if (!CodePattern.IsMatch(code)) continue;
            if (File.Exists(Path.Combine(dir, file))) found.Add(code);
        }

        return found;
    }

    private static void LoadDirectory(string dir, Dictionary<string, LanguageInfo> languages, Dictionary<string, IReadOnlyDictionary<string, string>> packs, HashSet<string> seenPacks, Action<string>? log)
    {
        string[] files;
        try
        {
            if (!Directory.Exists(dir)) return;
            files = Directory.GetFiles(dir, "*.json");
        }
        catch (Exception ex)
        {
            log?.Invoke($"Language packs: cannot read {dir}: {ex.Message}");
            return;
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var code = Path.GetFileNameWithoutExtension(file);
            var shortName = Path.GetFileName(file);
            try
            {
                if (!CodePattern.IsMatch(code)) { log?.Invoke($"Language pack skipped ({shortName}): the file name must be a language code such as ru or pt-BR."); continue; }
                if (string.Equals(code, SkynetLocalization.DefaultLanguage, StringComparison.OrdinalIgnoreCase)) { log?.Invoke($"Language pack skipped ({shortName}): English is built in and cannot be replaced."); continue; }
                CultureInfo culture;
                try { culture = CultureInfo.GetCultureInfo(code, predefinedOnly: true); }
                catch (CultureNotFoundException) { log?.Invoke($"Language pack skipped ({shortName}): '{code}' is not a known language code."); continue; }
                if (culture.LCID == CultureInfo.InvariantCulture.LCID || culture.EnglishName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)) { log?.Invoke($"Language pack skipped ({shortName}): '{code}' is not a known language code."); continue; }
                if (seenPacks.Contains(culture.Name)) { log?.Invoke($"Language pack skipped ({shortName}): another file already provides {culture.Name} (the first one in name order wins)."); continue; }
                if (new FileInfo(file).Length > MaxPackBytes) { log?.Invoke($"Language pack skipped ({shortName}): larger than {MaxPackBytes / 1024} KB."); continue; }

                var map = Parse(File.ReadAllText(file), out var problem);
                if (map == null) { log?.Invoke($"Language pack skipped ({shortName}): {problem}"); continue; }
                var builtIn = languages.TryGetValue(culture.Name, out var existing);
                if (!map.TryGetValue(NativeNameKey, out var native) || string.IsNullOrWhiteSpace(native))
                {
                    if (!builtIn) { log?.Invoke($"Language pack skipped ({shortName}): the required key {NativeNameKey} is missing."); continue; }
                    native = existing!.NativeName;
                }

                native = native.Trim();
                if (native.Length > 40 || native.Any(char.IsControl)) { log?.Invoke($"Language pack skipped ({shortName}): {NativeNameKey} must be a short plain name."); continue; }
                map.TryGetValue(EnglishNameKey, out var englishName);
                languages[culture.Name] = new LanguageInfo(culture.Name, native, string.IsNullOrWhiteSpace(englishName) ? existing?.EnglishName ?? culture.EnglishName : englishName.Trim(), culture, builtIn && existing!.BuiltIn);
                packs[culture.Name] = map;
                seenPacks.Add(culture.Name);
                log?.Invoke($"Language pack loaded: {culture.Name} ({native}), {map.Count} texts.");
            }
            catch (Exception ex)
            {
                log?.Invoke($"Language pack skipped ({shortName}): {ex.Message}");
            }
        }
    }

    private static Dictionary<string, string>? Parse(string json, out string problem)
    {
        problem = "";
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { problem = "the file must be one flat JSON object of text values."; return null; }
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String || p.Name.Length > MaxKeyLength) continue;
                var value = p.Value.GetString() ?? "";
                if (value.Length > MaxValueLength) continue;
                map[p.Name] = value;
            }

            return map;
        }
        catch (JsonException ex)
        {
            problem = "not valid JSON (" + ex.Message + ")";
            return null;
        }
    }

    // ---- lookups

    /// <summary>The language code for a code typed by a user or stored in a cookie, case-insensitive and trimmed; null unless it is a discovered language.</summary>
    public static string? Normalize(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length > 20) return null;
        foreach (var l in Languages)
        {
            if (string.Equals(v, l.Code, StringComparison.OrdinalIgnoreCase)) return l.Code;
        }

        return null;
    }

    /// <summary>The discovered language for a language tag (exact code first, then the same primary subtag), or null.</summary>
    public static string? Match(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim().Replace('_', '-');
        var exact = Normalize(t);
        if (exact != null) return exact;
        var primary = t.Split('-', 2)[0];
        var asPrimary = Normalize(primary);
        if (asPrimary != null) return asPrimary;
        foreach (var l in Languages)
        {
            if (string.Equals(l.Code.Split('-', 2)[0], primary, StringComparison.OrdinalIgnoreCase)) return l.Code;
        }

        return null;
    }

    public static LanguageInfo? Find(string? code)
    {
        var c = Normalize(code);
        return c == null ? null : Languages.First(l => l.Code == c);
    }

    public static string NativeName(string? code) => Find(code)?.NativeName ?? code ?? "";

    /// <summary>The language of a UI culture: its discovered code, else English.</summary>
    public static string CodeFor(CultureInfo? culture) => Match(culture?.Name) ?? SkynetLocalization.DefaultLanguage;

    /// <summary>Text of a key: the drop-in pack of the culture, then its resource assembly, then English. Missing keys return null.</summary>
    public static string? Lookup(string key, CultureInfo? culture)
    {
        var state = Ensure();
        var english = CultureInfo.GetCultureInfo(SkynetLocalization.DefaultLanguage);
        culture ??= english;
        var code = Match(culture.Name);
        if (code != null && state.Packs.TryGetValue(code, out var pack) && pack.TryGetValue(key, out var text) && text.Length > 0) return text;
        try
        {
            return Resources.GetString(key, code != null ? CultureInfo.GetCultureInfo(code) : english);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Formats a template with arguments; a broken translation (bad placeholders) falls back to the English template, then to the raw text.</summary>
    internal static string Format(string key, string text, object[] args, IFormatProvider provider)
    {
        if (args.Length == 0) return text;
        try { return string.Format(provider, text, args); }
        catch (FormatException)
        {
            try
            {
                var english = Resources.GetString(key, CultureInfo.GetCultureInfo(SkynetLocalization.DefaultLanguage));
                return english == null ? text : string.Format(provider, english, args);
            }
            catch { return text; }
        }
    }

    /// <summary>Every English resource (key and text): the template for a new language.</summary>
    internal static SortedDictionary<string, string> EnglishTexts()
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in SkynetClientText.EnglishEntries()) map[e.Key] = e.Value;
        return map;
    }

    /// <summary>Writes the English texts as a ready-to-translate pack (<c>--export-language-template</c>).</summary>
    public static void ExportTemplate(string path)
    {
        var map = EnglishTexts();
        map[NativeNameKey] = "English";
        map[EnglishNameKey] = "English";
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(path, JsonSerializer.Serialize(map, options) + Environment.NewLine, new System.Text.UTF8Encoding(false));
    }
}

/// <summary><see cref="IStringLocalizer{T}"/> over <see cref="LanguagePacks"/> (packs, then resource assemblies, then English, per key).</summary>
public sealed class SkynetStringLocalizer<T> : IStringLocalizer<T>
{
    public LocalizedString this[string name]
    {
        get
        {
            var text = LanguagePacks.Lookup(name, CultureInfo.CurrentUICulture);
            return new LocalizedString(name, text ?? name, text == null);
        }
    }

    public LocalizedString this[string name, params object[] arguments]
    {
        get
        {
            var text = LanguagePacks.Lookup(name, CultureInfo.CurrentUICulture);
            return new LocalizedString(name, text == null ? name : LanguagePacks.Format(name, text, arguments, CultureInfo.CurrentCulture), text == null);
        }
    }

    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) =>
        LanguagePacks.EnglishTexts().Select(e => new LocalizedString(e.Key, LanguagePacks.Lookup(e.Key, CultureInfo.CurrentUICulture) ?? e.Value, false));
}
