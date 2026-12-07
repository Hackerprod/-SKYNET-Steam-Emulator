using SKYNET_server.Services.Captures;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// JSON endpoints under /api/backends for the admin pages: module list with state, one module, its request trace, its log lines, its capture
/// flow lookup and the data reset. WebSocket connections show as <c>ws-open</c> and <c>ws-close</c> rows with the mode websocket. All of them require a web administrator (web session cookie or bearer token).
/// </summary>
public static class BackendAdminApi
{
    private const int DefaultTake = 200;
    private const int MaxTake = 500;

    public static void MapBackendAdmin(this RouteGroupBuilder api)
    {
        api.MapGet("/backends", (HttpRequest request, SteamApiStateService state, BackendCatalog catalog, BackendRuntimeCache runtimes, BackendTraceService trace, BackendDocumentStore store, BackendWebSocketRegistry sockets, SKYNET_server.Services.Plugins.PluginPackager packager) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            return Results.Json(catalog.List().Select(d => Describe(d, runtimes, trace, store, sockets, packager)).ToList());
        });

        api.MapGet("/backends/{id}", (HttpRequest request, string id, SteamApiStateService state, BackendCatalog catalog, BackendRuntimeCache runtimes, BackendTraceService trace, BackendDocumentStore store, BackendWebSocketRegistry sockets, SKYNET_server.Services.Plugins.PluginPackager packager) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var definition = catalog.Find(id);
            return definition == null ? Results.NotFound() : Results.Json(Describe(definition, runtimes, trace, store, sockets, packager));
        });

        api.MapGet("/backends/{id}/trace", (HttpRequest request, string id, long? since, int? take, string? text, string? mode, string? status, SteamApiStateService state, BackendCatalog catalog, BackendTraceService trace) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            if (catalog.Find(id) == null)
            {
                return Results.NotFound();
            }

            var entries = trace.GetSince(since ?? 0);
            var latest = entries.Count > 0 ? entries[^1].Seq : since ?? 0;
            var rows = entries.Where(e => e.Module == id && IsRequest(e) && Matches(e, text, mode, status)).Reverse()
                .Take(Math.Clamp(take ?? DefaultTake, 1, MaxTake)).Select(Row).ToList();
            return Results.Json(new { latest, rows });
        });

        api.MapGet("/backends/{id}/logs", (HttpRequest request, string id, long? since, int? take, SteamApiStateService state, BackendCatalog catalog, BackendTraceService trace) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            if (catalog.Find(id) == null)
            {
                return Results.NotFound();
            }

            var entries = trace.GetSince(since ?? 0);
            var latest = entries.Count > 0 ? entries[^1].Seq : since ?? 0;
            var rows = entries.Where(e => e.Module == id && !IsRequest(e)).Reverse().Take(Math.Clamp(take ?? DefaultTake, 1, MaxTake))
                .Select(e => new { seq = e.Seq, t = e.TimestampUtc, kind = e.Kind, message = e.Detail }).ToList();
            return Results.Json(new { latest, rows });
        });

        api.MapGet("/backends/{id}/flow", (HttpRequest request, string id, long seq, SteamApiStateService state, BackendTraceService trace, CaptureBrowser browser, FlowCaptureSource flows) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var entry = trace.GetSince(seq - 1).FirstOrDefault(e => e.Seq == seq && e.Module == id);
            if (entry == null || entry.Session.Length == 0 || !browser.Exists(entry.Session))
            {
                return Results.NotFound();
            }

            var call = flows.FindBackendCall(entry.Session, id, entry.Method, entry.Host, entry.Path, entry.TimestampUtc);
            return call == null ? Results.NotFound() : Results.Json(new { session = entry.Session, call });
        });

        api.MapDelete("/backends/{id}/data", (HttpRequest request, string id, SteamApiStateService state, BackendCatalog catalog, BackendDocumentStore store) =>
        {
            if (!CaptureBrowserEndpoints.IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            return catalog.Find(id) == null ? Results.NotFound() : Results.Json(new { deleted = store.DeleteModule(id) });
        });
    }

    private static bool IsRequest(BackendTraceEntry entry) => entry.Method.Length > 0 && entry.Kind is "respond" or "forward" or "error" or "ws-open" or "ws-close";

    private static string ModeOf(BackendTraceEntry entry) => entry.Kind switch { "respond" => "emulated", "forward" => "forward", "ws-open" or "ws-close" => "websocket", _ => "error" };

    private static bool Matches(BackendTraceEntry entry, string? text, string? mode, string? status)
    {
        if (!string.IsNullOrWhiteSpace(mode) && ModeOf(entry) != mode.Trim())
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = status.Trim().ToLowerInvariant();
            var actual = entry.Status.ToString();
            var hit = wanted.Length == 3 && wanted.EndsWith("xx", StringComparison.Ordinal) ? actual.StartsWith(wanted[0]) : actual == wanted;
            if (!hit)
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var hay = string.Join(' ', entry.Method, entry.Host, entry.Path, entry.Kind == "error" ? entry.Detail : string.Empty);
            return hay.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static object Row(BackendTraceEntry entry) => new
    {
        seq = entry.Seq,
        t = entry.TimestampUtc,
        method = entry.Method,
        host = entry.Host,
        path = entry.Path,
        mode = ModeOf(entry),
        status = entry.Status,
        ms = entry.Ms,
        error = entry.Kind == "error" ? entry.Detail : string.Empty,
        detail = entry.Kind is "ws-open" or "ws-close" ? entry.Detail : string.Empty,
        session = entry.Session,
    };

    private static Dictionary<string, object?> Describe(BackendDefinition d, BackendRuntimeCache runtimes, BackendTraceService trace, BackendDocumentStore store, BackendWebSocketRegistry sockets, SKYNET_server.Services.Plugins.PluginPackager packager)
    {
        var runtime = d.Claims ? runtimes.Ensure(d) : new BackendRuntimeState(false, null, d.Error);
        var counters = trace.Counters(d.Id);
        var usage = store.Usage(d.Id);
        var reloads = trace.GetSince(0).Count(e => e.Module == d.Id && e.Kind == "reload");
        return new Dictionary<string, object?>
        {
            ["id"] = d.Id,
            ["name"] = d.Name,
            ["enabled"] = d.Enabled,
            ["appIds"] = d.AppIds,
            ["hosts"] = d.Hosts,
            ["state"] = runtime.Loaded ? "loaded" : d.Enabled || d.Error != null ? "error" : "disabled",
            ["loadedUtc"] = runtime.LoadedUtc,
            ["reloads"] = reloads,
            ["error"] = d.Error ?? runtime.Error,
            ["conflicts"] = d.Conflicts,
            ["previousVersions"] = packager.PreviousCount(SKYNET_server.Services.Plugins.PluginKind.Backend, d.Id),
            ["data"] = new Dictionary<string, object?> { ["documents"] = usage.Documents, ["chars"] = usage.Chars },
            ["counters"] = new Dictionary<string, object?>
            {
                ["requests"] = counters.Requests,
                ["emulated"] = counters.Emulated,
                ["forwarded"] = counters.Forwarded,
                ["errors"] = counters.Errors,
                ["wsActive"] = sockets.ActiveCount(d.Id),
                ["wsOpened"] = counters.WsOpened,
                ["wsFrames"] = counters.WsFrames,
                ["lastRequestUtc"] = counters.LastRequestTicks == 0 ? null : new DateTime(counters.LastRequestTicks, DateTimeKind.Utc),
            },
        };
    }
}
