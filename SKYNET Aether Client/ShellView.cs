using System.Net;
using System.Text;
using AetherUI.Runtime;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>
/// The window's root, with the markup and CSS of the server's app shell (header, brand, nav, language menu, user area, mobile menu button and
/// drawer, main/content): the server's stylesheets are linked at build time, so a server CSS edit changes this look. Only screens that exist are
/// in the navigation (Library, shown as DASHBOARD, and Stats); the screen is kept in memory only. Every pressable element and scroll container has
/// a unique id (the engine restores the pressed state across re-renders by id).
/// </summary>
internal sealed class ShellView : UiComponent
{
    // The server's order (_Layout.cshtml); the client's two font files and library.css (game icon box) are the only client-owned CSS.
    private static readonly string[] CssFiles =
    [
        "fonts-ttf.css", @"lib\fontawesome\css\all.min.css", "fa-ttf.css", "base.css", @"components\button.css", @"components\badge.css",
        @"components\feedback.css", @"components\overlay.css", @"components\card.css", @"components\type.css", @"components\form.css",
        @"components\shared.css", "shell.css", @"pages\games.css", @"pages\users.css", @"pages\admin.css", "library.css", "site.css", "state.css",
    ];

    private enum Screen { Library, Users, Stats, Admin }

    private readonly string _css;
    private readonly Account _account;
    private readonly LibraryScreen _library;
    private readonly UsersScreen _users;
    private readonly AdminScreen _admin;
    private Screen _screen = Screen.Library;   // UI thread only
    private bool _langOpen;                    // the language menu body is emitted only while open (the engine does not hide a closed details)
    private bool _navOpen;                     // the mobile drawer

    public ShellView(GameIcons icons, Account account, AvatarImages avatars)
    {
        _account = account;
        var sb = new StringBuilder();
        foreach (var f in CssFiles)
            sb.Append(File.ReadAllText(Path.Combine(Program.BaseDir, "css", f))).Append('\n');
        _css = sb.ToString();

        // The engine installs its UI dispatcher as the synchronization context of the window thread before it creates this view.
        // Posting through it queues the work for the UI thread (never inline) and, once the window is gone, drops it.
        var ui = SynchronizationContext.Current ?? throw new InvalidOperationException("The window thread has no UI synchronization context.");
        Action onPress = () => { _langOpen = false; };
        _library = new LibraryScreen(icons, account, avatars, StateHasChanged, work => ui.Post(_ => work(), null), onPress);
        _users = new UsersScreen(account, avatars, onPress, _library.GameName);
        _admin = new AdminScreen(account, avatars, onPress);
        _library.CheckRequested += account.Refresh;   // the strip's triggers (launcher exit, CHECK) also refresh the presence session
        account.Start(StateHasChanged);
    }

    /// <summary>The Admin entry exists only for an admin session; the screen falls back to the library when the flag goes away.</summary>
    private bool AdminAllowed => _account.IsSignedIn && _account.IsAdmin;

    private Screen Current => _screen == Screen.Admin && !AdminAllowed ? Screen.Library : _screen;

    private static string E(string s) => WebUtility.HtmlEncode(s);

