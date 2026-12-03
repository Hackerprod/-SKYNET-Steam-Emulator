using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Net.Http.Headers;
using SKYNET_server.Persistence.Entities;

namespace SKYNET_server.Services.Workshop;

/// <summary>Fixed-window counters per key (token or address) and a concurrency gate; small, in memory, bounded.</summary>
public sealed class WorkshopRateLimiter
{
    private sealed class Window { public long Start; public int Count; }

    private readonly ConcurrentDictionary<string, Window> _windows = new();
    private readonly ConcurrentDictionary<string, int> _active = new();
    private readonly Func<long> _clock;

    public WorkshopRateLimiter(Func<long>? clock = null) => _clock = clock ?? (() => Environment.TickCount64);

    /// <summary>True when the call is allowed (counts it); false once <paramref name="limit"/> calls were made in the last <paramref name="seconds"/>.</summary>
    public bool TryHit(string bucket, string key, int limit, int seconds)
    {
        var now = _clock();
        if (_windows.Count > 20_000)
        {
            foreach (var pair in _windows.Where(p => now - p.Value.Start > 120_000).Take(5_000).ToList())
            {
                _windows.TryRemove(pair.Key, out _);
            }

            if (_windows.Count > 40_000)
            {
                _windows.Clear();
            }
        }

        var window = _windows.GetOrAdd(bucket + "|" + key, _ => new Window { Start = now });
        lock (window)
        {
            if (now - window.Start >= seconds * 1000L)
            {
                window.Start = now;
                window.Count = 0;
            }

            return ++window.Count <= limit;
        }
    }

    public bool TryEnter(string key, int max)
    {
        var count = _active.AddOrUpdate(key, 1, (_, c) => c + 1);
        if (count > max)
        {
            Leave(key);
            return false;
        }

        return true;
    }

    public void Leave(string key)
    {
        var count = _active.AddOrUpdate(key, 0, (_, c) => Math.Max(0, c - 1));
        if (count == 0)
        {
            _active.TryRemove(new KeyValuePair<string, int>(key, 0));
        }
    }
}

/// <summary>Limits of the client-facing workshop endpoints (per minute unless noted).</summary>
public static class WorkshopClientLimits
{
    public const int QueryPerMinute = 120;
    public const int PackagePerMinute = 60;
    public const int PackageConcurrentPerToken = 3;
    public const int PackageConcurrentGlobal = 16;
    public const int PreviewPerMinutePerAddress = 240;
    public const long PreviewMaxBytes = 2L * 1024 * 1024;
}

/// <summary>
/// <c>GET api/workshop/query</c>, <c>GET api/workshop/items/{id}/package</c> and the unauthenticated preview. Everything about what is
/// served lives in <see cref="SteamApiStateService"/> (IsServable); the paths come from the numeric id and revision of the database row only.
/// </summary>
public static class WorkshopClientApi
{
    public static void Map(RouteGroupBuilder api, IEndpointRouteBuilder root)
    {
        api.MapGet("/workshop/query", Query);
        api.MapGet("/workshop/items/{publishedFileId}/package", Package);
        api.MapGet("/workshop/items/{publishedFileId}/preview", Preview);
        // The plan's address of the preview (same handler, no token either).
        root.MapGet("/workshop/preview/{publishedFileId}/{rev}", (HttpContext http, SteamApiStateService state, WorkshopStorage storage, WorkshopRateLimiter limiter, string publishedFileId, string rev) =>
            ServePreview(http, state, storage, limiter, publishedFileId, rev));
    }

    private static string Token(HttpContext http) => SteamApiStateService.GetBearerToken(http.Request) ?? string.Empty;

