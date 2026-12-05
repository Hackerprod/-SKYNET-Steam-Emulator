using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// The zip upload of the Workshop admin page, on its own page so only this handler gets the large body limit. The gate runs
/// before the antiforgery filter: anonymous and non-admin requests are refused without reading the upload. The handler has
/// no bound parameters on purpose (binding would read the form before the checks); it reads the form itself.
/// </summary>
[AdminRequestGate(WorkshopUploadModel.MaxBodyBytes, MaxMultipartBytes = WorkshopUploadModel.MaxBodyBytes)]
public class WorkshopUploadModel : StatusPageModel
{
    public const long MaxUploadBytes = 256L * 1024 * 1024;
    public const long MaxBodyBytes = MaxUploadBytes + 1024 * 1024;

    private readonly WorkshopAdminService _workshop;
    private readonly WorkshopStorage _storage;

    public WorkshopUploadModel(WorkshopAdminService workshop, WorkshopStorage storage)
    {
        _workshop = workshop;
        _storage = storage;
    }

    public IActionResult OnGet() => RedirectToPage("/Admin/Workshop");

    public async Task<IActionResult> OnPostAsync()
    {
        var form = await Request.ReadFormAsync();
        var zipFile = form.Files.GetFile("zipFile");
        if (zipFile == null || zipFile.Length == 0)
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Js.Admin.Workshop.ChooseZip")));
        }

        if (zipFile.Length > MaxUploadBytes)
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Js.Admin.Workshop.ZipTooLarge")));
        }

        // Only the extension is looked at; the client file name never reaches the file system (a server-made name is used).
        if (!(zipFile.FileName ?? string.Empty).EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Respond(new WorkshopAdminResult(false, UiText.T("Msg.Admin.ZipOnly")));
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
                    return Respond(new WorkshopAdminResult(false, UiText.T("Msg.Admin.NotZip")));
                }

                await output.WriteAsync(magic);
                await input.CopyToAsync(output);
            }

            return Respond(_workshop.ImportZip(target, form["itemId"], form["title"], form["license"], form["sourceNote"], string.Equals(form["skipDisallowed"].ToString(), "true", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            WorkshopStorage.TryDelete(staging);
        }
    }

    private IActionResult Respond(WorkshopAdminResult result)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), id = result.PublishedFileId.ToString(), conflict = result.Conflict });
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Admin.CouldNotComplete", UiText.Message(result.Message)), result.Success);
        return RedirectToPage("/Admin/Workshop");
    }
}