    protected override void BuildRenderTree(MarkupWriter w)
    {
        var signedIn = _account.IsSignedIn;
        var userName = signedIn ? _account.User!.DisplayName : "";
        var current = Current;

        w.WriteLiteral("<style>" + _css + "</style><body class=\"shell-body\"><header class=\"shell-header\"><div class=\"shell-header__start\">");
        Press(w, "a", "nav-brand", "shell-brand", () => Show(Screen.Library));
        w.WriteLiteral("><img class=\"shell-brand__logo\" src=\"" + AssetImages.Scheme + "skynet-logo.png\" alt=\"SKYNET\"><span class=\"shell-brand__name\">SKYNET<span class=\"shell-accent\">EMU</span></span></a>");
        w.WriteLiteral("<nav class=\"shell-nav\">");
        Press(w, "a", "nav-library", "shell-nav__link" + Active(current == Screen.Library), () => Show(Screen.Library));
        w.WriteLiteral(">" + E(Loc.T("Nav.Dashboard")) + "</a>");
        Press(w, "a", "nav-users", "shell-nav__link" + Active(current == Screen.Users), () => Show(Screen.Users));
        w.WriteLiteral(">" + E(Loc.T("Nav.Users")) + "</a>");
        Press(w, "a", "nav-stats", "shell-nav__link" + Active(current == Screen.Stats), () => Show(Screen.Stats));
        w.WriteLiteral(">" + E(Loc.T("Nav.Stats")) + "</a>");
        if (AdminAllowed)
        {
            Press(w, "a", "nav-admin", "shell-nav__link" + Active(current == Screen.Admin), () => Show(Screen.Admin));
            w.WriteLiteral(">" + E(Loc.T("Nav.Admin")) + "</a>");
        }
        w.WriteLiteral("</nav></div><div class=\"shell-header__end\">");

        LanguageMenu(w);
        if (signedIn)
        {
            w.WriteLiteral("<div class=\"shell-user\"><p class=\"shell-user__name\">" + E(userName) + "</p><p class=\"shell-user__status\">" + E(Loc.T("Status.Online")) + "</p></div>");
            Press(w, "a", "shell-signout", "shell-signout", SignOut);
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.SignOut")) + "\" aria-label=\"" + E(Loc.T("Client.SignOut"))
                + "\"><i class=\"fas fa-right-from-bracket shell-icon\"></i></a>");
        }
        else
        {
            Press(w, "a", "shell-login", "shell-login", Login);
            w.WriteLiteral(">" + E(Loc.T("Client.Login")) + "</a>");
        }
        Press(w, "button", "menu-open", "shell-menu-btn", () => _navOpen = true);
        w.WriteLiteral(" aria-label=\"" + E(Loc.T("Client.Menu.Open")) + "\"><i class=\"fas fa-bars shell-icon\"></i></button></div></header>");

        w.WriteLiteral("<main id=\"main-scroll\" class=\"shell-main\"><div class=\"shell-content\">");
        switch (current)
        {
            case Screen.Stats:
                w.WriteLiteral("<div class=\"games-box\"><header class=\"ui-card ui-hero\"><div class=\"games-stack\"><div class=\"games-box-2\"><h1 class=\"ui-hero-title\">"
                    + E(Loc.T("Stats.Title")) + "</h1><p class=\"ui-note games-subtitle\">" + E(Loc.T("Stats.Text")) + "</p></div></div></header></div>");
                break;
            case Screen.Users: _users.Render(w); break;
            case Screen.Admin: _admin.Render(w); break;
            default: _library.Render(w); break;
        }
        w.WriteLiteral("</div></main>");

