using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Setup;

/// <summary>
/// First-run wizard. Exists only while no administrator account does (the middleware answers 404 for /setup otherwise, and every
/// handler checks again). Opening the page issues the setup session; every other handler needs it.
/// </summary>
[RequestSizeLimit(16 * 1024)]
public class IndexModel : PageModel
{
    private readonly SetupGate _gate;
    private readonly SteamApiStateService _state;
    private readonly GameServerSettingsService _settings;
    private readonly IConfiguration _configuration;

    public IndexModel(SetupGate gate, SteamApiStateService state, GameServerSettingsService settings, IConfiguration configuration)
    {
        _gate = gate;
        _state = state;
        _settings = settings;
        _configuration = configuration;
    }

    private const int MaxBrowsePathLength = 520;
    private static readonly TimeSpan DotaStepTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DotaQuickTimeout = TimeSpan.FromSeconds(15);

    private bool HasSession => _gate.IsSessionValid(Request.Cookies[SetupGate.SessionCookieName]);

    /// <summary>Serves the wizard and, if the request has no valid setup session yet, issues one (the other handlers need it).</summary>
    public IActionResult OnGet()
    {
        if (!_gate.Pending)
        {
            return Redirect("/");
        }

        ViewData["UseAppShell"] = false;
        ViewData["Title"] = UiText.T("Setup.Page.Title");
        Response.Headers["Cache-Control"] = "no-store";
        if (!HasSession && _gate.IssueSession() is { } sessionId)
        {
            Response.Cookies.Append(SetupGate.SessionCookieName, sessionId, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/setup",
                IsEssential = true,
                Secure = Request.IsHttps,
                MaxAge = SetupGate.SessionLifetime
            });
        }

