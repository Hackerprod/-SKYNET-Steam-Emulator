using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;

namespace SKYNET_server.Pages.Auth;

public class RegisterModel : PageModel
{
    private readonly SteamApiStateService _state;

    [BindProperty]
    public string Username { get; set; } = string.Empty;

    [BindProperty]
    public string Password { get; set; } = string.Empty;

    [BindProperty]
    public string ConfirmPassword { get; set; } = string.Empty;

    [TempData]
    public string ErrorMessage { get; set; } = string.Empty;

    public RegisterModel(SteamApiStateService state)
    {
        _state = state;
    }

    public void OnGet()
    {
        ViewData["UseAppShell"] = false;
        ViewData["Title"] = UiText.T("Auth.Register.PageTitle");
    }

    public IActionResult OnPost()
    {
        ViewData["UseAppShell"] = false;
        ViewData["Title"] = UiText.T("Auth.Register.PageTitle");

        if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
        {
            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                return new JsonResult(new { success = false, message = UiText.T("Msg.Auth.PasswordsDiffer") });
            ErrorMessage = UiText.T("Msg.Auth.PasswordsDiffer");
            return Page();
        }

        var result = _state.RegisterWeb(Username, Password, SteamApiStateService.GetClientIp(Request));
        if (result == null)
        {
            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                return new JsonResult(new { success = false, message = UiText.T("Msg.Auth.CreateFailed") });
            ErrorMessage = UiText.T("Msg.Auth.CreateFailed");
            return Page();
        }

        Response.Cookies.Append(SteamApiStateService.WebSessionCookieName, result.AccessToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Expires = DateTimeOffset.UtcNow.AddDays(14)
        });

        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            return new JsonResult(new { success = true, message = UiText.T("Msg.Auth.Created"), redirect = Url.Page("/Index") });

        return RedirectToPage("/Index");
    }
}
