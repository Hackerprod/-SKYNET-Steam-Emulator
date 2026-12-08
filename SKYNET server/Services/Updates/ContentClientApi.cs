using System.Globalization;
using SKYNET.Content;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Updates;

/// <summary>
/// The launcher-facing half of game updates: <c>GET api/updates/{appId}/info</c>, <c>.../manifest/{manifestId}</c> and
/// <c>.../file?manifest=&amp;path=</c> (always a Range). A file is served only when its path is a KEY of the published manifest (the text of
/// the request is never joined to a folder), the manifest id is the published one, and the file on disk still has the indexed size and time.
/// Nothing is served while an update owns the folder. There is no listing.
/// </summary>
public static class ContentClientApi
{
    public const long MaxRangeBytes = 16L * 1024 * 1024;
    private const int Block = 256 * 1024;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/updates/{appId}/info", Info);
        api.MapGet("/updates/{appId}/manifest/{manifestId}", Manifest);
        api.MapGet("/updates/{appId}/file", File);
    }

    private static string Token(HttpContext http) => SteamApiStateService.GetBearerToken(http.Request) ?? string.Empty;

    // 401/403 as the Workshop, 404 for a game that is not set up, 429 over the per-token call budget.
    private static IResult? Gate(HttpContext http, SteamApiStateService state, ContentService content, WorkshopRateLimiter limiter, string appText, bool counted, out uint appId)
    {
        appId = 0;
        if (!uint.TryParse(appText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
        {
            return Results.NotFound();
        }

        var token = Token(http);
        switch (state.ResolveContentClient(token, id, out _))
        {
            case WorkshopAccess.Unauthorized:
                return Results.Unauthorized();
            case WorkshopAccess.Forbidden:
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!content.IsSupported(id))
        {
            return Results.NotFound();
        }

        if (counted && !limiter.TryHit("content", token, content.Options.InfoPerMinute, 60))
        {
            http.Response.Headers["Retry-After"] = "30";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        appId = id;
        return null;
    }

    private static IResult NotServing(HttpContext http, string state)
    {
        http.Response.Headers["Retry-After"] = "30";
        return Results.Json(new { error = "not available", state }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static IResult Info(HttpContext http, SteamApiStateService state, ContentService content, WorkshopRateLimiter limiter, string appId)
    {
        var denied = Gate(http, state, content, limiter, appId, true, out var id);
        if (denied != null)
        {
            return denied;
        }

        http.Response.Headers["Cache-Control"] = "no-store";
        var s = content.GetSnapshot(id, forAdmin: false);
        // An index built for another build than the installed copy describes the old game: it is announced as "refreshing" with nothing of it
        // (no manifest id, build or sizes), so a launcher that does not know "indexStale" still waits instead of reading it as current.
        var old = s.OutOfDate;
        var body = new Dictionary<string, object?>
        {
            ["appId"] = id,
            ["state"] = s.State,
            ["manifestId"] = old ? string.Empty : s.ManifestId,
            ["clientVersion"] = old ? 0 : s.ClientVersion,
            ["versionDate"] = old ? string.Empty : s.VersionDate,
            ["buildId"] = old ? string.Empty : s.BuildId,
            ["totalBytes"] = old ? 0 : s.TotalBytes,
            ["fileCount"] = old ? 0 : s.FileCount,
            ["indexedUtc"] = old ? string.Empty : s.IndexedUtc,
            ["chunkSize"] = ContentHasher.ChunkSize,
            ["chunkHash"] = "sha256",
            ["largestFileBytes"] = old ? 0 : s.LargestFileBytes,
            ["indexStale"] = old,
            ["message"] = old ? "The server is preparing the update for the new build. Try again in a few minutes."
                : s.State == "ready" ? (s.LastIndexFailed ? "The last index failed; the previous one is still served." : string.Empty) : s.State == "refreshing" ? "The server is updating the game. Try again in a few minutes." : s.Message
        };
        // Steam's own state of the served build, when the server's copy has it complete (see ContentSteamState); omitted otherwise.
        if (!old && s.ManifestId.Length > 0 && content.SteamStateOf(id, s.BuildId) is { } steam)
        {
            body["steam"] = new
            {
                buildId = steam.BuildId.ToString(CultureInfo.InvariantCulture),
                targetBuildId = steam.TargetBuildId.ToString(CultureInfo.InvariantCulture),
                stateFlags = steam.StateFlags,
                sizeOnDisk = steam.SizeOnDisk,
                depots = steam.Depots.Select(d => new { id = d.Id, manifest = d.Manifest, size = d.Size })
            };
        }

        return Results.Json(body);
    }

    private static IResult Manifest(HttpContext http, SteamApiStateService state, ContentService content, WorkshopRateLimiter limiter, string appId, string manifestId)
    {
        var denied = Gate(http, state, content, limiter, appId, true, out var id);
        if (denied != null)
        {
            return denied;
        }

        if (!content.TryGetServing(id, out var manifest, out var gzip, out var current))
        {
            return NotServing(http, current);
        }

        if (!string.Equals(manifest.ManifestId, manifestId, StringComparison.Ordinal))
        {
            return Results.NotFound();
        }

        var etag = "\"" + manifest.ManifestId + "\"";
        http.Response.Headers["ETag"] = etag;
        http.Response.Headers["Cache-Control"] = "private, no-cache";
        foreach (var candidate in http.Request.Headers["If-None-Match"].ToString().Split(',', StringSplitOptions.TrimEntries))
        {
            if (candidate == etag)
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }
        }

        http.Response.Headers["Content-Encoding"] = "gzip";
        http.Response.Headers["X-Content-Manifest"] = manifest.ManifestId;
        return Results.Bytes(gzip, "application/json");
    }

    private static async Task<IResult> File(HttpContext http, SteamApiStateService state, ContentService content, WorkshopRateLimiter limiter, GameUpdateService updates, string appId)
    {
        var denied = Gate(http, state, content, limiter, appId, false, out var id);
        if (denied != null)
        {
            return denied;
        }

        if (!content.TryGetServing(id, out var manifest, out _, out var current))
        {
            return NotServing(http, current);
        }

        var query = http.Request.Query;
        if (query["manifest"].Count != 1 || query["path"].Count != 1)
        {
            return Results.BadRequest(new { error = "manifest and path are required" });
        }

        if (!string.Equals(query["manifest"].ToString(), manifest.ManifestId, StringComparison.Ordinal))
        {
            http.Response.Headers["X-Content-Manifest"] = manifest.ManifestId;
            return Results.Json(new { error = "manifest changed", manifestId = manifest.ManifestId }, statusCode: StatusCodes.Status410Gone);
        }

        // Only a key of the manifest is ever used; the request text itself never reaches the file system.
        if (!manifest.ByPath.TryGetValue(query["path"].ToString(), out var entry))
        {
            return Results.NotFound();
        }

        if (!TryParseRange(http.Request.Headers.Range.ToString(), entry.Size, out var start, out var end, out var rangeProblem))
        {
            if (rangeProblem == StatusCodes.Status416RangeNotSatisfiable)
            {
                http.Response.Headers["Content-Range"] = "bytes */" + entry.Size.ToString(CultureInfo.InvariantCulture);
            }

            return Results.StatusCode(rangeProblem);
        }

        var token = Token(http);
        var tokenKey = "content:tok:" + token;
        if (!limiter.TryEnter(tokenKey, content.Options.PerTokenStreams))
        {
            http.Response.Headers["Retry-After"] = "5";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (!limiter.TryEnter("content:global", content.GlobalStreamLimit(id)))
        {
            limiter.Leave(tokenKey);
            http.Response.Headers["Retry-After"] = "5";
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        try
        {
            if (!updates.TryResolveApp(id, out var game, out _) || !ContentPathRules.TryResolve(game.InstallRoot, entry.Path, out var full) || !NoReparseOnPath(game.InstallRoot, full))
            {
                return Results.NotFound();
            }

            FileStream stream;
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists)
                {
                    content.ScheduleReindex(id);
                    return Results.Json(new { error = "file changed" }, statusCode: StatusCodes.Status409Conflict);
                }

                if (info.Length != entry.Size || info.LastWriteTimeUtc.Ticks != entry.MtimeTicks)
                {
                    content.ScheduleReindex(id);
                    return Results.Json(new { error = "file changed" }, statusCode: StatusCodes.Status409Conflict);
                }

                stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, Block, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            using (stream)
            {
                var length = end - start + 1;
                var response = http.Response;
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.ContentType = "application/octet-stream";
                response.ContentLength = length;
                response.Headers["Content-Range"] = $"bytes {start.ToString(CultureInfo.InvariantCulture)}-{end.ToString(CultureInfo.InvariantCulture)}/{entry.Size.ToString(CultureInfo.InvariantCulture)}";
                response.Headers["Accept-Ranges"] = "bytes";
                response.Headers["ETag"] = "\"" + entry.HashHex + "\"";
                response.Headers["X-Content-Manifest"] = manifest.ManifestId;
                response.Headers["Cache-Control"] = "private, no-store";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[Block];
                long left = length;
                var sinceCheck = 0L;
                while (left > 0)
                {
                    if (sinceCheck >= ContentHasher.ChunkSize || sinceCheck == 0)
                    {
                        sinceCheck = 0;
                        // the folder was taken over by an update (or a new manifest published) mid-transfer: cut the connection, the client replans
                        if (!content.StillServing(id, manifest.ManifestId))
                        {
                            http.Abort();
                            return Results.Empty;
                        }
                    }

                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), http.RequestAborted);
                    if (read <= 0)
                    {
                        http.Abort();
                        return Results.Empty;
                    }

                    await response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted);
                    left -= read;
                    sinceCheck += read;
                }
            }

            return Results.Empty;
        }
        catch (OperationCanceledException)
        {
            return Results.Empty;
        }
        finally
        {
            limiter.Leave("content:global");
            limiter.Leave(tokenKey);
        }
    }

    /// <summary>Exactly one range <c>bytes=a-b</c> or <c>bytes=a-</c>, inside the file, cut to the per-request maximum. Anything else is refused.</summary>
    public static bool TryParseRange(string header, long size, out long start, out long end, out int problem)
    {
        start = 0;
        end = 0;
        problem = StatusCodes.Status400BadRequest;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.Contains(','))
        {
            return false;
        }

        var spec = header.Substring(6).Trim();
        var dash = spec.IndexOf('-');
        if (dash <= 0 || !TryDigits(spec.Substring(0, dash), out start))
        {
            return false;
        }

        var tail = spec.Substring(dash + 1);
        long last = size - 1;
        if (tail.Length > 0)
        {
            if (!TryDigits(tail, out var requested))
            {
                return false;
            }

            if (requested < start)
            {
                problem = StatusCodes.Status416RangeNotSatisfiable;
                return false;
            }

            last = Math.Min(last, requested);
        }

        if (start >= size)
        {
            problem = StatusCodes.Status416RangeNotSatisfiable;
            return false;
        }

        end = last - start >= MaxRangeBytes ? start + (MaxRangeBytes - 1) : last;
        problem = 0;
        return true;
    }

    // Digits only; a number too large for a long saturates (so a huge end is an open range and a huge start is past the end).
    private static bool TryDigits(string text, out long value)
    {
        value = 0;
        if (text.Length == 0 || text.Length > 40)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            value = long.MaxValue;
        }

        return true;
    }

    // Every folder from the game root down to the file must be a plain folder (a junction made after the index would lead elsewhere).
    private static bool NoReparseOnPath(string root, string full)
    {
        try
        {
            var current = new DirectoryInfo(Path.GetDirectoryName(full)!);
            var stop = Path.GetFullPath(root).TrimEnd('\\', '/');
            while (current != null && !string.Equals(current.FullName.TrimEnd('\\', '/'), stop, StringComparison.OrdinalIgnoreCase))
            {
                if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                current = current.Parent;
            }

            return current != null && !new FileInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
