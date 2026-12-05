using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// Text for code that builds a message inside a request (page models). Resolved in the UI culture of the request; outside a request the
/// thread default is English. Missing keys return the key, never throw.
/// <list type="bullet">
/// <item><see cref="T"/>: a message owned by the page, by key.</item>
/// <item><see cref="Message"/>: a text a service returns in English (<c>Svc.*</c> keys hold the English wording verbatim, so the service
/// and its self-checks keep their text and the page translates it only for display).</item>
/// <item><see cref="Known"/>: a value the state snapshot produces in English and the page shows as it is (<c>Data.Value.*</c>, <c>Common.Status.*</c>).</item>
/// </list>
/// </summary>
public static class UiText
{
    public const string ServicePrefix = "Svc.";
    private static readonly string[] ValuePrefixes = { "Data.Value.", "Common.Status." };

    private sealed record Template(string Key, Regex Pattern, Regex Sentence);

    private static readonly Lazy<(Dictionary<string, string> Exact, List<Template> Templates)> ServiceIndex = new(() => BuildIndex(new[] { ServicePrefix }));
    private static readonly Lazy<Dictionary<string, string>> ValueIndex = new(() => BuildIndex(ValuePrefixes).Exact);
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    public static string T(string key, params object[] args) => LanguagePacks.Format(key, SkynetClientText.Text(key, CultureInfo.CurrentUICulture), args, CultureInfo.InvariantCulture);

    /// <summary>
    /// The localized text of a service message; an unknown text is returned unchanged (English). A text the service built from several
    /// known sentences ("Update finished: build 1 to 2. Client version is now 7.") is translated sentence by sentence, and only when every
    /// sentence is known; a placeholder value that is itself a known service text ("Import refused: Item not found.") is translated too.
    /// </summary>
    public static string Message(string? english) => Message(english, 0);

    private static string Message(string? english, int depth)
    {
        if (string.IsNullOrEmpty(english)) return english ?? string.Empty;
        var (exact, templates) = ServiceIndex.Value;
        if (exact.TryGetValue(english, out var key)) return T(key);
        foreach (var template in templates)
        {
            var match = template.Pattern.Match(english);
            if (match.Success)
            {
                return T(template.Key, match.Groups.Cast<Group>().Skip(1).Select(g => (object)(depth == 0 ? Message(g.Value, depth + 1) : g.Value)).ToArray());
            }
        }

        return depth == 0 && Compose(english) is { } composed ? composed : english;
    }

    /// <summary>The sentences of <paramref name="english"/> (single-space separated), each translated; null unless all of them are known and there are at least two.</summary>
    private static string? Compose(string english)
    {
        var (exact, templates) = ServiceIndex.Value;
        var parts = new List<string>();
        var position = 0;
        while (position < english.Length)
        {
            string? piece = null;
            var length = 0;
            foreach (var (value, key) in exact.OrderByDescending(e => e.Key.Length).Select(e => (e.Key, e.Value)))
            {
                if (string.CompareOrdinal(english, position, value, 0, value.Length) == 0 && (position + value.Length == english.Length || english[position + value.Length] == ' '))
                {
                    piece = T(key);
                    length = value.Length;
                    break;
                }
            }

            if (piece == null)
            {
                foreach (var template in templates)
                {
                    if (template.Pattern.ToString().StartsWith("^(.+?)", StringComparison.Ordinal)) continue; // a template that opens with a placeholder would take any text
                    var match = template.Sentence.Match(english, position);
                    if (match.Success && match.Length > 0)
                    {
                        piece = T(template.Key, match.Groups.Cast<Group>().Skip(1).Select(g => (object)Message(g.Value, 1)).ToArray());
                        length = match.Length;
                        break;
                    }
                }
            }

            if (piece == null) return null;
            parts.Add(piece);
            position += length;
            if (position < english.Length) position++; // the single space between sentences
        }

        return parts.Count > 1 ? string.Join(' ', parts) : null;
    }

    /// <summary>The localized form of a known English value (a status word, a canned description); anything else (a game's own text) is returned unchanged.</summary>
    public static string Known(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
        return ValueIndex.Value.TryGetValue(value, out var key) ? T(key) : value;
    }

    /// <summary>True when <see cref="Message"/> would translate this English text (used by the self-check).</summary>
    internal static bool HasServiceTranslation(string english)
    {
        var (exact, templates) = ServiceIndex.Value;
        return exact.ContainsKey(english) || templates.Any(t => t.Pattern.IsMatch(english));
    }

    internal static string Format(string text, object[] args) => args.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, args);

    private static (Dictionary<string, string> Exact, List<Template> Templates) BuildIndex(string[] prefixes)
    {
        var exact = new Dictionary<string, string>(StringComparer.Ordinal);
        var templates = new List<Template>();
        foreach (var (key, value) in SkynetClientText.EnglishEntries().OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!prefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal))) continue;
            if (!value.Contains('{'))
            {
                exact.TryAdd(value, key);
                continue;
            }

            // A placeholder never reaches over a sentence boundary (". " and a capital), so a text of several sentences is not taken as one
            // template; the last placeholder of a template (nothing after it) takes whatever follows ("Import refused: {0}").
            const string Anything = "(.+?)";
            const string SameSentence = @"((?:(?!\. [A-Z]).)+?)";
            var escaped = Regex.Escape(value);
            var body = Regex.Replace(escaped, @"\\\{\d+\}|\{\d+\}", m => m.Index + m.Length == escaped.Length ? Anything : SameSentence);
            templates.Add(new Template(key,
                new Regex("^" + body + "$", RegexOptions.CultureInvariant | RegexOptions.Singleline),
                new Regex(@"\G" + body + "(?=[ ]|$)", RegexOptions.CultureInvariant | RegexOptions.Singleline)));
        }

        // A template with fewer placeholders is the more specific one ("(1 files)" before "({2} files)"): it is tried first.
        return (exact, templates.OrderBy(t => Regex.Matches(t.Pattern.ToString(), Regex.Escape("(.+?)") + "|" + Regex.Escape("((?:(?!")).Count).ToList());
    }
}
