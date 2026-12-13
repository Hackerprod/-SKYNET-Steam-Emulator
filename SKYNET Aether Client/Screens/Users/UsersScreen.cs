using System.Net;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Services.Play;
namespace SKYNET.Aether.Client.Screens.Users;

/// <summary>
/// The Users screen, in the markup of the server's Users page (<c>.users-box</c>): everyone on the server except the signed-in user, with
/// avatar, presence dot, name (opens the profile page in the browser) and status. Read-only, as in the launcher: the server page's search,
/// stat tiles, filter pills and friend buttons are not part of it. Every text is rendered from raw data at draw time.
/// </summary>
internal sealed class UsersScreen
{
    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly Action _onPress;                       // the shell's "a pressable was pressed" hook
    private readonly Func<uint, string?> _gameName;         // game name by AppId, from the library

    public UsersScreen(Account account, AvatarImages avatars, Action onPress, Func<uint, string?> gameName)
    {
        _account = account;
        _avatars = avatars;
        _onPress = onPress;
        _gameName = gameName;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>
    /// Writes the state block for a session that is not signed in (checking, not logged in, unavailable) and returns true; writes nothing
    /// and returns false when the user is signed in. Shared with the Admin screen.
    /// </summary>
    internal static bool WriteSessionState(MarkupWriter w, Account account)
    {
        switch (account.Session)
        {
            case SessionKind.SignedIn when account.User is not null:
                return false;
            case SessionKind.Checking:
                w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Loading")) + "</p>");
                break;
            case SessionKind.NotLoggedIn:
                w.WriteLiteral("<div class=\"ui-alert ui-alert--warn\">" + E(Loc.T("Banner.NotSignedIn.Text")) + "</div>");
                break;
            default:
                w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(Loc.T("Banner.Unavailable.Text", account.BaseUrl ?? "")) + "</div>");
                break;
        }
        return true;
    }

    public void Render(MarkupWriter w)
    {
        w.WriteLiteral("<div class=\"users-box\"><div class=\"ui-page-head\"><div><p class=\"ui-kicker\">" + E(Loc.T("Users.Community")) + "</p><h1 class=\"users-title\">"
            + E(Loc.T("Users.Title")) + "</h1><p class=\"users-subtitle\">" + E(Loc.T("Client.Users.Subtitle")) + "</p>");
        var signedIn = _account.IsSignedIn;
        if (signedIn && _account.UsersLoaded)
            w.WriteLiteral("<p class=\"ui-summary-line\">" + E(Loc.N("Users.Count.one", "Users.Count.other", _account.Users.Count)) + "</p>");
        w.WriteLiteral("</div></div>");

        if (UsersScreen.WriteSessionState(w, _account)) { w.WriteLiteral("</div>"); return; }
        if (!_account.UsersLoaded) { w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Loading")) + "</p></div>"); return; }

        if (_account.UsersFailed)
            w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(Loc.T("Client.Users.LoadFailed")) + "</div>");
        w.WriteLiteral("<div class=\"users-grid\">");
        if (_account.Users.Count == 0 && !_account.UsersFailed)
            w.WriteLiteral("<div class=\"ui-panel users-box-3\"><h2 class=\"users-none-title\">" + E(Loc.T("Users.Empty")) + "</h2><p class=\"ui-summary-line\">"
                + E(Loc.T("Client.Users.NoneHint")) + "</p></div>");
        foreach (var user in _account.Users) Card(w, user);
        w.WriteLiteral("</div></div>");
    }

    private void Card(MarkupWriter w, WebUser user)
    {
        var url = _avatars.Url(user.SteamId);
        var presence = PresenceText(user);
        w.WriteLiteral("<article class=\"ui-panel users-article hover-group\"><div class=\"users-box-4\">");
        if (url is not null) w.WriteLiteral("<img class=\"users-img\" src=\"" + E(url) + "\" alt=\"\">");
        w.WriteLiteral("<div class=\"" + (user.Online ? "users-box-5" : "users-box-6") + "\"></div></div><div class=\"users-box-7\">");
        w.WriteLiteral("<a id=\"user-open-" + user.SteamId + "\" class=\"users-link\"");
        w.WriteEventAttribute("onclick", (Action)(() =>
        {
            _onPress();
            if (_account.BaseUrl is { } b) Browser.Open(b + "users/" + user.SteamId);
        }));
        w.WriteLiteral(">" + E(string.IsNullOrWhiteSpace(user.DisplayName) ? Loc.T("User.Player") : user.DisplayName) + "</a><p class=\"shell-user__status\">"
            + E(Loc.T(user.Online ? "Status.Online" : "Status.Offline")) + "</p>");
        if (presence.Length > 0) w.WriteLiteral("<p class=\"users-presence\" title=\"" + E(presence) + "\">" + E(presence) + "</p>");
        w.WriteLiteral("</div></article>");
    }

    /// <summary>In a game: "PLAYING game - detail"; otherwise the rich-presence detail when there is one.</summary>
    private string PresenceText(WebUser user)
    {
        if (user.Level != PresenceLevel.InGame) return user.PresenceDetail ?? "";
        var name = user.AppId != 0 ? _gameName(user.AppId) : null;
        if (string.IsNullOrWhiteSpace(name)) name = user.AppId != 0 ? Loc.T("User.App", user.AppId) : Loc.T("User.InGame");
        var text = Loc.T("User.Playing", name);
        return string.IsNullOrWhiteSpace(user.PresenceDetail) ? text : text + " - " + user.PresenceDetail;
    }
}
