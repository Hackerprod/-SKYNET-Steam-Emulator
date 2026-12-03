using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the hosted Workshop (Dota 2 bot scripts). Every handler checks the admin web session; every POST is
/// antiforgery-validated by Razor Pages. The gate attribute runs first: it refuses non-admins before any body is read and
/// caps the request body.
/// </summary>
[AdminRequestGate(WorkshopModel.MaxBodyBytes)]
public class WorkshopModel : PageModel
{
    /// <summary>Every handler of this page takes small forms; the zip upload has its own page (<see cref="WorkshopUploadModel"/>).</summary>
    public const long MaxBodyBytes = 256 * 1024;

    private readonly SteamApiStateService _state;
    private readonly WorkshopAdminService _workshop;

    public IReadOnlyList<WorkshopAdminItem> Items { get; private set; } = Array.Empty<WorkshopAdminItem>();
    public IReadOnlyList<WorkshopForeignRow> ForeignRows { get; private set; } = Array.Empty<WorkshopForeignRow>();
    public int ForeignRowsTotal { get; private set; }
    public WorkshopFetchStatus Fetch { get; private set; } = new();

    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    public WorkshopModel(SteamApiStateService state, WorkshopAdminService workshop)
    {
        _state = state;
        _workshop = workshop;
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
        return Page();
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
            return new JsonResult(new { success = false, message = error }) { StatusCode = StatusCodes.Status400BadRequest };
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
            return new JsonResult(new { success = result.Success, message = result.Message, started = result.Success });
        }

        StatusMessage = (result.Success ? string.Empty : "Could not start: ") + result.Message;
        return RedirectToPage();
    }

    public IActionResult OnPostUpdate(ulong id, string? title, string? description, string? license, string? sourceNote)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.Update(id, title, description, license, sourceNote));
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

    // ---- helpers -------------------------------------------------------------------------------------
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / 1048576.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB"
    };

    public static string FormatTime(uint unix) =>
        unix == 0 ? "-" : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private bool IsAdmin() => _state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty);

    private bool IsAjax() => Request.Headers["X-Requested-With"] == "XMLHttpRequest";

    private IActionResult Denied() => IsAjax() || Request.Method == "GET"
        ? new JsonResult(new { success = false, message = "Not authorized." }) { StatusCode = StatusCodes.Status401Unauthorized }
        : RedirectToPage("/Auth/Login");

    private IActionResult Respond(WorkshopAdminResult result)
    {
        if (IsAjax())
        {
            return new JsonResult(new { success = result.Success, message = result.Message, id = result.PublishedFileId.ToString() });
        }

        StatusMessage = (result.Success ? string.Empty : "Could not complete: ") + result.Message;
        return RedirectToPage();
    }

    internal static object FetchJson(WorkshopFetchStatus s) => new
    {
        state = s.State,
        itemId = s.ItemId.ToString(),
        success = s.Success,
        outcome = s.Outcome,
        message = s.Message
    };
}