    private static IResult? Gate(HttpContext http, SteamApiStateService state, WorkshopRateLimiter limiter, string bucket, int perMinute, out ulong steamId)
    {
        var token = Token(http);
        switch (state.ResolveWorkshopClient(token, out steamId, out _))
        {
            case WorkshopAccess.Unauthorized:
                return Results.Unauthorized();
            case WorkshopAccess.Forbidden:
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!limiter.TryHit(bucket, token, perMinute, 60))
        {
            http.Response.Headers["Retry-After"] = "30";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        return null;
    }

    // ---- query ---------------------------------------------------------------------------------------
    private static IResult Query(HttpContext http, SteamApiStateService state, WorkshopRateLimiter limiter)
    {
        var denied = Gate(http, state, limiter, "query", WorkshopClientLimits.QueryPerMinute, out var steamId);
        if (denied != null)
        {
            return denied;
        }

        if (!TryParseQuery(http.Request.Query, out var query, out var error))
        {
            return Results.BadRequest(new { error });
        }

        return Results.Ok(state.QueryWorkshop(steamId, query));
    }

    private static readonly HashSet<string> KnownParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind", "q", "sort", "userSort", "page", "pageSize", "cursor", "tags", "requiredTag", "requiredTags", "tagsAny", "exclude", "ids",
        "totalOnly", "updatedFrom", "updatedTo", "list", "accountId", "appId", "matchingType"
    };

    internal static bool TryParseQuery(IQueryCollection source, out WorkshopClientQuery query, out string error)
    {
        query = new WorkshopClientQuery();
        var holder = new string[1];
        var ok = ParseQuery(source, query, holder);
        error = holder[0] ?? string.Empty;
        return ok;
    }

    private static bool ParseQuery(IQueryCollection source, WorkshopClientQuery query, string[] errorHolder)
    {
        foreach (var key in source.Keys)
        {
            if (!KnownParameters.Contains(key))
            {
                errorHolder[0] = "unknown parameter";
                return false;
            }
        }

        var bad = false;
        string? One(string name, int maxLength = 4096)
        {
            if (!source.TryGetValue(name, out var values) || values.Count == 0)
            {
                return null;
            }

            if (values.Count != 1 || (values[0] ?? string.Empty).Length > maxLength)
            {
                bad = true;
                return null;
            }

            return values[0] ?? string.Empty;
        }

        bool Fail(string message) { errorHolder[0] = message; return false; }
        bool Int(string name, out int? value, int min, int max)
        {
            value = null;
            var text = One(name, 12);
            if (text == null) return true;
            if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max) return Fail("bad " + name);
            value = parsed;
            return true;
        }

        bool Flag(string name, out bool value)
        {
            value = false;
            var text = One(name, 8);
            if (text == null) return true;
            if (text is "1" or "true") { value = true; return true; }
            if (text is "0" or "false") return true;
            return Fail("bad " + name);
        }

        var appText = One("appId", 12);
        if (appText != null)
        {
            if (!uint.TryParse(appText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)) return Fail("bad appId");
            query.AppId = appId; // anything but 570 yields an empty answer
        }

        var kind = One("kind", 32);
        if (kind != null) query.Kind = kind;

        if (!Int("matchingType", out var matching, -1, 100)) return false;
        if (matching != null) query.MatchingType = matching.Value;
        if (!Int("sort", out var sort, 0, 1000)) return false;
        if (sort != null) query.Sort = sort.Value;
        if (!Int("userSort", out var userSort, 0, 1000)) return false;
        if (userSort != null) query.UserSort = userSort.Value;
        if (!Flag("tagsAny", out var any) || !Flag("totalOnly", out var total)) return false;
        query.TagsAny = any;
        query.TotalOnly = total;

        if (!Int("pageSize", out var pageSize, 1, 100_000)) return false;
        query.PageSize = Math.Min(pageSize ?? WorkshopQueryLimits.PageSize, WorkshopQueryLimits.PageSize);
        var cursor = One("cursor", 64);
        if (cursor != null)
        {
            if (!SteamApiStateService.TryDecodeWorkshopCursor(cursor, out var offset)) return Fail("bad cursor");
            query.Offset = offset;
        }
        else
        {
            if (!Int("page", out var page, 1, 1_000_000)) return false;
            query.Offset = (int)Math.Min((long)((page ?? 1) - 1) * query.PageSize, WorkshopQueryLimits.MaxOffset);
        }

