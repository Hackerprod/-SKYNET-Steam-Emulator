using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SKYNET_server.Models;
using SKYNET_server.Services;
using SKYNET_server.Services.Localization;

namespace SKYNET_server.Pages.Users;

public class IndexModel : StatusPageModel
{
    private readonly SteamApiStateService _state;

    public ApiUser CurrentUser { get; private set; } = new();
    public IReadOnlyList<ApiUser> Users { get; private set; } = Array.Empty<ApiUser>();

    [BindProperty]
    public ulong TargetSteamId { get; set; }

    // Name, SteamID or AccountID typed in the "send a request" field (for people not listed or not found by the search).
    [BindProperty]
    public string FriendIdentifier { get; set; } = string.Empty;

    // all | friends | requests: which cards the page opens with (the pills switch it without a reload).
    [BindProperty(SupportsGet = true, Name = "filter")]
    public string Filter { get; set; } = "all";

    public IndexModel(SteamApiStateService state)
    {
        _state = state;
    }

    public IActionResult OnGet()
    {
        ViewData["Title"] = UiText.T("Layout.Nav.Users");
        Filter = Filter is "friends" or "requests" ? Filter : "all";
        return LoadPage();
    }

    // Free-form request (name, SteamID or AccountID); the cards' own buttons use Request below.
    public IActionResult OnPostAdd()
    {
        var sent = _state.AddFriend(GetToken(), FriendIdentifier);
        var message = sent ? UiText.T("Msg.Friends.Sent") : UiText.T("Msg.Friends.SendFailed");
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
            return new JsonResult(new { success = sent, message });
        SetStatus(message, sent);
        return RedirectToPage();
    }

    public IActionResult OnPostRequest() => Act("request");

    public IActionResult OnPostAccept() => Act("accept");

    // Cancel (own pending), decline (incoming pending) and remove (friend) all end here; the server decides which it was.
    public IActionResult OnPostRemove() => Act("remove");

    // Read-only: the viewer's relationship to every user, so the cards follow changes made in game or by the other user.
    public IActionResult OnGetState()
    {
        Response.Headers["Cache-Control"] = "no-store";
        var relationships = _state.GetWebRelationships(GetToken());
        if (relationships == null)
        {
            return new JsonResult(new { success = false, message = UiText.T("Svc.Friends.SessionExpired") }) { StatusCode = 401 };
        }

        return new JsonResult(new { success = true, relationships });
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
        Users = _state.GetWebUsersWithRelationships(token)
            .Where(candidate => candidate.SteamId != user.SteamId)
            .ToList();
        return Page();
    }

    private string GetToken() => Request.Cookies[SteamApiStateService.WebSessionCookieName] ?? string.Empty;

    private IActionResult Act(string action)
    {
        var result = _state.WebFriendAction(GetToken(), TargetSteamId, action);
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            // relationship = what the viewer really has now; the page renders its buttons from it.
            return new JsonResult(new { success = result.Success, message = UiText.Message(result.Message), relationship = result.Relationship })
            {
                StatusCode = result.Status
            };
        }

        SetStatus(result.Success ? UiText.Message(result.Message) : UiText.T("Msg.Friends.ActionFailed", UiText.Message(result.Message)), result.Success);
        return RedirectToPage();
    }
}