        return Page();
    }

    /// <summary>What the network step starts from: the host addresses and the CURRENT configuration. Needs the setup session.</summary>
    public IActionResult OnGetInit()
    {
        if (!_gate.Pending)
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-store";
        if (!HasSession)
        {
            return Unauthorized();
        }

        var current = _settings.Current;

        return new JsonResult(new
        {
            success = true,
            hostIps = GameServerSettingsService.GetHostIPv4Addresses(),
            network = new { advertisedIp = current.AdvertisedServerIp }
        });
    }

    /// <summary>Checks one step on the server without changing anything: step=admin or network.</summary>
    public IActionResult OnPostValidate()
    {
        if (!_gate.Pending)
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-store";
        if (!HasSession)
        {
            return Unauthorized();
        }

        var form = ReadForm();
        switch (form["step"].ToString())
        {
            case "admin":
            {
                var username = form["username"].ToString();
                var errors = AdminErrors(username, form["password"].ToString(), form["confirm"].ToString());
                return new JsonResult(new { success = errors.Count == 0, errors = errors.ToDictionary(e => e.Key, e => UiText.Message(e.Value)) });
            }
            case "network":
            {
                var ip = form["advertisedIp"].ToString();
                return GameServerSettingsService.IsValidAdvertisedIp(ip)
                    ? new JsonResult(new { success = true })
                    : Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.Message($"'{ip.Trim()}' is not a valid IP address (four decimal numbers 0-255, or IPv6).") });
            }
            default:
                return Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.T("Msg.Setup.UnknownStep") });
        }
    }

    /// <summary>
    /// Dota step, part 1: saves the install from a dota2.exe path through the same service call as the admin Dota page (the root
    /// is derived from the exe, the client version is read from steam.inf). Applied immediately, not at Finish. Needs the setup
    /// session and runs under the Finish lock, so it can never run after the setup closed.
    /// </summary>
    public async Task<IActionResult> OnPostDotaPathAsync()
    {
        var exe = ReadForm()["exe"].ToString();
        return await RunDotaStepAsync(
            () => _state.SetDotaPathDuringSetup(exe),
            result => result.Success
                ? new JsonResult(new { success = true, clientVersion = result.ClientVersion })
                : Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.Message(result.Message) }));
    }

    /// <summary>Dota step, part 2: loads the item catalog from the saved folder, the same import as the admin Update items button.</summary>
    public async Task<IActionResult> OnPostDotaItemsAsync()
    {
        return await RunDotaStepAsync(
            () => _state.HasStoredDotaPath()
                ? _state.ImportDotaCosmeticsAfterUpdate()
                : new ApiDotaItemImportResult { Success = false, Message = "Select dota2.exe." },
            result => result.Success
                ? new JsonResult(new { success = true, itemCount = result.ItemCount, heroCount = result.HeroCount })
                : Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.Message(result.Message) }));
    }

    /// <summary>
    /// The folder browser of the Dota step: the very same listing as the admin Dota page (AdminFileBrowser.TryBrowse: drives, folders
    /// and dota2.exe files, nothing else), behind the setup session.
    /// </summary>
    public async Task<IActionResult> OnGetDotaBrowseAsync(string? path)
    {
        return await RunDotaStepAsync(
            () =>
            {
                if (path is { Length: > MaxBrowsePathLength })
                {
                    return (Listing: (AdminFileBrowser.Listing?)null, Error: "The path is too long.");
                }

                return AdminFileBrowser.TryBrowse(path, out var listing, out var error)
                    ? (Listing: listing, Error: string.Empty)
                    : (Listing: (AdminFileBrowser.Listing?)null, Error: error);
            },
            result => result.Listing == null
                ? Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.Message(result.Error) })
                : new JsonResult(new
                {
                    success = true,
                    path = result.Listing.Path,
                    parent = result.Listing.Parent,
                    truncated = result.Listing.Truncated,
                    entries = result.Listing.Entries.Select(e => new { name = e.Name, fullPath = e.FullPath, type = e.Type })
                }),
            DotaQuickTimeout);
    }

    /// <summary>
    /// Suggests an existing Dota 2 install (the Steam registry entries and library folders, via DotaInstallDetector). It only reports
    /// the location of dota2.exe; nothing is saved until the person confirms it with DotaPath.
    /// </summary>
    public async Task<IActionResult> OnGetDotaDetectAsync()
    {
        return await RunDotaStepAsync(
            () =>
            {
                try
                {
                    var root = DotaInstallDetector.Detect();
                    return root == null ? null : DotaInstallDetector.ExePath(root);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return null;
                }
            },
            exe => new JsonResult(new { success = true, exe }),
            DotaQuickTimeout);
    }

    // The service call runs on a pool thread under a hard timeout; the answer (and its translation) is built back on the request thread.
    private async Task<IActionResult> RunDotaStepAsync<T>(Func<T> work, Func<T, IActionResult> respond, TimeSpan? timeout = null)
    {
        Response.Headers["Cache-Control"] = "no-store";
        await _gate.FinishLock.WaitAsync(HttpContext.RequestAborted);
        try
        {
            if (!_gate.Pending)
            {
                return NotFound();
            }

            if (!HasSession)
            {
                return Unauthorized();
            }

            try
            {
                return respond(await Task.Run(work).WaitAsync(timeout ?? DotaStepTimeout, HttpContext.RequestAborted));
            }
            catch (TimeoutException)
            {
                return Json(StatusCodes.Status504GatewayTimeout, new { success = false, message = UiText.T("Msg.Setup.DotaTimeout") });
            }
        }
        finally
        {
            _gate.FinishLock.Release();
        }
    }

    public async Task<IActionResult> OnPostFinishAsync()
    {
        Response.Headers["Cache-Control"] = "no-store";
        var form = ReadForm();
        var result = await _state.FinishFirstRunSetupAsync(new FirstRunFinishRequest
        {
            SessionId = Request.Cookies[SetupGate.SessionCookieName],
            Username = form["username"].ToString(),
            Password = form["password"].ToString(),
            Confirm = form["confirm"].ToString(),
            NetworkChanged = form["networkChanged"].ToString() == "1",
            AdvertisedIp = form["advertisedIp"].ToString(),
            RemoteIp = SteamApiStateService.GetClientIp(Request)
        }, _settings, _gate, HttpContext.RequestAborted);

        switch (result.Outcome)
        {
            case FirstRunFinishOutcome.Gone:
                return NotFound();
            case FirstRunFinishOutcome.SessionEnded:
                return Json(StatusCodes.Status401Unauthorized, new { success = false, code = "session", message = UiText.Message(result.Message) });
            case FirstRunFinishOutcome.Invalid:
                return Json(StatusCodes.Status400BadRequest, new { success = false, field = result.Field, message = UiText.Message(result.Message) });
            case FirstRunFinishOutcome.Failed:
                return Json(StatusCodes.Status500InternalServerError, new { success = false, field = result.Field, message = UiText.Message(result.Message) });
        }

        // Same options Login uses for a session without "remember me".
        Response.Cookies.Append(SteamApiStateService.WebSessionCookieName, result.AccessToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            Secure = Request.IsHttps,
            Expires = DateTimeOffset.UtcNow.AddHours(12)
        });
        Response.Cookies.Delete(SetupGate.SessionCookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/setup",
            IsEssential = true,
            Secure = Request.IsHttps
        });

        return new JsonResult(new { success = true, redirect = "/admin" });
    }

    private Dictionary<string, string> AdminErrors(string username, string password, string confirm) => _state.ValidateSetupAdmin(username, password, confirm);

    // A request with a non-form body is answered like an empty form (every field then fails its own validation) instead of throwing.
    private IFormCollection ReadForm()
    {
        if (!Request.HasFormContentType)
        {
            return FormCollection.Empty;
        }

        try
        {
            return Request.Form;
        }
        catch (InvalidDataException)
        {
            return FormCollection.Empty;
        }
    }

    private static JsonResult Json(int status, object value) => new(value) { StatusCode = status };
}