        Drawer(w, signedIn, userName);
        w.WriteLiteral("</body>");
    }

    private static string Active(bool on) => on ? " is-active" : "";

    /// <summary>
    /// Opens a pressable element: writes "&lt;tag id class onclick" and leaves the tag open for the caller. The press closes the language menu
    /// (and the drawer unless it is the opener), then runs the action and asks for a re-render.
    /// </summary>
    private void Press(MarkupWriter w, string tag, string id, string cls, Action action, bool keepDrawer = false)
    {
        w.WriteLiteral("<" + tag + " id=\"" + id + "\" class=\"" + cls + "\"");
        w.WriteEventAttribute("onclick", (Action)(() =>
        {
            _langOpen = false;
            if (!keepDrawer && id != "menu-open") _navOpen = false;
            action();
            StateHasChanged();
        }));
    }

    private void Show(Screen screen)
    {
        _screen = screen;
        _account.ShowUsers(screen == Screen.Users);
        if (screen == Screen.Admin) _account.LoadAdmin();
    }

    private void SignOut()
    {
        if (_screen == Screen.Admin) _screen = Screen.Library;
        _account.SignOut(_library.FallbackUrl("logout"));
    }

    /// <summary>Opens the server's login page in the default browser and refreshes the session; the presence loop notices the login.</summary>
    private void Login() => _account.Login(_library.FallbackUrl("login"));

    /// <summary>Language, as the server's _LangMenu: details.sn-lang.shell-lang > summary + the menu div (emitted only while open, see _langOpen).</summary>
    private void LanguageMenu(MarkupWriter w)
    {
        w.WriteLiteral("<details class=\"sn-lang shell-lang\"" + (_langOpen ? " open" : "") + "><summary id=\"lang-summary\" class=\"sn-lang-btn\" title=\"" + E(Loc.T("Client.Lang.Change"))
            + "\" aria-label=\"" + E(Loc.T("Client.Lang.Change")) + "\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _langOpen = !_langOpen; StateHasChanged(); }));
        w.WriteLiteral("><i class=\"fas fa-globe\" aria-hidden=\"true\"></i><span>" + E(Loc.NativeName(Loc.Language)) + "</span><i class=\"fas fa-chevron-down sn-lang-chev\" aria-hidden=\"true\"></i></summary>");
        if (_langOpen)
        {
            w.WriteLiteral("<div id=\"lang-menu\" class=\"sn-lang-menu\">");
            foreach (var code in Loc.Languages)
            {
                Press(w, "a", "lang-opt-" + LibraryScreen.Id(code), "sn-lang-opt", () => Loc.SetLanguage(code));
                w.WriteLiteral(" lang=\"" + E(code) + "\"" + (code == Loc.Language ? " aria-current=\"true\"" : "") + ">" + E(Loc.NativeName(code)) + "</a>");
            }
            w.WriteLiteral("</div>");
        }
        w.WriteLiteral("</details>");
    }

    /// <summary>The mobile drawer, as the server's: shown by the menu button below 768 px (the server CSS hides it above).</summary>
    private void Drawer(MarkupWriter w, bool signedIn, string userName)
    {
        w.WriteLiteral("<div id=\"drawer\" class=\"shell-drawer" + (_navOpen ? "" : " is-hidden") + "\">");
        Press(w, "div", "drawer-backdrop", "ui-modal__backdrop", () => { });
        w.WriteLiteral("></div><div class=\"shell-drawer__panel" + (_navOpen ? " is-open" : "") + "\"><div class=\"shell-drawer__head\">"
            + "<span class=\"shell-brand__name\">SKYNET<span class=\"shell-accent\">EMU</span></span>");
        Press(w, "button", "drawer-close", "shell-drawer__close", () => { });
        w.WriteLiteral(" aria-label=\"" + E(Loc.T("Client.Menu.Close")) + "\"><i class=\"fas fa-times shell-icon\"></i></button></div><nav id=\"drawer-nav\" class=\"shell-drawer__nav\">");
        var current = Current;
        Press(w, "a", "drawer-library", "shell-drawer__link" + Active(current == Screen.Library), () => Show(Screen.Library));
        w.WriteLiteral(">" + E(Loc.T("Nav.Dashboard")) + "</a>");
        Press(w, "a", "drawer-users", "shell-drawer__link" + Active(current == Screen.Users), () => Show(Screen.Users));
        w.WriteLiteral(">" + E(Loc.T("Nav.Users")) + "</a>");
        Press(w, "a", "drawer-stats", "shell-drawer__link" + Active(current == Screen.Stats), () => Show(Screen.Stats));
        w.WriteLiteral(">" + E(Loc.T("Nav.Stats")) + "</a>");
        if (AdminAllowed)
        {
            Press(w, "a", "drawer-admin", "shell-drawer__link" + Active(current == Screen.Admin), () => Show(Screen.Admin));
            w.WriteLiteral(">" + E(Loc.T("Nav.Admin")) + "</a>");
        }
        w.WriteLiteral("</nav><div class=\"shell-drawer__foot\"><div class=\"shell-drawer__lang\"><p class=\"shell-drawer__lang-label\">"
            + "<i class=\"fas fa-globe shell-icon-gap\" aria-hidden=\"true\"></i>" + E(Loc.T("Client.Lang.Label")) + "</p><div class=\"sn-lang-grid\">");
        foreach (var code in Loc.Languages)
        {
            Press(w, "a", "drawer-lang-" + LibraryScreen.Id(code), "sn-lang-opt sn-lang-opt-box", () => Loc.SetLanguage(code), keepDrawer: true);
            w.WriteLiteral(" lang=\"" + E(code) + "\"" + (code == Loc.Language ? " aria-current=\"true\"" : "") + ">" + E(Loc.NativeName(code)) + "</a>");
        }
        w.WriteLiteral("</div></div>");
        if (signedIn)
        {
            w.WriteLiteral("<div class=\"shell-drawer__user\"><div class=\"shell-drawer__who\"><p class=\"shell-drawer__name\">" + E(userName) + "</p><p class=\"shell-user__status\">"
                + E(Loc.T("Status.Online")) + "</p></div>");
            Press(w, "a", "drawer-signout", "ui-icon-btn ui-icon-frame", SignOut);
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.SignOut")) + "\" aria-label=\"" + E(Loc.T("Client.SignOut"))
                + "\"><i class=\"fas fa-right-from-bracket shell-icon\"></i></a></div>");
        }
        else
        {
            Press(w, "a", "drawer-login", "shell-login--drawer", Login);
            w.WriteLiteral(">" + E(Loc.T("Client.Login")) + "</a>");
        }
        w.WriteLiteral("</div></div></div>");
    }
}
