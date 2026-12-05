using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// The admin page. The gate runs first (non-admins are refused before any body is read, admin bodies are capped); every POST is
/// antiforgery-validated by Razor Pages. The game coordinators section (GcState / GcSet) reads and switches coordinators only
/// through <see cref="GcCatalogService"/>; no game is named here.
/// </summary>
[AdminRequestGate(IndexModel.MaxBodyBytes)]
public class IndexModel : StatusPageModel
{
    public const long MaxBodyBytes = 8 * 1024;

    // The game coordinators section is a developer page and stays English (see the web-language paragraph of the skill).
    private const string CoordinatorsNotUnderstood = "The request was not understood (appId and enabled must be sent once, enabled as true or false). Nothing was changed.";
    private const string CoordinatorsNotAuthorized = "Not authorized.";
    private const int RecentChanges = 20;

    private readonly SteamApiStateService _state;
    private readonly GcCatalogService _catalog;
    private readonly AdminAuditService _audit;
    private readonly DotaDedicatedServerSupervisor? _dedicated;

    public ApiAdminOverview Overview { get; private set; } = new();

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

    public object CoordinatorsState { get; private set; } = new { };

    public IndexModel(SteamApiStateService state, GcCatalogService catalog, AdminAuditService audit, DotaDedicatedServerSupervisor? dedicated = null)
    {
        _state = state;
        _catalog = catalog;
        _audit = audit;
        _dedicated = dedicated;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = UiText.T("Layout.Nav.Admin");
        return LoadPage();
    }

    public IActionResult OnPostResetPassword()
    {
        var token = GetToken();
        return AjaxResult(
            _state.ResetUserPassword(token, ResetTargetSteamId, NewAdminPassword),
            UiText.T("Msg.Admin.PasswordReset"));
    }

    public IActionResult OnPostPersona()
    {
        var token = GetToken();
        return AjaxResult(
            _state.AdminSetPersona(token, TargetSteamId, TargetPersonaName),
            UiText.T("Msg.Admin.UsernameUpdated"));
    }

    public IActionResult OnPostCreateAccount()
    {
        var token = GetToken();
        var result = _state.AdminCreateWebAccount(token, CreateUsername, CreateUsername, CreatePassword, false);
        return AjaxResult(result != null, result != null ? UiText.T("Msg.Admin.AccountCreated", result.Username) : UiText.T("Msg.Admin.AccountCreateFailed"));
    }

    public IActionResult OnPostDeleteUser()
    {
        var token = GetToken();
        return AjaxResult(
            _state.AdminDeleteUser(token, DeleteSteamId),
            UiText.T("Msg.Admin.UserDeleted"));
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
        return AjaxResult(result.Success, UiText.Message(result.Message));
    }

    public IActionResult OnPostToggleAdmin()
    {
        var token = GetToken();
        var overview = _state.GetAdminOverview(token);
        var account = overview?.Accounts.FirstOrDefault(a => a.SteamId == ToggleAdminSteamId);
        var makeAdmin = account != null && !account.IsAdmin;
        return AjaxResult(
            _state.AdminSetAdmin(token, ToggleAdminSteamId, makeAdmin),
            makeAdmin ? UiText.T("Msg.Admin.Promoted") : UiText.T("Msg.Admin.AdminRemoved"));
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
        CoordinatorsState = BuildCoordinatorsState();
        GsAdvertisedIp = overview.GameServerSettings.AdvertisedServerIp;
        GsDedicatedEnabled = overview.GameServerSettings.DedicatedEnabled;
        GsBindIp = overview.GameServerSettings.DedicatedBindIp;
        GsPortStart = overview.GameServerSettings.DedicatedPortStart;
        return Page();
    }

    // Reads only the lock-free structures of the catalog and the audit table, so after the gate it never waits behind an exchange.
    public IActionResult OnGetGcState()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!_state.IsWebAdmin(GetToken()))
        {
            return CoordinatorsDenied();
        }

        return new JsonResult(BuildCoordinatorsState());
    }

    // Strict parsing: exactly one "appId" (digits only) and exactly one "enabled" that is "true" or "false" in lower case.
    // Anything else is refused with success=false before the switch, the state or the audit trail is touched.
    public IActionResult OnPostGcSet()
    {
        // The actor is resolved once, here, before the switch lock is ever taken.
        if (!_state.TryGetWebAdmin(GetToken(), out var username, out var steamId))
        {
            return CoordinatorsDenied();
        }

        if (!TryParseSetRequest(Request.Form, out var appId, out var enabled))
        {
            return new JsonResult(new { success = false, message = CoordinatorsNotUnderstood, state = BuildCoordinatorsState() });
        }

        var result = _catalog.SetEnabled(appId, enabled, new AdminActor(username, steamId));
        return new JsonResult(new
        {
            success = result.Success,
            message = result.Message,
            state = BuildCoordinatorsState()
        });
    }

    internal static bool TryParseSetRequest(IFormCollection form, out uint appId, out bool enabled)
    {
        appId = 0;
        enabled = false;
        if (!form.TryGetValue("appId", out var appValues) || appValues.Count != 1
            || !form.TryGetValue("enabled", out var enabledValues) || enabledValues.Count != 1)
        {
            return false;
        }

        var appText = appValues[0] ?? string.Empty;
        if (appText.Length == 0 || appText.Length > 10 || !appText.All(char.IsAsciiDigit) || !uint.TryParse(appText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out appId))
        {
            return false;
        }

        switch (enabledValues[0])
        {
            case "true": enabled = true; return true;
            case "false": enabled = false; return true;
            default: return false;
        }
    }

    private object BuildCoordinatorsState()
    {
        var dedicated = SafeDedicatedCount();
        var rows = _catalog.List().Select(row => new
        {
            appId = row.AppId,
            name = row.Name,
            kind = row.Kind,
            source = row.Source,
            enabled = row.Enabled,
            state = row.State,
            version = row.Version,
            hostServices = row.HostServices,
            loaded = row.Loaded,
            sessions = row.Sessions,
            messagesIn = row.MessagesIn,
            messagesOut = row.MessagesOut,
            rejected = row.RejectedWhileDisabled,
            lastActivityUtc = row.LastActivityUtc,
            lastError = row.LastError,
            changedAtUtc = row.ChangedAtUtc,
            changedBy = row.ChangedBy,
            dedicatedRunning = row.HostServices.Contains("dota", StringComparer.OrdinalIgnoreCase) ? dedicated : null
        }).ToList();
        var changes = _audit.Recent(RecentChanges).Select(entry => new
        {
            atUtc = entry.AtUtc,
            actor = entry.ActorName,
            actorSteamId = entry.ActorSteamId.ToString(),
            action = entry.Action,
            target = entry.Target,
            detail = entry.Detail
        }).ToList();
        return new { rows, changes, nowUtc = DateTime.UtcNow };
    }

    private int? SafeDedicatedCount()
    {
        try { return _dedicated?.CountLive(); }
        catch (Exception) { return null; }
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult AjaxResult(bool success, string message)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            return new JsonResult(new { success, message });
        SetStatus(message, success);
        return RedirectToPage();
    }

    private IActionResult CoordinatorsDenied() => Request.Headers["X-Requested-With"] == "XMLHttpRequest" || Request.Method == "GET"
        ? new JsonResult(new { success = false, message = CoordinatorsNotAuthorized }) { StatusCode = StatusCodes.Status401Unauthorized }
        : RedirectToPage("/Auth/Login");
}
