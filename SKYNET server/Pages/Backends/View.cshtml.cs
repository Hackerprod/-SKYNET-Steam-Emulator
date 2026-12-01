using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Services;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Pages.Backends;

public class ViewModel : PageModel
{
    private readonly SteamApiStateService _state;
    private readonly BackendCatalog _catalog;

    public ViewModel(SteamApiStateService state, BackendCatalog catalog)
    {
        _state = state;
        _catalog = catalog;
    }

    public string ModuleId { get; private set; } = string.Empty;

    public string ModuleName { get; private set; } = string.Empty;

    public IActionResult OnGet(string id)
    {
        if (!_state.IsWebAdmin(Request.Cookies[SteamApiStateService.WebSessionCookieName]))
        {
            return RedirectToPage("/Auth/Login");
        }

        var definition = _catalog.Find(id);
        if (definition == null)
        {
            return NotFound();
        }

        ModuleId = definition.Id;
        ModuleName = definition.Name;
        return Page();
    }
}
