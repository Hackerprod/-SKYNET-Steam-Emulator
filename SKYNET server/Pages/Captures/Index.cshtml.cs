using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Captures;

namespace SKYNET_server.Pages.Captures;

public class IndexModel : PageModel
{
    private readonly SteamApiStateService _state;
    private readonly CaptureBrowser _browser;

    public IndexModel(SteamApiStateService state, CaptureBrowser browser)
    {
        _state = state;
        _browser = browser;
    }

    public List<CaptureSessionSummary> Sessions { get; private set; } = new();

    public IActionResult OnGet()
    {
        if (!_state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName]))
        {
            return RedirectToPage("/Auth/Login");
        }

        Sessions = _browser.List();
        return Page();
    }

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? bytes + " B" : value.ToString("0.#") + " " + units[unit];
    }
}
