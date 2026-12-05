using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;

namespace SKYNET_server.Pages.Achievements;

public class IndexModel : PageModel
{
    private readonly SteamApiStateService _state;

    public IReadOnlyList<SteamAchievement> Achievements { get; private set; } = Array.Empty<SteamAchievement>();
    public ApiStatsEnvelope Stats { get; private set; } = new();

    public IndexModel(SteamApiStateService state)
    {
        _state = state;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = UiText.T("Layout.Nav.Stats");
        var token = Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;
        var user = _state.GetWebUser(token);
        if (user == null)
        {
            return RedirectToPage("/Auth/Login");
        }

        Stats = _state.GetStats(token, 0, true) ?? new ApiStatsEnvelope { SteamId = user.SteamId };
        Achievements = _state.GetWebSnapshot(token).Achievements;
        return Page();
    }
}
