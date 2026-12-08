using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Updates;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the Dota 2 settings (install path, client version, cosmetic items). The gate attribute runs first: it
/// refuses non-admins before any body is read and caps the request body (these forms carry a path or a number).
/// </summary>
[AdminRequestGate(DotaModel.MaxBodyBytes)]
public class DotaModel : StatusPageModel
{
    public const long MaxBodyBytes = 16 * 1024;

    public const uint UpdateAppId = 570;

    private readonly SteamApiStateService _state;
    private readonly GameUpdateService _updates;
    private readonly ContentService _content;
    private readonly AdminAuditService _audit;

    public ApiAdminOverview Overview { get; private set; } = new();
    public string DotaRoot { get; private set; } = string.Empty;
    public bool DotaExeFound { get; private set; }
    public bool DotaPakFound { get; private set; }
    public string DotaExeDisplay { get; private set; } = string.Empty;
    public string DotaSteamInfDisplay { get; private set; } = string.Empty;

    [BindProperty]
    public string DotaExePath { get; set; } = string.Empty;

    [BindProperty]
    public uint DotaClientVersion { get; set; }

    public GameUpdateSnapshot UpdateSnapshot { get; private set; } = new();

    public ContentSnapshot ContentSnapshot { get; private set; } = new();

    public DotaModel(SteamApiStateService state, GameUpdateService updates, ContentService content, AdminAuditService audit)
    {
        _content = content;
        _state = state;
        _updates = updates;
        _audit = audit;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = "Dota";
        return LoadPage();
    }

    public IActionResult OnPostImportDotaItems()
    {
        var token = GetToken();
        var result = _state.ImportDotaCosmetics(token, new ApiDotaImportRequest());
        var message = result.Success ? UiText.T("Msg.Admin.CatalogUpdated", result.ItemCount, result.HeroCount) : UiText.T("Msg.Admin.CatalogFailed", UiText.Message(result.Message));
        if (Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            SetStatus(message, result.Success);
            return RedirectToPage();
        }

        var summary = _state.GetDotaCosmeticSummary(token) ?? new ApiDotaCosmeticSummary();
        return new JsonResult(new
        {
            success = result.Success,
            message,
            itemCount = summary.ItemCount,
            heroCount = summary.HeroCount,
            status = summary.LastImportStatus,
            lastImportAt = FormatImportTime(summary.LastImportAt),
            importNever = summary.LastImportAt == DateTime.MinValue,
            hasImportDetails = summary.HasImportDetails,
            importSource = summary.LastImportSource,
            importSkipped = summary.LastImportSkipped,
            importError = summary.LastImportError,
            clientVersion = summary.ClientVersion
        });
    }

    public IActionResult OnPostSetDotaPath()
    {
        var result = _state.SetDotaPath(GetToken(), DotaExePath);
        var message = result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.DotaPathFailed", UiText.Message(result.Message));
        if (Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            SetStatus(message, result.Success);
            return RedirectToPage();
        }

        return new JsonResult(new
        {
            success = result.Success,
            message,
            dotaExePath = result.DotaExePath,
            steamInfPath = result.SteamInfPath,
            clientVersion = result.ClientVersion
        });
    }

