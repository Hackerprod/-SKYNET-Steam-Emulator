using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;

namespace SKYNET_server.Pages.Backends;

public class IndexModel : PageModel
{
    private readonly SteamApiStateService _state;

    public IndexModel(SteamApiStateService state)
    {
        _state = state;
    }

    public IActionResult OnGet()
    {
        if (!_state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName]))
        {
            return RedirectToPage("/Auth/Login");
        }

        return Page();
    }
}
