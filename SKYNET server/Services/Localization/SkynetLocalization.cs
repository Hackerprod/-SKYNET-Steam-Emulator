using System.Collections.Concurrent;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using SKYNET_server.Resources;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// Web UI language. Only the UI culture of a request changes (en, es, plus any drop-in pack): the formatting culture stays pinned, so numbers and dates in
/// code never depend on the language, and everything outside a request (background services, self-checks) runs in English.
/// Order of choice: cookie <c>skynet_lang</c> (a discovered language), then Accept-Language (the best-ranked entry whose language matches a discovered one: the exact code, else the same primary subtag), else en.
/// </summary>
public static class SkynetLocalization
{
    public const string CookieName = "skynet_lang";
    public const string DefaultLanguage = "en";
    public const string LangPath = "/lang";
    public const string ClientKeyPrefix = "Js.";
    
    /// <summary>The codes of the discovered languages (English first). See <see cref="LanguagePacks"/>; nothing else lists languages.</summary>
    public static IReadOnlyList<string> Languages => LanguagePacks.Languages.Select(l => l.Code).ToList();

    /// <summary>The language code of the current request (from the UI culture): a discovered code, else English.</summary>
    public static string CurrentLanguage => LanguagePacks.CodeFor(CultureInfo.CurrentUICulture);

    private const int MaxReturnUrlLength = 2048;
    private const long MaxFormBytes = 8192;
    private const int MaxAcceptLanguageEntries = 16;

    /// <summary>The fixed formatting culture of every request, whatever the UI language.</summary>
    public static readonly CultureInfo FormattingCulture = CultureInfo.GetCultureInfo("en");

    /// <summary>
    /// Sets only <c>CultureInfo.DefaultThreadCurrentUICulture</c> to English, so threads and tasks without a request (background services,
    /// self-checks) get an English UI culture whatever the Windows language is. The formatting culture of requests is fixed separately by
    /// the request localization (<see cref="FormattingCulture"/>); background threads keep the process formatting culture.
    /// </summary>
    public static void PinDefaults()
    {
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(DefaultLanguage);
    }

    public static IServiceCollection AddSkynetLocalization(this IServiceCollection services)
    {
        PinDefaults();
        services.AddLocalization();
        // Texts come from the language packs (drop-in files, then resource assemblies, then English), key by key.
        services.Replace(ServiceDescriptor.Singleton(typeof(Microsoft.Extensions.Localization.IStringLocalizer<>), typeof(SkynetStringLocalizer<>)));
        services.AddSingleton<SkynetClientText>();
        return services;
    }