        var text = One("q", 4096);
        if (text != null)
        {
            if (text.Length > WorkshopQueryLimits.MaxTextLength) return Fail("q too long");
            query.Search = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        }

        if (!ParseList(One("tags") ?? One("requiredTags") ?? One("requiredTag"), query.RequiredTags) || !ParseList(One("exclude"), query.ExcludedTags)) return Fail("bad tags");

        var idsText = One("ids");
        if (idsText != null)
        {
            query.Mode = WorkshopQueryMode.Ids;
            foreach (var part in idsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length > 20 || !ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return Fail("bad ids");
                query.Ids.Add(id);
                if (query.Ids.Count > WorkshopQueryLimits.MaxIds) return Fail("too many ids");
            }
        }

        var list = One("list", 16);
        if (list != null)
        {
            if (idsText != null) return Fail("ids and list together");
            query.Mode = list.ToLowerInvariant() switch
            {
                "subscribed" => WorkshopQueryMode.Subscribed,
                "favorited" => WorkshopQueryMode.Favorited,
                "published" => WorkshopQueryMode.Published,
                _ => (WorkshopQueryMode)(-1)
            };
            if (!Enum.IsDefined(query.Mode)) return Fail("bad list");
        }

        var account = One("accountId", 12);
        if (account != null)
        {
            if (!ulong.TryParse(account, NumberStyles.None, CultureInfo.InvariantCulture, out var accountId) || accountId > uint.MaxValue) return Fail("bad accountId");
            query.AccountId = accountId;
        }

        if (!UInt("updatedFrom", out var from) || !UInt("updatedTo", out var to)) return false;
        query.UpdatedFrom = from;
        query.UpdatedTo = to;
        if (bad) return Fail("bad parameter");
        return !bad || Fail("bad parameter");

