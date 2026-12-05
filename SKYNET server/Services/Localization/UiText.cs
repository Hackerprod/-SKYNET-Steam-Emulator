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

    private sealed record Template(string Key, Regex Pattern);

    private static readonly Lazy<(Dictionary<string, string> Exact, List<Template> Templates)> ServiceIndex = new(() => BuildIndex(new[] { ServicePrefix }));
    private static readonly Lazy<Dictionary<string, string>> ValueIndex = new(() => BuildIndex(ValuePrefixes).Exact);
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    public static string T(string key, params object[] args) => Format(SkynetClientText.Text(key, CultureInfo.CurrentUICulture), args);

    /// <summary>The localized text of a service message; an unknown text is returned unchanged (English).</summary>
    public static string Message(string? english)
    {
        if (string.IsNullOrEmpty(english)) return english ?? string.Empty;
        var (exact, templates) = ServiceIndex.Value;
        if (exact.TryGetValue(english, out var key)) return T(key);
        foreach (var template in templates)
        {
            var match = template.Pattern.Match(english);
            if (match.Success)
            {
                return T(template.Key, match.Groups.Cast<Group>().Skip(1).Select(g => (object)g.Value).ToArray());
            }
        }

        return english;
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

            var pattern = "^" + Regex.Replace(Regex.Escape(value), @"\\\{\d+\}|\{\d+\}", "(.+?)") + "$";
            templates.Add(new Template(key, new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Singleline)));
        }

        return (exact, templates);
    }
}
