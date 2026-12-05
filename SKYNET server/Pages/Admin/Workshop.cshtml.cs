using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the hosted Workshop (Dota 2 bot scripts). Every handler checks the admin web session; every POST is
/// antiforgery-validated by Razor Pages. The gate attribute runs first: it refuses non-admins before any body is read and
/// caps the request body.
/// </summary>
[AdminRequestGate(WorkshopModel.MaxBodyBytes)]
public class WorkshopModel : StatusPageModel
{
    /// <summary>Every handler of this page takes small forms; the zip upload has its own page (<see cref="WorkshopUploadModel"/>).</summary>
    public const long MaxBodyBytes = 256 * 1024;

    private readonly SteamApiStateService _state;
    private readonly WorkshopAdminService _workshop;
    private readonly AdminAuditService _audit;

    public IReadOnlyList<WorkshopAdminItem> Items { get; private set; } = Array.Empty<WorkshopAdminItem>();
    public IReadOnlyList<WorkshopForeignRow> ForeignRows { get; private set; } = Array.Empty<WorkshopForeignRow>();
    public int ForeignRowsTotal { get; private set; }
    public WorkshopFetchStatus Fetch { get; private set; } = new();
    public WorkshopDotaBuild? DotaBuild { get; private set; }
    public IReadOnlyList<WorkshopSuggestionState> Suggestions { get; private set; } = Array.Empty<WorkshopSuggestionState>();

    private readonly SteamCmdLocator _steamCmd;
    private readonly SteamCmdProvisioner _provisioner;

    public WorkshopModel(SteamApiStateService state, WorkshopAdminService workshop, AdminAuditService audit, SteamCmdLocator steamCmd, SteamCmdProvisioner provisioner)
    {
        _steamCmd = steamCmd;
        _provisioner = provisioner;
        _state = state;
        _workshop = workshop;
        _audit = audit;
    }

    public IActionResult OnGet()
    {
        if (!IsAdmin())
        {
            return RedirectToPage("/Auth/Login");
        }

        ViewData["Title"] = "Workshop";
        Items = _workshop.ListHosted();
        ForeignRows = _workshop.ListForeignRows();
        ForeignRowsTotal = _workshop.CountForeignRows();
        Fetch = _workshop.TakeFetchStatus();
        Suggestions = WorkshopSuggestions.Compute(_workshop.Suggestions, Items, Fetch); // the list and the hosted rows are read once above
        DotaBuild = _state.GetWorkshopDotaBuild();
        return Page();
    }

    /// <summary>The steamcmd status row: state (notinstalled, downloading, preparing, ready, failed), the resolved path, the managed folder and the saved override.</summary>
    internal object SteamCmdJson()
    {
        var status = _provisioner.GetStatus();
        var resolution = _steamCmd.Resolve();
        return new
        {
            state = status.State,
            reason = UiText.Message(status.Reason),
            path = resolution.Path ?? string.Empty,
            source = resolution.Source,
            managedFolder = _steamCmd.ManagedFolder,
            savedPath = _steamCmd.SavedPath,
            unprepared = resolution.Unprepared
        };
    }

    public IActionResult OnGetSteamCmdStatus()
    {
        Response.Headers["Cache-Control"] = "no-store";
        return IsAdmin() ? new JsonResult(SteamCmdJson()) : Denied();
    }

    /// <summary>"Prepare steamcmd": downloads and prepares the managed copy (one job at a time).</summary>
    public IActionResult OnPostSteamCmdPrepare()
    {
        if (!IsAdmin()) return Denied();
        var running = _provisioner.Start();
        return new JsonResult(new { success = true, message = running ? UiText.T("Msg.Admin.SteamCmdPreparing") : UiText.T("Msg.Admin.SteamCmdAlreadyReady"), steamCmd = SteamCmdJson() });
    }

    /// <summary>Saves the admin's steamcmd path (the exe or its folder); empty goes back to automatic.</summary>
    public IActionResult OnPostSteamCmdPath(string? steamCmdPath)
    {
        if (!IsAdmin()) return Denied();
        var ok = _steamCmd.TrySetSaved(steamCmdPath, out var error);
        Audit("workshop.steamcmd.path", 0, ok);
        return new JsonResult(new { success = ok, message = ok ? UiText.T("Msg.Admin.SteamCmdPathSaved") : UiText.Message(error), steamCmd = SteamCmdJson() });
    }

