using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;

namespace SKYNET_server.Pages;

public class IndexModel : StatusPageModel
{
    private readonly SteamApiStateService _state;

    public SteamUiSnapshot Snapshot { get; private set; } = new();
    public ApiUser CurrentUser { get; private set; } = new();
    public IReadOnlyList<ApiFriendRequestView> IncomingFriendRequests { get; private set; } = Array.Empty<ApiFriendRequestView>();
    public IReadOnlyList<ApiFriendRequestView> OutgoingFriendRequests { get; private set; } = Array.Empty<ApiFriendRequestView>();

    [BindProperty]
    public string PersonaName { get; set; } = string.Empty;

    [BindProperty]
    public IFormFile? AvatarFile { get; set; }

    [BindProperty]
    public string StatName { get; set; } = string.Empty;

    [BindProperty]
    public uint StatValue { get; set; }

    [BindProperty]
    public string RequestId { get; set; } = string.Empty;

    [BindProperty]
    public ulong FriendSteamId { get; set; }

    public IndexModel(SteamApiStateService state)
    {
        _state = state;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = UiText.T("Layout.Nav.Dashboard");
        return LoadPage();
    }

    public IActionResult OnPostPersona()
    {
        var token = GetToken();
        var user = _state.UpdatePersona(token, PersonaName);
        return AjaxResult(user != null, user != null ? UiText.T("Msg.Home.NameUpdated") : UiText.T("Msg.Home.NameFailed"));
    }

    public IActionResult OnPostAvatar()
    {
        var token = GetToken();
        if (AvatarFile == null || AvatarFile.Length == 0)
            return AjaxResult(false, UiText.T("Msg.Home.SelectImage"));

        if (AvatarFile.Length > AvatarImage.MaxSourceBytes)
            return AjaxResult(false, UiText.T("Msg.Home.ImageTooLarge"));

        using var stream = new MemoryStream();
        AvatarFile.CopyTo(stream);
        var updated = _state.PutSelfAvatar(token, new ApiAvatarUpdate
        {
            ContentBase64 = Convert.ToBase64String(stream.ToArray())
        });
        return AjaxResult(updated, updated ? UiText.T("Msg.Home.AvatarUpdated") : UiText.T("Msg.Home.AvatarFailed"));
    }

    public IActionResult OnPostStat()
    {
        var token = GetToken();
        var current = _state.GetStats(token, 0, true);
        if (current == null || string.IsNullOrWhiteSpace(StatName))
            return AjaxResult(false, UiText.T("Msg.Home.StatFailed"));

        var stats = current.Stats.Where(s => !s.Name.Equals(StatName.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        stats.Add(new ApiStat { Name = StatName.Trim(), Data = StatValue });
        _state.StoreStats(token, new ApiStoreStatsRequest
        {
            SteamId = current.SteamId,
            Stats = stats,
            Achievements = current.Achievements
        });
        return AjaxResult(true, UiText.T("Msg.Home.StatUpdated"));
    }

    public IActionResult OnPostAcceptFriend()
    {
        return AjaxResult(
            _state.AcceptFriendRequest(GetToken(), RequestId),
            UiText.T("Msg.Home.RequestAccepted"));
    }

    public IActionResult OnPostDeclineFriend()
    {
        return AjaxResult(
            _state.DeclineFriendRequest(GetToken(), RequestId),
            UiText.T("Msg.Home.RequestDeclined"));
    }

    public IActionResult OnPostCancelFriend()
    {
        return AjaxResult(
            _state.CancelFriendRequest(GetToken(), RequestId),
            UiText.T("Msg.Home.RequestCancelled"));
    }

    public IActionResult OnPostRemoveFriend()
    {
        return AjaxResult(
            _state.RemoveFriend(GetToken(), FriendSteamId),
            UiText.T("Msg.Home.FriendRemoved"));
    }

    private IActionResult LoadPage()
    {
        var token = GetToken();
        var user = _state.GetWebUser(token);
        if (user == null)
        {
            return RedirectToPage("/Auth/Login");
        }

        CurrentUser = user;
        PersonaName = user.PersonaName;
        Snapshot = _state.GetWebSnapshot(token);
        IncomingFriendRequests = _state.GetIncomingFriendRequests(token);
        OutgoingFriendRequests = _state.GetOutgoingFriendRequests(token);
        return Page();
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult AjaxResult(bool success, string message)
    {
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            return new JsonResult(new { success, message });
        SetStatus(message, success);
        return RedirectToPage();
    }
}