        bool UInt(string name, out uint value)
        {
            value = 0;
            var t = One(name, 12);
            if (t == null) return true;
            return uint.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out value) || Fail("bad " + name);
        }

        bool ParseList(string? raw, List<string> into)
        {
            if (raw == null) return true;
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length > 64 || part.Any(char.IsControl) || into.Count >= WorkshopQueryLimits.MaxTags) return false;
                into.Add(part);
            }

            return true;
        }
    }

    // ---- package -------------------------------------------------------------------------------------
    private static IResult Package(HttpContext http, SteamApiStateService state, WorkshopStorage storage, WorkshopRateLimiter limiter, string publishedFileId)
    {
        var denied = Gate(http, state, limiter, "package", WorkshopClientLimits.PackagePerMinute, out _);
        if (denied != null)
        {
            return denied;
        }

        if (!TryParseId(publishedFileId, out var id))
        {
            return Results.NotFound();
        }

        var revText = http.Request.Query["rev"].ToString();
        var revSupplied = http.Request.Query.ContainsKey("rev");
        if (http.Request.Query["rev"].Count > 1 || (revSupplied && !TryParseRev(revText, out _)))
        {
            return Results.BadRequest(new { error = "bad rev" });
        }

        var row = state.GetServableHostedRow(id);
        if (row == null)
        {
            return Results.NotFound();
        }

        if (revSupplied && TryParseRev(revText, out var wanted) && wanted != row.Revision)
        {
            return Results.Json(new { error = "revision changed", currentRevision = row.Revision }, statusCode: StatusCodes.Status410Gone);
        }

        var token = Token(http);
        if (!limiter.TryEnter("tok:" + token, WorkshopClientLimits.PackageConcurrentPerToken))
        {
            http.Response.Headers["Retry-After"] = "5";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (!limiter.TryEnter("global", WorkshopClientLimits.PackageConcurrentGlobal))
        {
            limiter.Leave("tok:" + token);
            http.Response.Headers["Retry-After"] = "5";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        FileStream stream;
        try
        {
            var path = Path.Combine(storage.RevisionDirectory(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision), "package.zip");
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != row.FileSize || row.ContentSha256.Length != 64)
            {
                stream.Dispose();
                limiter.Leave("tok:" + token);
                limiter.Leave("global");
                return Results.NotFound();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            limiter.Leave("tok:" + token);
            limiter.Leave("global");
            return Results.NotFound();
        }

        http.Response.RegisterForDispose(new Releaser(limiter, token));
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.CacheControl] = "private, no-transform";
        var etag = new EntityTagHeaderValue("\"" + row.ContentSha256 + "\"");
        var name = $"{WorkshopConstants.FormatId(row.PublishedFileId)}_r{row.Revision.ToString(CultureInfo.InvariantCulture)}.zip";
        return Results.File(stream, "application/zip", name, entityTag: etag, enableRangeProcessing: true);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly WorkshopRateLimiter _limiter;
        private readonly string _token;
        public Releaser(WorkshopRateLimiter limiter, string token) { _limiter = limiter; _token = token; }
        public void Dispose() { _limiter.Leave("tok:" + _token); _limiter.Leave("global"); }
    }

    // ---- preview -------------------------------------------------------------------------------------
    // Unauthenticated on purpose (the game's own HTTP stack fetches it, with no token). The server listens on the LAN, so everything
    // that is public here is readable by the whole local network: only the stored preview of a public, non-banned hosted item.
    private static IResult Preview(HttpContext http, SteamApiStateService state, WorkshopStorage storage, WorkshopRateLimiter limiter, string publishedFileId) =>
        ServePreview(http, state, storage, limiter, publishedFileId, http.Request.Query.TryGetValue("rev", out var rev) ? rev.ToString() : null);

    private static IResult ServePreview(HttpContext http, SteamApiStateService state, WorkshopStorage storage, WorkshopRateLimiter limiter, string publishedFileId, string? rev)
    {
        if (!limiter.TryHit("preview", http.Connection.RemoteIpAddress?.ToString() ?? "?", WorkshopClientLimits.PreviewPerMinutePerAddress, 60))
        {
            http.Response.Headers["Retry-After"] = "30";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (!TryParseId(publishedFileId, out var id) || (rev != null && !TryParseRev(rev, out _)))
        {
            return Results.NotFound();
        }

        var row = state.GetServableHostedRow(id);
        if (row == null || (rev != null && TryParseRev(rev, out var wanted) && wanted != row.Revision))
        {
            return Results.NotFound();
        }

        // An item without a stored preview gets the built-in default image (the game's dialog drops rows with no preview address).
        if (row.PreviewFile.Length == 0)
        {
            http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
            http.Response.Headers[HeaderNames.ContentDisposition] = "inline";
            http.Response.Headers[HeaderNames.CacheControl] = "public, max-age=3600";
            return Results.Bytes(WorkshopDefaultPreview.Bytes, "image/png");
        }

        // The extension and content type come only from the stored name, which the importer wrote after the magic-byte check.
        var contentType = row.PreviewFile switch { "preview.png" => "image/png", "preview.jpg" => "image/jpeg", _ => null };
        if (contentType == null)
        {
            return Results.NotFound();
        }

        byte[] bytes;
        try
        {
            var path = Path.Combine(storage.RevisionDirectory(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision), row.PreviewFile);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > WorkshopClientLimits.PreviewMaxBytes)
            {
                return Results.NotFound();
            }

            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Results.NotFound();
        }

        var isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        var isJpg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
        if ((contentType == "image/png" && !isPng) || (contentType == "image/jpeg" && !isJpg))
        {
            return Results.NotFound();
        }

        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        http.Response.Headers[HeaderNames.ContentDisposition] = "inline";
        http.Response.Headers[HeaderNames.CacheControl] = "public, max-age=3600";
        return Results.Bytes(bytes, contentType);
    }

    internal static bool TryParseId(string text, out ulong id)
    {
        id = 0;
        return text.Length is > 0 and <= 20 && text.All(char.IsAsciiDigit) && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    internal static bool TryParseRev(string text, out int rev)
    {
        rev = 0;
        return text.Length is > 0 and <= 9 && text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out rev) && rev > 0;
    }
}