    public static IApplicationBuilder UseSkynetLocalization(this IApplicationBuilder app)
    {
        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(FormattingCulture, CultureInfo.GetCultureInfo(DefaultLanguage)),
            SupportedCultures = new List<CultureInfo> { FormattingCulture },
            SupportedUICultures = LanguagePacks.Languages.Select(l => l.Culture).ToList(),
            FallBackToParentUICultures = false,
        };
        options.RequestCultureProviders.Clear();
        options.RequestCultureProviders.Add(new SkynetCultureProvider());
        // Pages differ by language (cookie, then Accept-Language): tell caches. Only HTML responses; API and static files are not touched.
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                if (context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                {
                    context.Response.Headers.Append("Vary", "Cookie, Accept-Language");
                }

                return Task.CompletedTask;
            });
            await next();
        });
        return app.UseRequestLocalization(options);
    }

    /// <summary>
    /// <c>GET|POST /lang?lang=es&amp;returnUrl=/path</c>: stores the choice in a cookie and redirects to a local URL only.
    /// It only sets a display preference (no account or session state), so it needs no antiforgery token; SameSite=Lax cookies are
    /// still sent on top-level navigations, which is what a link needs.
    /// </summary>
    public static IEndpointRouteBuilder MapSkynetLang(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMethods(LangPath, new[] { "GET", "POST" }, async (HttpContext context) =>
        {
            string? lang = context.Request.Query["lang"];
            string? returnUrl = context.Request.Query["returnUrl"];
            if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
            {
                // The limit applies to the bytes actually read (a chunked body has no Content-Length); a malformed or oversized body is a plain 400.
                var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxFormBytes;
                try
                {
                    if (context.Request.ContentLength > MaxFormBytes) return Results.StatusCode(StatusCodes.Status400BadRequest);
                    var form = await context.Request.ReadFormAsync(context.RequestAborted);
                    lang = form["lang"].FirstOrDefault() ?? lang;
                    returnUrl = form["returnUrl"].FirstOrDefault() ?? returnUrl;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return Results.StatusCode(StatusCodes.Status400BadRequest);
                }
            }

            context.Response.Headers.CacheControl = "no-store";
            var normalized = NormalizeLanguage(lang);
            if (normalized == null)
            {
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            }

            context.Response.Cookies.Append(CookieName, normalized, new CookieOptions
            {
                Path = "/",
                MaxAge = TimeSpan.FromDays(365),
                SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                HttpOnly = true, // the language reaches scripts through the layout (SN.lang), never through the cookie
                Secure = context.Request.IsHttps,
                IsEssential = true,
            });
            return Results.Redirect(IsLocalReturnUrl(returnUrl) ? returnUrl! : "/");
        });
        return endpoints;
    }

    /// <summary>A discovered language code (case-insensitive, trimmed) or null.</summary>
    public static string? NormalizeLanguage(string? value)
    {
        return LanguagePacks.Normalize(value);
    }

    /// <summary>
    /// True only for a site-relative path: starts with one slash, no second slash or backslash right after it (protocol-relative),
    /// no backslash anywhere (browsers treat it as a slash), no control characters or whitespace tricks, ASCII only, bounded length.
    /// </summary>
    public static bool IsLocalReturnUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > MaxReturnUrlLength || url[0] != '/') return false;
        if (url.Length > 1 && (url[1] == '/' || url[1] == '\\')) return false;
        foreach (var c in url)
        {
            if (c < 0x21 || c > 0x7E || c == '\\') return false;
        }

        return true;
    }

    /// <summary>The language for a request; never throws.</summary>
    public static string Choose(string? cookieValue, IList<StringWithQualityHeaderValue>? acceptLanguage)
    {
        var fromCookie = NormalizeLanguage(cookieValue);
        if (fromCookie != null) return fromCookie;
        return FromAcceptLanguage(acceptLanguage) ?? DefaultLanguage;
    }

    public static string? FromAcceptLanguage(IList<StringWithQualityHeaderValue>? header)
    {
        if (header == null || header.Count == 0) return null;
        string? bestCode = null;
        double bestQuality = 0;
        var seen = 0;
        foreach (var entry in header)
        {
            if (++seen > MaxAcceptLanguageEntries) break;
            var quality = entry.Quality ?? 1.0;
            if (quality <= 0 || !entry.Value.HasValue) continue;
            var matched = LanguagePacks.Match(entry.Value.Value);
            if (matched == null) continue;
            if (bestCode == null || quality > bestQuality)
            {
                bestCode = matched;
                bestQuality = quality;
            }
        }

        return bestCode;
    }

    private sealed class SkynetCultureProvider : RequestCultureProvider
    {
        public override Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
        {
            string lang;
            try
            {
                httpContext.Request.Cookies.TryGetValue(CookieName, out var cookie);
                lang = Choose(cookie, httpContext.Request.GetTypedHeaders().AcceptLanguage);
            }
            catch
            {
                lang = DefaultLanguage;
            }

            return Task.FromResult<ProviderCultureResult?>(new ProviderCultureResult(FormattingCulture.Name, lang));
        }
    }
}

/// <summary>
/// The strings scripts need: every resource key under <see cref="SkynetLocalization.ClientKeyPrefix"/>, resolved per language
/// (missing Spanish keys fall back to English) and serialized once per language for the layout's <c>window.SN</c> dictionary.
/// Independent of the request and of the thread culture.
/// </summary>
public sealed class SkynetClientText
{
    private static ResourceManager Resources => LanguagePacks.Resources;
    private static readonly ConcurrentDictionary<string, string> _json = new(StringComparer.Ordinal);

    internal static void ClearCache() => _json.Clear();

    /// <summary>JSON object text safe inside an inline script (the default encoder escapes &lt;, &gt;, &amp;, quotes and U+2028/9).</summary>
    public string Json(string language)
    {
        var lang = SkynetLocalization.NormalizeLanguage(language) ?? SkynetLocalization.DefaultLanguage;
        return _json.GetOrAdd(lang, Build);
    }

    private static string Build(string lang)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var culture = CultureInfo.GetCultureInfo(lang);
            var english = Resources.GetResourceSet(CultureInfo.GetCultureInfo("en"), true, true);
            if (english != null)
            {
                foreach (System.Collections.DictionaryEntry entry in english)
                {
                    if (entry.Key is string key && key.StartsWith(SkynetLocalization.ClientKeyPrefix, StringComparison.Ordinal))
                    {
                        map[key] = LanguagePacks.Lookup(key, culture) ?? entry.Value?.ToString() ?? key;
                    }
                }
            }
        }
        catch
        {
            // A broken resource set must not take a page down: scripts then show their keys.
        }

        return JsonSerializer.Serialize(map);
    }

    /// <summary>Every English resource (key and text), for code that indexes the texts.</summary>
    internal static IEnumerable<KeyValuePair<string, string>> EnglishEntries()
    {
        var set = Resources.GetResourceSet(CultureInfo.GetCultureInfo(SkynetLocalization.DefaultLanguage), true, true);
        if (set == null) yield break;
        foreach (System.Collections.DictionaryEntry entry in set)
        {
            if (entry.Key is string key && entry.Value is string value) yield return new KeyValuePair<string, string>(key, value);
        }
    }

    /// <summary>Text for code that runs outside a request (English unless a culture is passed). Missing keys return the key; never throws.</summary>
    public static string Text(string key, CultureInfo? culture = null)
    {
        try
        {
            return LanguagePacks.Lookup(key, culture) ?? key;
        }
        catch
        {
            return key;
        }
    }
}
