using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the Dota 2 settings (install path, client version, cosmetic items). The gate attribute runs first: it
/// refuses non-admins before any body is read and caps the request body (these forms carry a path or a number).
/// </summary>
[AdminRequestGate(DotaModel.MaxBodyBytes)]
public class DotaModel : PageModel
{
    public const long MaxBodyBytes = 16 * 1024;

    private readonly SteamApiStateService _state;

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

    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    public DotaModel(SteamApiStateService state)
    {
        _state = state;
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
        var message = result.Success ? $"Catalog updated: {result.ItemCount} items, {result.HeroCount} heroes." : $"Could not import catalog: {result.Message}";
        if (Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            StatusMessage = message;
            return RedirectToPage();
        }

        var summary = _state.GetDotaCosmeticSummary(token) ?? new ApiDotaCosmeticSummary();
        return new JsonResult(new
        {
            success = result.Success,
            message,
            itemCount = summary.ItemCount,
            heroCount = summary.HeroCount,
            equippedCount = summary.EquippedCount,
            status = summary.LastImportStatus,
            lastImportAt = FormatImportTime(summary.LastImportAt)
        });
    }

    public IActionResult OnPostSetDotaPath()
    {
        var result = _state.SetDotaPath(GetToken(), DotaExePath);
        var message = result.Success ? result.Message : $"Could not set Dota path: {result.Message}";
        if (Request.Headers["X-Requested-With"] != "XMLHttpRequest")
        {
            StatusMessage = message;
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
            return new JsonResult(new { success = false, message = "Not authorized." }) { StatusCode = StatusCodes.Status401Unauthorized };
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
            entries = listing.Entries.Select(e => new { name = e.Name, fullPath = e.FullPath, type = e.Type })
        });
    }

    private static string FormatImportTime(DateTime at) =>
        at == DateTime.MinValue ? "never" : at.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public IActionResult OnPostAutoDetectDotaClientVersion()
    {
        var result = _state.AutoDetectDotaClientVersion(GetToken());
        return DotaClientVersionResult(result, result.Success
            ? $"ClientVersion set to {result.ClientVersion}."
            : $"Could not detect ClientVersion: {result.Message}");
    }

    public IActionResult OnPostSetDotaClientVersion()
    {
        var result = _state.SetDotaClientVersion(GetToken(), DotaClientVersion);
        return DotaClientVersionResult(result, result.Success
            ? $"ClientVersion set to {result.ClientVersion}."
            : $"Could not save ClientVersion: {result.Message}");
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
        return Page();
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult DotaClientVersionResult(ApiDotaClientVersionResult result, string message)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            return new JsonResult(new { success = result.Success, message, clientVersion = result.ClientVersion });
        }

        StatusMessage = message;
        return RedirectToPage();
    }
}
