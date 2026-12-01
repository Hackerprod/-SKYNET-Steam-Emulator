using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Captures;

namespace SKYNET_server.Pages.Captures;

public class ViewModel : PageModel
{
    private readonly SteamApiStateService _state;
    private readonly CaptureBrowser _browser;

    public ViewModel(SteamApiStateService state, CaptureBrowser browser)
    {
        _state = state;
        _browser = browser;
    }

    public string Session { get; private set; } = string.Empty;

    public string SessionName { get; private set; } = string.Empty;

    public DateTime DateUtc { get; private set; }

    public List<string> Sources { get; private set; } = new();

    public IActionResult OnGet(string session)
    {
        if (!_state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName]))
        {
            return RedirectToPage("/Auth/Login");
        }

        if (!_browser.Exists(session))
        {
            return NotFound();
        }

        Session = session;
        (SessionName, DateUtc) = _browser.Describe(session);
        Sources = _browser.SourcesOf(session).Select(s => s.Name).ToList();
        return Page();
    }
}
