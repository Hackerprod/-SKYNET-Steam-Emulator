using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Admin;

/// <summary>
/// Admin page of the game coordinators: the list of every installed coordinator with its state and counters, and an
/// enable/disable button for each. The gate runs first (non-admins are refused before any body is read); every POST is
/// antiforgery-validated by Razor Pages. All data comes from <see cref="GcCatalogService"/>; no game is named here.
/// </summary>
[AdminRequestGate(CoordinatorsModel.MaxBodyBytes)]
public class CoordinatorsModel : PageModel
{
    public const long MaxBodyBytes = 8 * 1024;
    private const int RecentChanges = 20;

    private readonly SteamApiStateService _state;
    private readonly GcCatalogService _catalog;
    private readonly AdminAuditService _audit;
    private readonly DotaDedicatedServerSupervisor? _dedicated;

    public CoordinatorsModel(SteamApiStateService state, GcCatalogService catalog, AdminAuditService audit, DotaDedicatedServerSupervisor? dedicated = null)
    {
        _state = state;
        _catalog = catalog;
        _audit = audit;
        _dedicated = dedicated;
    }

    public object InitialState { get; private set; } = new { };

    public IActionResult OnGet()
    {
        if (!_state.IsWebAdmin(Token()))
        {
            return RedirectToPage("/Auth/Login");
        }

        ViewData["Title"] = "Coordinators";
        InitialState = BuildState();
        return Page();
    }

    // Reads only the lock-free structures of the catalog and the audit table, so after the gate it never waits behind an exchange.
    public IActionResult OnGetState()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!_state.IsWebAdmin(Token()))
        {
            return Denied();
        }

        return new JsonResult(BuildState());
    }

    // Strict parsing: exactly one "appId" (digits only) and exactly one "enabled" that is "true" or "false" in lower case.
    // Anything else is refused with success=false before the switch, the state or the audit trail is touched.
    public IActionResult OnPostSet()
    {
        // The actor is resolved once, here, before the switch lock is ever taken.
        if (!_state.TryGetWebAdmin(Token(), out var username, out var steamId))
        {
            return Denied();
        }

        if (!TryParseSetRequest(Request.Form, out var appId, out var enabled))
        {
            return new JsonResult(new { success = false, message = "The request was not understood (appId and enabled must be sent once, enabled as true or false). Nothing was changed.", state = BuildState() });
        }

        var result = _catalog.SetEnabled(appId, enabled, new AdminActor(username, steamId));
        return new JsonResult(new
        {
            success = result.Success,
            message = result.Message,
            state = BuildState()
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

    private object BuildState()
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

    private string Token() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult Denied() => Request.Headers["X-Requested-With"] == "XMLHttpRequest" || Request.Method == "GET"
        ? new JsonResult(new { success = false, message = "Not authorized." }) { StatusCode = StatusCodes.Status401Unauthorized }
        : RedirectToPage("/Auth/Login");
}
