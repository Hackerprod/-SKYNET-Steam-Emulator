using System.Net;
using System.Text;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Screens.Users;
namespace SKYNET.Aether.Client.Screens.Admin;

/// <summary>
/// The Admin screen, in the markup of the server's Admin page (<c>.adm-box</c>), read-only like the launcher's: server tiles, the users,
/// lobbies and game servers of the overview and the network settings as values. Creating, renaming, passwords, roles and saving are the
/// server's web panel (OPEN WEB PANEL). Every text is rendered from the raw overview at draw time.
/// </summary>
internal sealed class AdminScreen
{
    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly CapturePanel _capture;
    private readonly Action _onPress;   // the shell's "a pressable was pressed" hook

    public AdminScreen(Account account, AvatarImages avatars, CapturePanel capture, Action onPress)
    {
        _account = account;
        _avatars = avatars;
        _capture = capture;
        _onPress = onPress;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    public void Render(MarkupWriter w)
    {
        w.WriteLiteral("<div class=\"adm-box\">");
        if (UsersScreen.WriteSessionState(w, _account)) { w.WriteLiteral("</div>"); return; }
        if (!_account.AdminLoaded)
        {
            w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Loading")) + "</p>");
            _capture.Render(w, _onPress);   // the capture settings are the launcher's own, they do not wait for the server
            w.WriteLiteral("</div>");
            return;
        }

        var o = _account.Admin;
        w.WriteLiteral("<section class=\"ui-card ui-hero adm-section\"><p class=\"ui-kicker\">" + E(Loc.T("Nav.Admin")) + "</p><div class=\"ui-section-head\"><div><h1 class=\"adm-title\">"
            + E(Loc.T("Client.Admin.Title")) + "</h1><p class=\"ui-note adm-subtitle\">" + E(Loc.T("Client.Admin.Subtitle")) + "</p>");
        if (o is not null)
            w.WriteLiteral("<p class=\"ui-hint ui-hint--below\">" + E(Loc.T("Admin.Started", o.ServerStartTime.ToLocalTime().ToString("g"))) + "</p>");
        w.WriteLiteral("</div></div><div class=\"ui-action-row\">");
        Button(w, "admin-refresh", Loc.T("Admin.Refresh"), () => _account.LoadAdmin());
        Button(w, "admin-open-panel", Loc.T("Admin.OpenPanel"), () => { if (_account.BaseUrl is { } b) Browser.Open(b + "admin"); });
        w.WriteLiteral("</div>");

        if (o is null)
        {
            w.WriteLiteral("</section><div class=\"ui-alert ui-alert--danger\">" + E(Loc.T("Admin.Empty")) + "</div>");
            _capture.Render(w, _onPress);
            w.WriteLiteral("</div>");
            return;
        }

        w.WriteLiteral("<div class=\"adm-grid\">");
        Tile(w, o.Users.Count.ToString(), Loc.T("Users.Title"));
        Tile(w, o.Lobbies.Count.ToString(), Loc.T("Client.Admin.Tile.Lobbies"));
        Tile(w, o.GameServers.Count.ToString(), Loc.T("Client.Admin.Tile.Servers"));
        Tile(w, Uptime(o), Loc.T("Client.Admin.Tile.Uptime"));
        w.WriteLiteral("</div></section>");

        UsersCard(w, o);
        LobbiesCard(w, o);
        ServersCard(w, o);
        NetworkCard(w, o);
        _capture.Render(w, _onPress);
        w.WriteLiteral("</div>");
    }

    private void Button(MarkupWriter w, string id, string label, Action action)
    {
        w.WriteLiteral("<button id=\"" + id + "\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); action(); }));
        w.WriteLiteral(">" + E(label) + "</button>");
    }

    private static void Tile(MarkupWriter w, string value, string label) =>
        w.WriteLiteral("<div class=\"ui-well adm-box-2\"><p class=\"adm-text\">" + E(value) + "</p><p class=\"ui-meta\">" + E(label) + "</p></div>");

    private static string Uptime(AdminOverview o)
    {
        var up = DateTime.UtcNow - o.ServerStartTime;
        if (up.TotalDays >= 1) return Loc.T("Admin.UptimeDays", (int)up.TotalDays, up.Hours, up.Minutes);
        if (up.TotalHours >= 1) return Loc.T("Admin.UptimeHours", (int)up.TotalHours, up.Minutes);
        return Loc.T("Client.Admin.UptimeMinutes", up.Minutes, up.Seconds);
    }

    /// <summary>Card header (title and optional hint) and the opening of a table in its scroll container.</summary>
    private static void CardOpen(MarkupWriter w, string title, string? hint) =>
        w.WriteLiteral("<section><div class=\"ui-card\"><div class=\"ui-card__header adm-row\"><div class=\"adm-box-3\"><h2 class=\"ui-title\">" + E(title) + "</h2>"
            + (hint is null ? "" : "<p class=\"ui-hint ui-hint--below\">" + E(hint) + "</p>") + "</div></div>");

    /// <summary><paramref name="userCols"/>: indices in <paramref name="others"/> that the server marks adm-user (its Users table: AccountID, Role).</summary>
    private static void TableOpen(MarkupWriter w, string scrollId, string first, string[] others, params int[] userCols)
    {
        var sb = new StringBuilder("<div id=\"" + scrollId + "\" class=\"adm-box-4\"><table class=\"adm-table\"><thead class=\"adm-box-5\"><tr><th class=\"adm-user\">" + E(first) + "</th>");
        for (var i = 0; i < others.Length; i++)
            sb.Append(Array.IndexOf(userCols, i) >= 0 ? "<th class=\"adm-user\">" : "<th class=\"adm-cell\">").Append(E(others[i])).Append("</th>");
        w.WriteLiteral(sb.Append("</tr></thead><tbody class=\"adm-box-6\">").ToString());
    }

    private static void TableClose(MarkupWriter w) => w.WriteLiteral("</tbody></table></div></div></section>");

    private static void Cell(MarkupWriter w, string text) => w.WriteLiteral("<td class=\"adm-cell-3\">" + E(text) + "</td>");

    private void UsersCard(MarkupWriter w, AdminOverview o)
    {
        var count = Loc.N("Users.Count.one", "Users.Count.other", o.Users.Count);
        CardOpen(w, Loc.T("Users.Title"), Loc.T("Client.Admin.UsersSubtitle") + " - " + count);
        if (o.Users.Count == 0) { w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Admin.None")) + "</p></div></section>"); return; }
        TableOpen(w, "admin-users-scroll", Loc.T("Client.Admin.Col.User"),
            new[] { "SteamID", "AccountID", Loc.T("Client.Admin.Col.Role"), Loc.T("Client.Admin.Col.State") }, 1, 2);
        foreach (var u in o.Users)
        {
            var name = string.IsNullOrWhiteSpace(u.PersonaName) ? "#" + u.SteamId : u.PersonaName;
            var isAdmin = o.Accounts.FirstOrDefault(a => a.SteamId == u.SteamId)?.IsAdmin == true;
            var state = string.Equals(u.GameState, "offline", StringComparison.OrdinalIgnoreCase) ? Loc.T("Admin.UserOffline") : u.GameState;
            var avatar = _avatars.Url(u.SteamId);
            w.WriteLiteral("<tr class=\"adm-row-2\"><td class=\"adm-cell-2\"><div class=\"adm-row-3\">");
            if (avatar is not null) w.WriteLiteral("<img class=\"adm-img\" src=\"" + E(avatar) + "\" alt=\"\">");
            w.WriteLiteral("<div class=\"adm-box-3\"><span class=\"adm-label\">" + E(name) + "</span><span class=\"adm-label-2\">" + u.SteamId + "</span><span class=\"adm-label-3\">AccountID "
                + u.AccountId + "</span></div></div></td><td class=\"adm-cell-3\">" + u.SteamId + "</td><td class=\"adm-cell-4\">" + u.AccountId + "</td><td class=\"adm-cell-5\">"
                + (isAdmin ? "<span class=\"ui-badge adm-role-admin\">" + E(Loc.T("Client.Admin.RoleAdmin")) + "</span>"
                           : "<span class=\"ui-badge ui-badge--muted\">" + E(Loc.T("Client.Admin.Col.User")) + "</span>") + "</td>");
            Cell(w, state);
            w.WriteLiteral("</tr>");
        }
        TableClose(w);
    }

    private static void LobbiesCard(MarkupWriter w, AdminOverview o)
    {
        CardOpen(w, Loc.N("Admin.Lobbies.one", "Admin.Lobbies.other", o.Lobbies.Count), null);
        if (o.Lobbies.Count == 0) { w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Admin.None")) + "</p></div></section>"); return; }
        TableOpen(w, "admin-lobbies-scroll", Loc.T("Client.Admin.Col.Lobby"),
            new[] { Loc.T("Client.Admin.Col.Members"), Loc.T("Client.Admin.Col.Owner"), "AppID" });
        foreach (var l in o.Lobbies)
        {
            w.WriteLiteral("<tr class=\"adm-row-2\"><td class=\"adm-cell-2\"><div class=\"adm-box-3\"><span class=\"adm-label\">" + E(Loc.T("Admin.Lobby.Title", l.SteamId))
                + "</span><span class=\"adm-label-3\">" + E(Loc.N("Admin.Lobby.Sub.one", "Admin.Lobby.Sub.other", l.Members.Count, l.OwnerSteamId, l.AppId)) + "</span></div></td>");
            Cell(w, l.Members.Count.ToString());
            Cell(w, l.OwnerSteamId.ToString());
            Cell(w, l.AppId.ToString());
            w.WriteLiteral("</tr>");
        }
        TableClose(w);
    }

    private static void ServersCard(MarkupWriter w, AdminOverview o)
    {
        CardOpen(w, Loc.N("Admin.Servers.one", "Admin.Servers.other", o.GameServers.Count), null);
        if (o.GameServers.Count == 0) { w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Admin.None")) + "</p></div></section>"); return; }
        TableOpen(w, "admin-servers-scroll", Loc.T("Client.Admin.Col.Name"),
            new[] { Loc.T("Client.Admin.Col.Type"), Loc.T("Client.Admin.Col.Map"), Loc.T("Client.Admin.Col.Port"), "AppID" });
        foreach (var g in o.GameServers)
        {
            var type = Loc.T(g.Dedicated ? "Admin.Dedicated" : "Admin.Listen");
            var map = string.IsNullOrWhiteSpace(g.MapName) ? "?" : g.MapName;
            w.WriteLiteral("<tr class=\"adm-row-2\"><td class=\"adm-cell-2\"><div class=\"adm-box-3\"><span class=\"adm-label\">"
                + E(string.IsNullOrWhiteSpace(g.ServerName) ? Loc.T("Admin.Server.Title", g.SteamId) : g.ServerName) + "</span><span class=\"adm-label-3\">"
                + E(Loc.T("Admin.Server.Sub", type, map, g.Port, g.AppId)) + "</span></div></td>");
            Cell(w, type);
            Cell(w, map);
            Cell(w, g.Port.ToString());
            Cell(w, g.AppId.ToString());
            w.WriteLiteral("</tr>");
        }
        TableClose(w);
    }

    /// <summary>The network settings as values (they are edited in the web panel): disabled inputs and a checked box, as the server page draws them.</summary>
    private static void NetworkCard(MarkupWriter w, AdminOverview o)
    {
        var s = o.GameServerSettings;
        var advertised = string.IsNullOrWhiteSpace(s.AdvertisedServerIp) ? Loc.T("Admin.NotSet") : s.AdvertisedServerIp;
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-card__header\"><h2 class=\"ui-title\">" + E(Loc.T("Admin.Network")) + "</h2><p class=\"ui-hint ui-hint--below\">"
            + E(Loc.T("Client.Admin.Net.Intro")) + "</p></div><div class=\"adm-form\"><div class=\"adm-grid-2\"><div>"
            + "<label class=\"ui-eyebrow ui-eyebrow--block\">" + E(Loc.T("Client.Admin.Net.Advertised")) + " <span class=\"adm-advertised-hint\">" + E(Loc.T("Client.Admin.Net.AdvertisedHint"))
            + "</span></label><input class=\"ui-input ui-input--md adm-field\" value=\"" + E(advertised) + "\" disabled>");
        if (o.HostAddresses.Count > 0)
        {
            w.WriteLiteral("<div class=\"adm-row-5\">");
            foreach (var addr in o.HostAddresses) w.WriteLiteral("<span class=\"adm-btn-4\">" + E(addr) + "</span>");
            w.WriteLiteral("</div>");
        }
        w.WriteLiteral("</div><div><label class=\"ui-eyebrow ui-eyebrow--block\">" + E(Loc.T("Client.Admin.Net.Bind")) + " <span class=\"adm-advertised-hint\">" + E(Loc.T("Client.Admin.Net.BindHint"))
            + "</span></label><input class=\"ui-input ui-input--md adm-field\" value=\"" + E(s.DedicatedBindIp) + "\" disabled><label class=\"ui-eyebrow ui-eyebrow--block adm-port-start\">"
            + E(Loc.T("Client.Admin.Net.PortStart")) + "</label><input class=\"ui-input ui-input--md adm-field\" value=\"" + s.DedicatedPortStart + "\" disabled></div></div>"
            + "<div class=\"adm-row-6\"><label class=\"adm-label-4\"><input type=\"checkbox\" class=\"adm-field-2\"" + (s.DedicatedEnabled ? " checked" : "") + " disabled><span>"
            + E(Loc.T("Client.Admin.Net.Dedicated")) + "</span></label></div></div></section>");
    }
}