    public IActionResult OnGetBrowse(string? path)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!_state.IsWebAdmin(GetToken()))
        {
            return new JsonResult(new { success = false, message = UiText.T("Svc.Common.NotAuthorized") }) { StatusCode = StatusCodes.Status401Unauthorized };
        }

        if (!AdminFileBrowser.TryBrowse(path, out var listing, out var error) || listing == null)
        {
            return new JsonResult(new { success = false, message = UiText.Message(error) }) { StatusCode = StatusCodes.Status400BadRequest };
        }

        return new JsonResult(new
        {
            success = true,
            path = listing.Path,
            parent = listing.Parent,
            truncated = listing.Truncated,
            entries = listing.Entries.Select(e => new { name = e.Name, fullPath = e.FullPath, type = e.Type })
        });
    }

    private static string FormatImportTime(DateTime at) =>
        at == DateTime.MinValue ? UiText.T("Admin.Dota.Items.Never") : at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public IActionResult OnPostAutoDetectDotaClientVersion()
    {
        var result = _state.AutoDetectDotaClientVersion(GetToken());
        return DotaClientVersionResult(result, result.Success
            ? UiText.T("Msg.Admin.VersionSet", result.ClientVersion)
            : UiText.T("Msg.Admin.VersionDetectFailed", UiText.Message(result.Message)));
    }

    public IActionResult OnPostSetDotaClientVersion()
    {
        var result = _state.SetDotaClientVersion(GetToken(), DotaClientVersion);
        return DotaClientVersionResult(result, result.Success
            ? UiText.T("Msg.Admin.VersionSet", result.ClientVersion)
            : UiText.T("Msg.Admin.VersionSaveFailed", UiText.Message(result.Message)));
    }

    // ---- game updates (admin only through the page gate; the game is always app 570, the folder comes from the Dota setting) ----

    public IActionResult OnGetUpdateStatus()
    {
        Response.Headers["Cache-Control"] = "no-store";
        return new JsonResult(new { success = true, status = AdminText.Localize(_updates.GetSnapshot(UpdateAppId)) });
    }

    // Check also looks at the published index: when it was built for another build than the installed copy (Steam updated it), it is regenerated now.
    public IActionResult OnPostCheckUpdate()
    {
        var reindex = _content.ReindexIfOutOfDate(UpdateAppId, CurrentActor());
        if (reindex != null)
        {
            Audit("game.index.start", reindex.Accepted, "after check");
        }

        return UpdateAction("game.update.check", _updates.StartCheck(UpdateAppId), string.Empty);
    }


    // ---- content index (what the launchers download from; built only on request) ----

    public IActionResult OnGetContentStatus()
    {
        Response.Headers["Cache-Control"] = "no-store";
        return new JsonResult(new { success = true, status = AdminText.Localize(_content.GetSnapshot(UpdateAppId)) });
    }

    public IActionResult OnPostBuildIndex(bool force) => ContentAction("game.index.start", _content.StartIndex(UpdateAppId, force, CurrentActor()), force ? "confirmed" : string.Empty);

    public IActionResult OnPostCancelIndex() => ContentAction("game.index.cancel", _content.CancelIndex(UpdateAppId), string.Empty);

    private IActionResult ContentAction(string action, GameUpdateStartResult result, string mode)
    {
        Audit(action, result.Accepted, mode);
        if (Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            SetStatus(result.Accepted ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotStart", UiText.Message(result.Message)), result.Accepted);
            return RedirectToPage();
        }

        Response.Headers["Cache-Control"] = "no-store";
        return new JsonResult(new { success = result.Accepted, message = UiText.Message(result.Message), status = AdminText.Localize(_content.GetSnapshot(UpdateAppId)) });
    }

    private IActionResult UpdateAction(string action, GameUpdateStartResult result, string mode)
    {
        Audit(action, result.Accepted, mode);
        var isAjax = Request.Headers["X-Requested-With"] == "XMLHttpRequest";
        if (!isAjax)
        {
            SetStatus(result.Accepted ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotStart", UiText.Message(result.Message)), result.Accepted);
            return RedirectToPage();
        }

        Response.Headers["Cache-Control"] = "no-store";
        return new JsonResult(new { success = result.Accepted, message = UiText.Message(result.Message), status = AdminText.Localize(_updates.GetSnapshot(UpdateAppId)), content = AdminText.Localize(_content.GetSnapshot(UpdateAppId)) });
    }

    private AdminActor CurrentActor() =>
        _state.TryGetWebAdmin(GetToken(), out var username, out var steamId) ? new AdminActor(username, steamId) : new AdminActor(string.Empty, 0);

    // One audit row per action: the app and the outcome only (no paths, no steamcmd text).
    private void Audit(string action, bool accepted, string mode)
    {
        try
        {
            var actor = CurrentActor();
            if (actor.IsValid)
            {
                _audit.Record(actor, action, "app:" + UpdateAppId, (accepted ? "ok" : "refused") + (mode.Length > 0 ? " " + mode : string.Empty));
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // an audit failure never blocks the action
        }
    }

    private IActionResult LoadPage()
    {
        var token = GetToken();
        var overview = _state.GetAdminOverview(token);
        if (overview == null)
        {
            return RedirectToPage("/Auth/Login");
        }

        Overview = overview;
        DotaRoot = overview.DotaCosmetics.DotaPath ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(DotaRoot))
        {
            var exe = Path.Combine(DotaRoot, "game", "bin", "win64", "dota2.exe");
            DotaExeFound = System.IO.File.Exists(exe);
            DotaExeDisplay = exe;
            DotaSteamInfDisplay = Path.Combine(DotaRoot, "game", "dota", "steam.inf");
            DotaPakFound = AdminFileBrowser.FindPak(DotaRoot) != null;
        }

        DotaClientVersion = overview.DotaCosmetics.ClientVersion;
        UpdateSnapshot = _updates.GetSnapshot(UpdateAppId); // the page shows AdminText.Localize(UpdateSnapshot)
        ContentSnapshot = _content.GetSnapshot(UpdateAppId);
        return Page();
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult DotaClientVersionResult(ApiDotaClientVersionResult result, string message)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            return new JsonResult(new { success = result.Success, message, clientVersion = result.ClientVersion });
        }

        SetStatus(message, result.Success);
        return RedirectToPage();
    }
}
