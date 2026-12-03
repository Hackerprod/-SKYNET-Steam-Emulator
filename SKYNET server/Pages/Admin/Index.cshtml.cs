using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;

namespace SKYNET_server.Pages.Admin;

public class IndexModel : PageModel
{
    private readonly SteamApiStateService _state;

    public ApiAdminOverview Overview { get; private set; } = new();
    public string DotaRoot { get; private set; } = string.Empty;
    public bool DotaExeFound { get; private set; }
    public bool DotaPakFound { get; private set; }
    public string DotaExeDisplay { get; private set; } = string.Empty;
    public string DotaSteamInfDisplay { get; private set; } = string.Empty;

    [BindProperty]
    public string NewAdminPassword { get; set; } = string.Empty;

    [BindProperty]
    public ulong ResetTargetSteamId { get; set; }

    [BindProperty]
    public ulong TargetSteamId { get; set; }

    [BindProperty]
    public string TargetPersonaName { get; set; } = string.Empty;

    [BindProperty]
    public string CreateUsername { get; set; } = string.Empty;

    [BindProperty]
    public string CreatePassword { get; set; } = string.Empty;

    [BindProperty]
    public string DotaExePath { get; set; } = string.Empty;

    [BindProperty]
    public uint DotaClientVersion { get; set; }

    [BindProperty]
    public ulong EquipmentSteamId { get; set; }

    [BindProperty]
    public uint EquipmentHeroId { get; set; }

    [BindProperty]
    public string EquipmentHeroName { get; set; } = string.Empty;

    [BindProperty]
    public uint EquipmentSlotId { get; set; }

    [BindProperty]
    public string EquipmentSlot { get; set; } = string.Empty;

    [BindProperty]
    public uint EquipmentDefIndex { get; set; }

    [BindProperty]
    public uint EquipmentStyle { get; set; }

    [BindProperty]
    public ulong DeleteSteamId { get; set; }

    [BindProperty]
    public ulong ToggleAdminSteamId { get; set; }

    [BindProperty]
    public string GsAdvertisedIp { get; set; } = string.Empty;

    [BindProperty]
    public bool GsDedicatedEnabled { get; set; }

    [BindProperty]
    public string GsBindIp { get; set; } = "0.0.0.0";

    [BindProperty]
    public int GsPortStart { get; set; } = 27025;

    [TempData]
    public string StatusMessage { get; set; } = string.Empty;

    public IndexModel(SteamApiStateService state)
    {
        _state = state;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = "Admin";
        return LoadPage();
    }

    public IActionResult OnPostResetPassword()
    {
        var token = GetToken();
        return AjaxResult(
            _state.ResetUserPassword(token, ResetTargetSteamId, NewAdminPassword),
            "Password reset.");
    }

    public IActionResult OnPostPersona()
    {
        var token = GetToken();
        return AjaxResult(
            _state.AdminSetPersona(token, TargetSteamId, TargetPersonaName),
            "Username updated.");
    }

    public IActionResult OnPostCreateAccount()
    {
        var token = GetToken();
        var result = _state.AdminCreateWebAccount(token, CreateUsername, CreateUsername, CreatePassword, false);
        return AjaxResult(result != null, result != null ? $"Account '{result.Username}' created." : "Could not create account. Username may already exist.");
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

    public IActionResult OnPostEquipDotaItem()
    {
        var token = GetToken();
        return AjaxResult(
            _state.EquipDotaItemFromAdmin(token, new ApiDotaEquipItemRequest
            {
                SteamId = EquipmentSteamId,
                HeroId = EquipmentHeroId,
                HeroName = EquipmentHeroName,
                Slot = EquipmentSlot,
                SlotId = EquipmentSlotId,
                DefIndex = EquipmentDefIndex,
                Style = EquipmentStyle
            }),
            "Item equipped.");
    }

    public IActionResult OnPostClearDotaEquipment()
    {
        var token = GetToken();
        return AjaxResult(
            _state.ClearDotaEquipmentFromAdmin(token, EquipmentSteamId),
            "Equipment cleared.");
    }

    public IActionResult OnPostDeleteUser()
    {
        var token = GetToken();
        return AjaxResult(
            _state.AdminDeleteUser(token, DeleteSteamId),
            "User deleted.");
    }

    public IActionResult OnPostGameServerSettings()
    {
        var token = GetToken();
        var result = _state.UpdateGameServerSettings(token, new ApiGameServerSettings
        {
            AdvertisedServerIp = GsAdvertisedIp ?? string.Empty,
            DedicatedEnabled = GsDedicatedEnabled,
            DedicatedBindIp = string.IsNullOrWhiteSpace(GsBindIp) ? "0.0.0.0" : GsBindIp,
            DedicatedPortStart = GsPortStart
        });
        return AjaxResult(result.Success, result.Message);
    }

    public IActionResult OnPostToggleAdmin()
    {
        var token = GetToken();
        var overview = _state.GetAdminOverview(token);
        var account = overview?.Accounts.FirstOrDefault(a => a.SteamId == ToggleAdminSteamId);
        var makeAdmin = account != null && !account.IsAdmin;
        return AjaxResult(
            _state.AdminSetAdmin(token, ToggleAdminSteamId, makeAdmin),
            makeAdmin ? "User promoted to admin." : "Admin rights removed.");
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
        GsAdvertisedIp = overview.GameServerSettings.AdvertisedServerIp;
        GsDedicatedEnabled = overview.GameServerSettings.DedicatedEnabled;
        GsBindIp = overview.GameServerSettings.DedicatedBindIp;
        GsPortStart = overview.GameServerSettings.DedicatedPortStart;
        return Page();
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult AjaxResult(bool success, string message)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            return new JsonResult(new { success, message });
        StatusMessage = message;
        return RedirectToPage();
    }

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
