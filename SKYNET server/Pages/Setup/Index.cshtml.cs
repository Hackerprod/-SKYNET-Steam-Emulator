using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Pages.Setup;

/// <summary>
/// First-run wizard. Exists only while no administrator account does (the middleware answers 404 for /setup otherwise, and every
/// handler checks again). Nothing but the step-1 shell is served before a correct one-time code; every other handler needs the setup session.
/// </summary>
[RequestSizeLimit(16 * 1024)]
public class IndexModel : PageModel
{
    private readonly SetupGate _gate;
    private readonly SteamApiStateService _state;
    private readonly GameServerSettingsService _settings;
    private readonly IConfiguration _configuration;
    private readonly SteamCmdLocator _steamCmdLocator;

    public IndexModel(SetupGate gate, SteamApiStateService state, GameServerSettingsService settings, IConfiguration configuration, SteamCmdLocator steamCmdLocator)
    {
        _gate = gate;
        _state = state;
        _settings = settings;
        _configuration = configuration;
        _steamCmdLocator = steamCmdLocator;
    }

    /// <summary>True when the request carries the setup session; only then are steps 2-5 rendered.</summary>
    public bool Verified { get; private set; }

    private bool HasSession => _gate.IsSessionValid(Request.Cookies[SetupGate.SessionCookieName]);

    public IActionResult OnGet()
    {
        if (!_gate.Pending)
        {
            return NotFound();
        }

        ViewData["UseAppShell"] = false;
        ViewData["Title"] = UiText.T("Setup.Page.Title");
        Response.Headers["Cache-Control"] = "no-store";
        Verified = HasSession;
        return Page();
    }

    public IActionResult OnGetStatus()
    {
        if (!_gate.Pending)
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-store";
        return new JsonResult(new { verified = HasSession });
    }

    public async Task<IActionResult> OnPostVerifyAsync()
    {
        if (!_gate.Pending)
        {
            return NotFound();
        }

        Response.Headers["Cache-Control"] = "no-store";
        var code = ReadForm()["code"].ToString();
        var outcome = _gate.TryVerify(code, HttpContext.Connection.RemoteIpAddress);
        if (outcome.Delay > TimeSpan.Zero)
        {
            await Task.Delay(outcome.Delay, HttpContext.RequestAborted);
        }

        switch (outcome.Status)
        {
            case SetupVerifyStatus.Blocked:
                Response.Headers["Retry-After"] = ((int)SetupGate.FailureWindow.TotalSeconds).ToString();
                return Json(StatusCodes.Status429TooManyRequests, new { success = false, message = UiText.T("Msg.Setup.TooManyCodes") });
            case SetupVerifyStatus.Ok:
                Response.Cookies.Append(SetupGate.SessionCookieName, outcome.SessionId!, new CookieOptions
                {
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    Path = "/setup",
                    IsEssential = true,
                    Secure = Request.IsHttps,
                    MaxAge = SetupGate.SessionLifetime
                });
                return new JsonResult(new { success = true, verified = true });
            default:
                return Json(StatusCodes.Status400BadRequest, new { success = false, message = UiText.T("Msg.Setup.WrongCode") });
        }
    }

    /// <summary>What step 3 starts from: the host addresses and the CURRENT configuration. Needs the setup session.</summary>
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
        var resolution = _steamCmdLocator.Resolve();
        var steamCmd = resolution.Path ?? _steamCmdLocator.ManagedExe;
        var steamCmdFound = resolution.Found;

        return new JsonResult(new
        {
            success = true,
            hostIps = GameServerSettingsService.GetHostIPv4Addresses(),
            network = new
            {
                advertisedIp = current.AdvertisedServerIp,
                dedicatedEnabled = current.DedicatedEnabled,
                bindIp = current.DedicatedBindIp,
                portStart = current.DedicatedPortStart
            },
            steamCmd = new { path = steamCmd, found = steamCmdFound }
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
            DedicatedEnabled = form["dedicatedEnabled"].ToString() == "1",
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
    private IFormCollection ReadForm() => Request.HasFormContentType ? Request.Form : FormCollection.Empty;

    private static JsonResult Json(int status, object value) => new(value) { StatusCode = status };
}
