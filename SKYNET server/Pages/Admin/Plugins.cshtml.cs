using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Plugins;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Export, import and rollback of Game Coordinator plugins and backend modules, for the Coordinators card and the Backends pages. The
/// gate runs first (non-admins are refused before any body is read; the multipart limit is applied while the upload is read, before it is
/// buffered); every POST is antiforgery-validated by Razor Pages. The handlers have no bound parameters on purpose (binding would read the
/// form before the checks). All the work is in <see cref="PluginPackager"/>.
/// </summary>
[AdminRequestGate(PluginsModel.MaxBodyBytes, MaxMultipartBytes = PluginsModel.MaxBodyBytes)]
public class PluginsModel : PageModel
{
    public const long MaxZipBytes = 64L * 1024 * 1024;
    public const long MaxBodyBytes = MaxZipBytes + 1024 * 1024;

    private readonly SteamApiStateService _state;
    private readonly PluginPackager _packager;
    private readonly AdminAuditService _audit;
    private readonly ILogger<PluginsModel> _logger;

    public PluginsModel(SteamApiStateService state, PluginPackager packager, AdminAuditService audit, ILogger<PluginsModel> logger)
    {
        _state = state;
        _packager = packager;
        _audit = audit;
        _logger = logger;
    }

    public IActionResult OnGet() => RedirectToPage("/Admin/Index");

    // Download of the zip. A plain read: it changes nothing, so it needs no antiforgery token.
    public IActionResult OnGetExport()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!TryKind(Request.Query["kind"], out var kind))
        {
            return Failure(UiText.T("Admin.Plugins.NotUnderstood"), StatusCodes.Status400BadRequest);
        }

        var id = Request.Query["id"].ToString();
        var withTests = string.Equals(Request.Query["tests"].ToString(), "true", StringComparison.Ordinal);
        PluginExport export;
        try
        {
            export = _packager.Export(kind, id, withTests);
        }
        catch (PluginException ex)
        {
            return Failure(UiText.T("Admin.Plugins.ExportRefused", ex.Message), StatusCodes.Status400BadRequest);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Plugin export failed");
            return Failure(UiText.T("Admin.Plugins.ExportRefused", ex.Message), StatusCodes.Status500InternalServerError);
        }

        var scratch = Path.GetDirectoryName(export.Path)!;
        Response.OnCompleted(() =>
        {
            _packager.Discard(scratch);
            return Task.CompletedTask;
        });
        Response.Headers["X-Skynet-Skipped-Files"] = export.Skipped.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new FileStreamResult(new FileStream(export.Path, FileMode.Open, FileAccess.Read, FileShare.Read), "application/zip") { FileDownloadName = export.FileName };
    }

    public async Task<IActionResult> OnPostImportAsync()
    {
        if (!_state.TryGetWebAdmin(GetToken(), out var username, out var steamId))
        {
            return Denied();
        }

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync();
        }
        catch (InvalidDataException)
        {
            // The multipart limit of the gate was hit while the upload was being read.
            return Reply(false, UiText.T("Admin.Plugins.ZipTooLarge", MaxZipBytes / 1024 / 1024));
        }

        if (!TryKind(form["kind"].ToString(), out var kind))
        {
            return Reply(false, UiText.T("Admin.Plugins.NotUnderstood"));
        }

        var file = form.Files.GetFile("zipFile");
        if (file == null || file.Length == 0)
        {
            return Reply(false, UiText.T("Admin.Plugins.ChooseZip"));
        }

        if (file.Length > MaxZipBytes)
        {
            return Reply(false, UiText.T("Admin.Plugins.ZipTooLarge", MaxZipBytes / 1024 / 1024));
        }

        // Only the extension is looked at; the client file name never reaches the file system.
        if (!(file.FileName ?? string.Empty).EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return Reply(false, UiText.T("Admin.Plugins.ZipOnly"));
        }

        var scratch = _packager.NewScratch();
        try
        {
            var target = Path.Combine(scratch, "upload.zip");
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var input = file.OpenReadStream())
            {
                var magic = new byte[2];
                if (await input.ReadAsync(magic.AsMemory(0, 2)) != 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
                {
                    return Reply(false, UiText.T("Admin.Plugins.NotZip"));
                }

                await output.WriteAsync(magic);
                await input.CopyToAsync(output);
            }

            var outcome = await Task.Run(() => _packager.Import(kind, target));
            return Finish(outcome, kind, new AdminActor(username, steamId), "plugin.import");
        }
        finally
        {
            _packager.Discard(scratch);
        }
    }

    public async Task<IActionResult> OnPostRollbackAsync()
    {
        if (!_state.TryGetWebAdmin(GetToken(), out var username, out var steamId))
        {
            return Denied();
        }

        var form = await Request.ReadFormAsync();
        if (!TryKind(form["kind"].ToString(), out var kind))
        {
            return Reply(false, UiText.T("Admin.Plugins.NotUnderstood"));
        }

        var outcome = await Task.Run(() => _packager.Rollback(kind, form["id"].ToString()));
        return Finish(outcome, kind, new AdminActor(username, steamId), "plugin.rollback");
    }

    private IActionResult Finish(PluginOutcome outcome, PluginKind kind, AdminActor actor, string action)
    {
        var label = kind == PluginKind.Gc ? "gc " + outcome.Id : "backend " + outcome.Id;
        if (outcome.Success)
        {
            _logger.LogWarning("Admin {Actor}: {Action} {Target} (+{Added} ~{Changed} -{Removed})", actor.Name, action, label, outcome.Added, outcome.Changed, outcome.Removed);
            try
            {
                _audit.Record(actor, action, label, $"+{outcome.Added} ~{outcome.Changed} -{outcome.Removed}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write the audit row of {Action}", action);
            }
        }

        var what = kind == PluginKind.Gc ? UiText.T("Admin.Plugins.KindGc", outcome.Id) : UiText.T("Admin.Plugins.KindBackend", outcome.Id);
        var message = outcome.Code switch
        {
            PluginOutcome.Imported => UiText.T("Admin.Plugins.Imported", what, outcome.Added, outcome.Changed, outcome.Removed),
            PluginOutcome.RolledBack => UiText.T("Admin.Plugins.RolledBack", what, outcome.Added, outcome.Changed, outcome.Removed),
            PluginOutcome.Refused => UiText.T("Admin.Plugins.Refused", outcome.Detail),
            PluginOutcome.Busy => UiText.T("Admin.Plugins.Busy"),
            PluginOutcome.NothingToRollBack => UiText.T("Admin.Plugins.NothingToRollBack"),
            _ => UiText.T("Admin.Plugins.Failed", outcome.Detail)
        };
        return Reply(outcome.Success, message);
    }

    private static bool TryKind(string? text, out PluginKind kind)
    {
        kind = PluginKind.Gc;
        switch (text)
        {
            case "gc": kind = PluginKind.Gc; return true;
            case "backend": kind = PluginKind.Backend; return true;
            default: return false;
        }
    }

    private IActionResult Reply(bool success, string message) => new JsonResult(new { success, message });

    private IActionResult Failure(string message, int status) => new JsonResult(new { success = false, message }) { StatusCode = status };

    private IActionResult Denied() => new JsonResult(new { success = false, message = UiText.T("Admin.Plugins.NotAuthorized") }) { StatusCode = StatusCodes.Status401Unauthorized };

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;
}
