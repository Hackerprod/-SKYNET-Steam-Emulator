using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// JSON endpoints of the capture browser under /api/captures/{session}/... (reads, and deleting a session). All of them require a web administrator,
/// by the web session cookie (as the Admin pages) or by bearer token.
/// </summary>
public static class CaptureBrowserEndpoints
{
    public static void MapCaptureBrowser(this RouteGroupBuilder api)
    {
        api.MapDelete("/captures/{session}", (HttpRequest request, string session, CaptureBrowser browser, SteamApiStateService state) =>
        {
            if (!IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            if (!CaptureStore.IsValidSession(session))
            {
                return Results.BadRequest();
            }

            return browser.Delete(session) ? Results.NoContent() : Results.NotFound();
        });

        api.MapGet("/captures/{session}/sources", (HttpRequest request, string session, CaptureBrowser browser, SteamApiStateService state) =>
        {
            if (!IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            if (!browser.Exists(session))
            {
                return Results.NotFound();
            }

            var apps = browser.Decoder.Apps().Select(a => new { appId = a.AppId, name = a.Name });
            return Results.Json(new
            {
                session,
                sources = browser.SourcesOf(session).Select(s => new { name = s.Name, columns = s.Columns }),
                apps,
            });
        });

        api.MapGet("/captures/{session}/calls/{source}", (HttpRequest request, string session, string source, int? skip, int? take, string? text, string? dir, string? host, string? status, uint? app, CaptureBrowser browser, SteamApiStateService state) =>
        {
            if (!IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var src = browser.Exists(session) ? browser.Source(source) : null;
            if (src == null || !browser.SourcesOf(session).Contains(src))
            {
                return Results.NotFound();
            }

            var filter = new CaptureFilter(text?.Trim() ?? string.Empty, dir?.Trim() ?? string.Empty, host?.Trim() ?? string.Empty, status?.Trim() ?? string.Empty);
            var page = src.GetPage(session, filter, Math.Max(0, skip ?? 0), Math.Clamp(take ?? 100, 1, CaptureBrowser.MaxPage), new CaptureViewOptions(app ?? 0, 0));
            return Results.Json(new { total = page.Total, matched = page.Matched, rows = page.Rows.Select(r => new { id = r.Id, cells = r.Cells, tone = r.Tone }) });
        });

        api.MapGet("/captures/{session}/calls/{source}/{id:int}", (HttpRequest request, string session, string source, int id, uint? app, int? skip, CaptureBrowser browser, SteamApiStateService state) =>
        {
            if (!IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var src = browser.Exists(session) ? browser.Source(source) : null;
            var detail = src?.GetDetail(session, id, new CaptureViewOptions(app ?? 0, skip ?? 0));
            return detail == null ? Results.NotFound() : Results.Json(detail);
        });

        api.MapGet("/captures/{session}/calls/{source}/{id:int}/body", (HttpRequest request, HttpResponse response, string session, string source, int id, string? part, string? decode, string? inline, string? download, CaptureBrowser browser, SteamApiStateService state) =>
        {
            if (!IsAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var src = browser.Exists(session) ? browser.Source(source) : null;
            var body = src?.GetBody(session, id, part == "res" ? "res" : "req", Flag(decode), Flag(inline));
            if (body == null)
            {
                return Results.NotFound();
            }

            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Content-Security-Policy"] = "sandbox";
            return Flag(download) || !Flag(inline)
                ? Results.File(body.Stream, "application/octet-stream", body.FileName)
                : Results.File(body.Stream, body.ContentType);
        });
    }

    private static bool Flag(string? value) => value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The caller is a web administrator: cookie of the web UI, or a bearer token.</summary>
    public static bool IsAdmin(HttpRequest request, SteamApiStateService state)
    {
        // A cookie is sent along by any page the browser has open: a state-changing request must come from this server's own origin.
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && request.Headers.Origin.Count > 0
            && !(Uri.TryCreate(request.Headers.Origin[0], UriKind.Absolute, out var origin) && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var token = request.Cookies[SteamApiStateService.WebSessionCookieName] ?? SteamApiStateService.GetBearerToken(request);
        return state.IsWebAdmin(token);
    }
}