    // Same server-side folder browser as the Dota path picker: names only, local paths, admin only.
    public IActionResult OnGetBrowse(string? path)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!IsAdmin())
        {
            return Denied();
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
            entries = listing.Entries.Where(e => e.Type != "file").Select(e => new { name = e.Name, fullPath = e.FullPath, type = e.Type })
        });
    }

    public IActionResult OnGetFetchStatus()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!IsAdmin())
        {
            return Denied();
        }

        return new JsonResult(FetchJson(_workshop.FetchStatus));
    }

    public IActionResult OnPostImportFolder(string? folderPath, string? itemId, string? title, string? license, string? sourceNote, bool skipDisallowed = false)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.ImportFolder(folderPath, itemId, title, license, sourceNote, skipDisallowed));
    }

    public IActionResult OnPostFetch(string? itemId, string? license, string? sourceNote, bool skipDisallowed = false)
    {
        if (!IsAdmin()) return Denied();
        var result = _workshop.StartFetch(itemId, license, sourceNote, skipDisallowed);
        if (IsAjax())
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), started = result.Success });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotStart", UiText.Message(result.Message)), result.Success);
        return RedirectToPage();
    }

    /// <summary>One click on a suggested script: only ids of the configured list are accepted.</summary>
    public IActionResult OnPostAddSuggestion(string? itemId)
    {
        if (!IsAdmin()) return Denied();
        var result = _workshop.AddSuggestion(itemId);
        Audit("workshop.suggestion.add", ulong.TryParse(itemId, out var id) ? id : 0, result.Success);
        if (IsAjax())
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), started = result.Success, id = itemId });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotStart", UiText.Message(result.Message)), result.Success);
        return RedirectToPage();
    }

    public IActionResult OnPostUpdate(ulong id, string? title, string? description, string? license, string? sourceNote)
    {
        if (!IsAdmin()) return Denied();
        var result = _workshop.Update(id, title, description, license, sourceNote);
        Audit("workshop.edit", id, result.Success);
        return Respond(result);
    }

    /// <summary>"Fetch metadata": one anonymous request to Steam's public details API for this item, started by the admin only.</summary>
    public IActionResult OnPostFetchMetadata(ulong id, bool overwriteEdits)
    {
        if (!IsAdmin()) return Denied();
        var result = _workshop.StartMetadataFetch(id, overwriteEdits);
        Audit(overwriteEdits ? "workshop.metadata.fetch.overwrite" : "workshop.metadata.fetch", id, result.Success);
        if (IsAjax())
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), started = result.Success, id = id.ToString() });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotStart", UiText.Message(result.Message)), result.Success);
        return RedirectToPage();
    }

    /// <summary>
    /// Admin thumbnail. Only the stored name of the preview is used (never a path or a name from the request); no row or no file gives
    /// the built-in default image. Works for hidden rows, so it is not the public preview route.
    /// </summary>
    public IActionResult OnGetPreview(ulong id)
    {
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!IsAdmin())
        {
            return Denied();
        }

        var (bytes, type) = _workshop.ReadPreview(id);
        return File(bytes ?? WorkshopDefaultPreview.Bytes, type ?? "image/png");
    }

    public IActionResult OnPostVisibility(ulong id, bool makePublic)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.SetVisibility(id, makePublic));
    }

    public IActionResult OnPostDelete(ulong id)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.Delete(id));
    }

    public IActionResult OnPostDeleteForeign(ulong id)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.DeleteForeignRow(id));
    }

    public IActionResult OnPostAdopt(ulong id)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.AdoptForeignRow(id));
    }

    // One audit row per action: the id and the outcome only (no text, no addresses).
    private void Audit(string action, ulong id, bool success)
    {
        try
        {
            var cookie = Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;
            if (_state.TryGetWebAdmin(cookie, out var username, out var steamId))
            {
                _audit.Record(new AdminActor(username, steamId), action, "workshop:" + id, success ? "ok" : "refused");
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // an audit failure never blocks the action
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1048576.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB"
    };

    public static string FormatTime(uint unix) =>
        unix == 0 ? "-" : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private bool IsAdmin() => _state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty);

    private bool IsAjax() => Request.Headers["X-Requested-With"] == "XMLHttpRequest";

    private IActionResult Denied() => IsAjax() || Request.Method == "GET"
        ? new JsonResult(new { success = false, message = UiText.T("Svc.Common.NotAuthorized") }) { StatusCode = StatusCodes.Status401Unauthorized }
        : RedirectToPage("/Auth/Login");

    private IActionResult Respond(WorkshopAdminResult result)
    {
        if (IsAjax())
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), id = result.PublishedFileId.ToString(), conflict = result.Conflict });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotComplete", UiText.Message(result.Message)), result.Success);
        return RedirectToPage();
    }

    internal static object FetchJson(WorkshopFetchStatus s) => new
    {
        state = s.State,
        itemId = s.ItemId.ToString(),
        success = s.Success,
        outcome = s.Outcome,
        message = UiText.Message(s.Message)
    };
}
