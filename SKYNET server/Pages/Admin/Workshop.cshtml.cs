using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the hosted Workshop (Dota 2 bot scripts). Every handler checks the admin web session; every POST is
/// antiforgery-validated by Razor Pages. Only the zip upload may carry a large body; all other handlers are capped small.
/// </summary>
[RequestFormLimits(MultipartBodyLengthLimit = WorkshopModel.MaxUploadBytes + 1024 * 1024, ValueLengthLimit = 64 * 1024)]
public class WorkshopModel : PageModel
{
    public const long MaxUploadBytes = 256L * 1024 * 1024;
    private const long MaxSmallBodyBytes = 256 * 1024;

    private readonly SteamApiStateService _state;
    private readonly WorkshopAdminService _workshop;
    private readonly WorkshopStorage _storage;

    public IReadOnlyList<WorkshopAdminItem> Items { get; private set; } = Array.Empty<WorkshopAdminItem>();
    public IReadOnlyList<WorkshopForeignRow> ForeignRows { get; private set; } = Array.Empty<WorkshopForeignRow>();
    public WorkshopFetchStatus Fetch { get; private set; } = new();

    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    public WorkshopModel(SteamApiStateService state, WorkshopAdminService workshop, WorkshopStorage storage)
    {
        _state = state;
        _workshop = workshop;
        _storage = storage;
    }

    // Runs before model binding: caps the request body per handler (the Kestrel default would allow 30 MB everywhere).
    public override void OnPageHandlerSelected(PageHandlerSelectedContext context)
    {
        var feature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            var name = context.HandlerMethod?.Name ?? string.Empty;
            feature.MaxRequestBodySize = string.Equals(name, "ImportZip", StringComparison.Ordinal)
                ? MaxUploadBytes + 1024 * 1024
                : MaxSmallBodyBytes;
        }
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
        Fetch = _workshop.FetchStatus;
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

    public IActionResult OnPostImportFolder(string? folderPath, string? itemId, string? title, string? license, string? sourceNote)
    {
        if (!IsAdmin()) return Denied();
        return Respond(_workshop.ImportFolder(folderPath, itemId, title, license, sourceNote));
    }

    public async Task<IActionResult> OnPostImportZip(IFormFile? zipFile, string? itemId, string? title, string? license, string? sourceNote)
    {
        if (!IsAdmin()) return Denied();
        if (zipFile == null || zipFile.Length == 0)
        {
            return Respond(new WorkshopAdminResult(false, "Choose a zip file first."));
        }

        if (zipFile.Length > MaxUploadBytes)
        {
            return Respond(new WorkshopAdminResult(false, "The zip is larger than the 256 MB limit."));
        }

        // Only the extension is looked at; the client file name never reaches the file system (a server-made name is used).
        if (!(zipFile.FileName ?? string.Empty).EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Respond(new WorkshopAdminResult(false, "Only .zip files are accepted."));
        }

        var staging = _storage.NewStagingDirectory();
        try
        {
            var target = Path.Combine(staging, "upload.zip");
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await using var input = zipFile.OpenReadStream();
                var magic = new byte[2];
                if (await input.ReadAsync(magic.AsMemory(0, 2)) != 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
                {
                    return Respond(new WorkshopAdminResult(false, "That file is not a zip archive."));
                }

                await output.WriteAsync(magic);
                await input.CopyToAsync(output);
            }

            return Respond(_workshop.ImportZip(target, itemId, title, license, sourceNote));
        }
        finally
        {
            WorkshopStorage.TryDelete(staging);
        }
    }

    public IActionResult OnPostFetch(string? itemId, string? license, string? sourceNote)
    {
        if (!IsAdmin()) return Denied();
        var result = _workshop.StartFetch(itemId, license, sourceNote);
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
