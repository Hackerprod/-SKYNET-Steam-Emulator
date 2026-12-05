using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Manual preview image of a hosted item, on its own page so only this handler gets the (small) upload limit. The gate runs before the
/// antiforgery filter, so a request without an admin session is refused without its body being read. The handler reads the form itself;
/// the client file name and type are never used (the bytes are checked by header and stored under a fixed name).
/// </summary>
[AdminRequestGate(WorkshopPreviewModel.MaxBodyBytes, MaxMultipartBytes = WorkshopPreviewModel.MaxBodyBytes)]
public class WorkshopPreviewModel : StatusPageModel
{
    public const long MaxBodyBytes = 2L * 1024 * 1024 + 64 * 1024;

    private readonly SteamApiStateService _state;
    private readonly WorkshopAdminService _workshop;
    private readonly AdminAuditService _audit;

    public WorkshopPreviewModel(SteamApiStateService state, WorkshopAdminService workshop, AdminAuditService audit)
    {
        _state = state;
        _workshop = workshop;
        _audit = audit;
    }

    public IActionResult OnGet() => RedirectToPage("/Admin/Workshop");

    public async Task<IActionResult> OnPostAsync()
    {
        var form = await Request.ReadFormAsync();
        var file = form.Files.GetFile("previewFile");
        if (!ulong.TryParse(form["id"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0)
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Svc.Workshop.NotFound")), 0);
        }

        if (file == null || file.Length == 0)
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Svc.Workshop.ChooseImage"), id), id);
        }

        if (file.Length > _workshop.Limits.MaxPreviewBytes)
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Svc.Workshop.ImageOverCap", _workshop.Limits.MaxPreviewBytes / (1024 * 1024)), id), id);
        }

        byte[] bytes;
        await using (var input = file.OpenReadStream())
        using (var buffer = new MemoryStream())
        {
            await input.CopyToAsync(buffer);
            bytes = buffer.ToArray();
        }

        return Respond(_workshop.SetPreview(id, bytes), id);
    }

    private IActionResult Respond(WorkshopAdminResult result, ulong id)
    {
        try
        {
            if (_state.TryGetWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName], out var username, out var steamId))
            {
                _audit.Record(new AdminActor(username, steamId), "workshop.preview.upload", "workshop:" + id, result.Success ? "ok" : "refused");
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // an audit failure never blocks the action
        }

        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), id = result.PublishedFileId.ToString() });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotComplete", UiText.Message(result.Message)), result.Success);
        return RedirectToPage("/Admin/Workshop");
    }
}
