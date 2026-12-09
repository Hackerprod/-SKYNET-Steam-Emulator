namespace SKYNET_server.Services;

/// <summary>
/// The one shared JSON endpoint of the server-side file explorer (the tree/list/toolbar component at
/// <c>Pages/Shared/_FileExplorer.cshtml</c>, behaviour in <c>wwwroot/js/file-explorer.js</c>): a single admin-gated
/// GET under <c>/api/admin/fs/browse</c>, used by the migrated Dota install-path picker and by Workshop's two
/// folder pickers (steamcmd path, import source folder). Gated by the same one-line web-admin cookie check as every
/// other admin page handler (<see cref="SteamApiStateService.IsWebAdmin"/>), the same precedent already used by
/// <see cref="Captures.CaptureBrowserEndpoints"/>. Setup's first-run wizard keeps its own handler
/// (<c>Pages/Setup/Index.cshtml.cs</c>'s <c>OnGetDotaBrowseAsync</c>) because it runs before any admin session can
/// exist and is gated/serialized differently (setup session + the Finish lock); it calls the same
/// <see cref="AdminFileBrowser.BrowseJson"/> shaping helper this endpoint calls, so the listing/shaping logic exists
/// exactly once despite the two call paths.
/// </summary>
public static class FileExplorerEndpoints
{
    /// <summary>Extensions a caller may ask for; everything else falls back to no file entries (dirs only).</summary>
    private static readonly IReadOnlySet<string> ExeOnly = new HashSet<string>(StringComparer.Ordinal) { "exe" };

    public static void MapFileExplorer(this RouteGroupBuilder api)
    {
        api.MapGet("/admin/fs/browse", (HttpRequest request, HttpResponse response, string? path, string? ext, SteamApiStateService state) =>
        {
            response.Headers["Cache-Control"] = "no-store";
            if (!IsWebAdmin(request, state))
            {
                return Results.Unauthorized();
            }

            var (success, payload) = AdminFileBrowser.BrowseJson(path, ext == "exe" ? ExeOnly : null);
            return Results.Json(payload, statusCode: success ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        });
    }

    /// <summary>The exact one-line cookie check Dota's and Workshop's own page handlers already use.</summary>
    private static bool IsWebAdmin(HttpRequest request, SteamApiStateService state) =>
        state.IsWebAdmin(request.Cookies[SteamApiStateService.WebSessionCookieName]);
}
