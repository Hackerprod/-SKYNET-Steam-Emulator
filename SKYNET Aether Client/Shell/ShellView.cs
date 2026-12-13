using System.Diagnostics;
using System.Net;
using System.Text;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Dialogs.GameSettings;
using SKYNET.Aether.Client.Dialogs.Options;
using SKYNET.Aether.Client.Screens.Admin;
using SKYNET.Aether.Client.Screens.Auth;
using SKYNET.Aether.Client.Screens.Library;
using SKYNET.Aether.Client.Screens.Profile;
using SKYNET.Aether.Client.Screens.Users;
using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Services.Inject;
using SKYNET.Aether.Client.Services.Updates;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Services.Play;
namespace SKYNET.Aether.Client.Shell;

/// <summary>
/// The window's root, with the markup and CSS of the server's app shell (header, brand, nav, language menu, user area, mobile menu button and
/// drawer, main/content): the server's stylesheets are linked at build time, so a server CSS edit changes this look. Only screens that exist are
/// in the navigation (Home, shown as DASHBOARD/INICIO, Library, Users, Stats and Admin). Game settings and Options are modals on <see cref="ModalController"/>,
/// opened over whichever screen is current (the gear, the drawer link, the strip's SERVER OPTIONS and the LOGIN press while the server is
/// unavailable open Options; a library card or ADD GAME opens game settings); the confirm/info dialogs (<see cref="Modals"/>) keep their own
/// queue and overlay (z-index 110, above the two modals' 100) and are unaffected by this. Every pressable element and scroll container has
/// a unique id (the engine restores the pressed state across re-renders by id).
/// </summary>
internal sealed class ShellView : UiComponent
{
    // The server's order (_Layout.cshtml); the client's two font files and library.css (game icon box) are the only client-owned CSS.
    private static readonly string[] CssFiles =
    [
        "fonts-ttf.css", @"lib\fontawesome\css\all.min.css", "fa-ttf.css", "base.css", @"components\button.css", @"components\badge.css",
        @"components\feedback.css", @"components\overlay.css", @"components\card.css", @"components\type.css", @"components\form.css",
        @"components\shared.css", @"components\file-explorer.css", "shell.css", @"pages\games.css", @"pages\users.css", @"pages\admin.css",
        @"pages\dashboard.css", @"pages\auth.css", "library.css", "site.css", "state.css",
    ];

    private enum Screen { Home, Library, Users, Stats, Admin, Login }

    private readonly string _css;
    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly ConfigWriter _writer;
    private readonly Modals _modals;
    private readonly GameUpdates _updates;
    private readonly GameScreen _detail;
    private readonly ModalController _gameModal = new();      // game settings (CHECK/UPDATE, SKYNET block, LAUNCH NOW, CANCEL, SAVE), z=100 default
    private readonly ModalController _optionsModal = new();   // Options (URL/DETECT, discovery, tray, RESET CLIENT), z=100 default
    private readonly ModalController _nameModal = new();      // the signed-in user's own display-name edit (pencil button), z=100 default; the avatar has no modal, see AvatarEditor
    // The client's own file explorer (ADD GAME, CHANGE, the avatar pick), z=100 default like the other three. MUST stay the LAST
    // ModalController.Render call in BuildRenderTree: every ModalController instance emits the SAME ".aether-modal-overlay" selector
    // at the SAME cascade-resolved z-index (ModalController.WriteStyles bakes _zIndex into that one shared class, not a per-instance
    // one), so two simultaneously-open overlays can only be ordered by DOM/render order, never by a different zIndex: argument here -
    // that would either do nothing or silently promote every other open overlay's resolved z-index too. Reachable for real: pressing
    // CHANGE while _gameModal is already open (GameForm.ChangeExeAsync, called from GameScreen's CHANGE button, rendered inside
    // _gameModal's own content) opens this modal on top of it.
    private readonly ModalController _fileExplorerModal = new();
    private string _gameId = "";               // the game the settings modal shows
    private readonly LibraryScreen _library;
    private readonly UsersScreen _users;
    private readonly AdminScreen _admin;
    private readonly AuthScreen _auth;
    private readonly ProfileNameModal _nameEditor;
    private readonly AvatarEditor _avatarEditor;
    private readonly FileExplorerPicker _filePicker;   // the concrete type, not just the IFilePicker PickGate holds: ShellView needs ClosedExternally, outside that interface
    private readonly CapturePanel _capture;
    private readonly OptionsScreen _options;
    private Screen _screen = Screen.Home;      // UI thread only
    private bool _langOpen;                    // the language menu body is emitted only while open (the engine does not hide a closed details)
    private bool _navOpen;                     // the mobile drawer
    private bool _protectedWasVisible;

    /// <param name="stopWatcher">Cancelled by <see cref="Program"/> after the window closed: ends the config.json poll.</param>
    /// <param name="lifecycle">Tray, close-to-tray and exit; started at the end of this constructor.</param>
    public ShellView(GameIcons icons, Account account, AvatarImages avatars, ConfigWriter writer, ShellLifecycle lifecycle, CancellationToken stopWatcher)
    {
        _account = account;
        _avatars = avatars;
        _writer = writer;
        var sb = new StringBuilder();
        foreach (var f in CssFiles)
            sb.Append(File.ReadAllText(Path.Combine(Program.BaseDir, "css", f))).Append('\n');
        _css = sb.ToString();

        // The engine installs its UI dispatcher as the synchronization context of the window thread before it creates this view.
        // Posting through it queues the work for the UI thread (never inline) and, once the window is gone, drops it.
        var ui = SynchronizationContext.Current ?? throw new InvalidOperationException("The window thread has no UI synchronization context.");
        Action onPress = () => { _langOpen = false; };
        var watcher = new ConfigWatcher();
        Action<Action> post = work => ui.Post(_ => work(), null);
        _gameModal.Changed += StateHasChanged;
        _optionsModal.Changed += StateHasChanged;
        _nameModal.Changed += StateHasChanged;
        _fileExplorerModal.Changed += StateHasChanged;
        _modals = new Modals(StateHasChanged);
        _updates = new GameUpdates(UpdateEnvReal.Create(account), post, StateHasChanged, id => _modals.AskAsync(id, Modals.CloseSteam), _modals.CancelOwner);
        // The PLAY flow and the capture card: the seams are bound here, to the real trust store, the real shell start, the launcher process runner and the account's server client.
        var legacyRunner = new ProcessRunner();
        // plan-A17 S3, default off: SKYNET_NATIVE_INJECT=1 makes PLAY drive GameInjector in-process instead of the
        // legacy launcher's --launch CLI (x64 only; unsupported combinations -- diagnose on, admin capture on, x86,
        // native files not shipped -- fall back to legacyRunner transparently, see NativeLauncherRunner.cs). The
        // capture card (CaptureTracker, --capture-real/S6) is deliberately left on legacyRunner regardless of the
        // flag: this slice does not touch that path.
        ILauncherRunner runner = Environment.GetEnvironmentVariable("SKYNET_NATIVE_INJECT") == "1"
            ? new NativeOrLegacyRunner(legacyRunner, id => _library!.GameById(id), () => ConfigReader.ReadApp().Config ?? new AppConfig(), () => account.User)
            : legacyRunner;
        var playServer = new PlayServer(account.Server);
        var relayCa = new RelayCaStore();
        var bridge = new LaunchBridge(runner);
        var tracker = new CaptureTracker(legacyRunner, playServer, post, () => { StateHasChanged(); _capture!.EnsureLoop(); }, LaunchBridge.RunDir, preflightMs: 15000, pollMs: 100);
        _capture = new CapturePanel(account, playServer, relayCa, _modals, writer, tracker, ownWrite => _library!.Reload(ownWrite), StateHasChanged, ConfigWriter.LauncherRunning,
            () => Environment.TickCount64, ms => Task.Delay(ms));
        var flow = new PlayFlow(_updates, _modals, account, relayCa, new SteamShellStart(), playServer, bridge, tracker, writer, id => _library!.GameById(id), PlayFlow.ReadFreshConfig,
            (text, isError) => _library!.SetFlowStatus(text, isError), StateHasChanged);
        _library = new LibraryScreen(icons, account, avatars, writer, watcher, _updates, _modals, bridge, flow, _capture, OpenDetail, OpenOptions, StateHasChanged, post, onPress, ExplorerFolder.Open,
            () => _avatarEditor.PickAndUploadAsync(), OpenNameModal);
        // Options: the real seams are bound here (the discovery broadcast, the delete of the client's folders, the window close); the screen's logic never reaches them any other way.
        _options = new OptionsScreen(writer, _modals, () => ConfigReader.ReadApp(), port => ServerDiscovery.Discover(port), ConfigWriter.LauncherRunning,
            removeConfiguration => ClientReset.Run(Path.Combine(Path.GetTempPath(), "SKYNETSteamClient"), ConfigStore.RootDir, removeConfiguration),
            lifecycle.Exit,
            urlChanged =>
            {
                account.ServerSettingsSaved(urlChanged);   // the session moves to the saved server (discovering once)
                _library!.RecheckServer();                 // the strip checks the saved settings
                if (_optionsModal.IsOpen) CloseOptions();
                StateHasChanged();
            },
            () => { CloseOptions(); StateHasChanged(); }, StateHasChanged);
        // Add game and game settings: the one file picker gate (ADD GAME and CHANGE share its busy flag), the real icon extraction and the screens' seams.
        _filePicker = new FileExplorerPicker(_fileExplorerModal, StateHasChanged);
        var picker = new PickGate(_filePicker, StateHasChanged);
        _library.AddFlow = new AddGame(writer, picker, IconExtractor.ExtractPng, ConfigWriter.LauncherRunning, _library.ReloadNowAsync, id => _library.GameById(id) != null, OpenDetail, () => _screen == Screen.Library,
            _library.SetFlowStatus, StateHasChanged, ms => Task.Delay(ms));
        var form = new GameForm(writer, _modals, picker, IconExtractor.ExtractPng, id => _updates.IsActive(id) || bridge.Get(id) != null, _updates.IsActive, _updates.Open, _library.GameById,
            _library.ReloadNowAsync, _library.TryPlayAsync, _library.SetFlowStatus, CloseGameSettings, StateHasChanged, ms => Task.Delay(ms));
        _detail = new GameScreen(_library, _updates, form, onPress, StateHasChanged, CloseGameSettings, ExplorerFolder.Open);
        account.PersistUrl = (before, after) => _ = writer.WriteAsync(Account.UrlCas(before, after), silent: true);   // a server found by discovery is kept, as the launcher does
        // A write that worked: its own stamp is known (no second reload from the poll) and the library reads the file once (games only).
        writer.Applied += o => { if (o.Ok) { watcher.Known = (o.StampTicks, o.StampLength); _library.Reload(ownWrite: true); } StateHasChanged(); };
        writer.NoticeChanged += StateHasChanged;
        _ = watcher.RunAsync(() => _library.Reload(ownWrite: false), stopWatcher);
        if (Lang.DetectedToSave is { } detected)   // a first run: the launcher saves the detected language once; so do we (nothing the user did: no notice)
            _ = writer.WriteAsync(c => { if (string.IsNullOrWhiteSpace(c.UiLanguage)) c.UiLanguage = detected; }, silent: true);
        _users = new UsersScreen(account, avatars, onPress, _library.GameName);
        _admin = new AdminScreen(account, avatars, _capture, onPress);
        _auth = new AuthScreen(account, StateHasChanged, onPress, () => Show(Screen.Home));
        _nameEditor = new ProfileNameModal(account, StateHasChanged, _nameModal.Close, onPress);
        _avatarEditor = new AvatarEditor(account, picker, text => _ = _modals.AskAsync("avatar", Modals.Info("Client.Profile.Avatar.Title", () => text.Display)), StateHasChanged);
        _library.CheckRequested += account.Refresh;   // the strip's triggers (launcher exit, CHECK) also refresh the presence session
        _library.CloseToTrayRead = lifecycle.SetCloseToTray;   // the config's close-to-tray flag, on every clean read (a SAVE in Options reloads at once)
        lifecycle.Start(post);
        account.Start(StateHasChanged);
    }

    /// <summary>The Admin entry exists only for an admin session; the screen falls back to the library when the flag goes away.</summary>
    private bool AdminAllowed => _account.IsSignedIn && _account.IsAdmin;

    /// <summary>
    /// Debug-only "export current screen as HTML" header button (plan-A23): a developer-build concern, orthogonal to which account is
    /// signed in, so this is its own env-var gate rather than <see cref="AdminAllowed"/> (same shape as <see cref="CssLog.EnableVariable"/>).
    /// Read once at startup, default off/invisible, zero render-time cost for a normal run.
    /// </summary>
    private static readonly bool DebugExportAllowed = Environment.GetEnvironmentVariable("SKYNET_AETHER_DEBUG_EXPORT") == "1";

    /// <summary>The screen to draw: Admin falls back to the library when the flag goes away.</summary>
    private Screen Current => _screen == Screen.Admin && !AdminAllowed ? Screen.Home : _screen;

    /// <summary>Cancels every game operation and waits a few seconds for their workers (the process ends with its threads); called by <see cref="Program"/> after the window closed.</summary>
    public void CancelUpdates(int waitMs) => _updates.CancelAll(waitMs);

    private void OpenDetail(string id)
    {
        _gameId = id;
        _account.ShowUsers(false);
        _detail.Opened(id);
        _gameModal.Show(w => { if (_library.GameById(_gameId) is { } g) _detail.Render(w, g); });
    }

    /// <summary>CANCEL, the back chip, Escape or a backdrop click: the same as leaving the old game settings screen.</summary>
    private void CloseGameSettings()
    {
        _gameModal.Close();
        _detail.Closed();
    }

    private void OpenOptions()
    {
        var opening = !_optionsModal.IsOpen;
        _optionsModal.Show(w => _options.Render(w, () => _langOpen = false));
        if (opening) _options.Open();
    }

    /// <summary>CANCEL, a successful SAVE, Escape or a backdrop click: the same as leaving the old Options screen.</summary>
    private void CloseOptions()
    {
        _optionsModal.Close();
        _options.Closed();
    }

    /// <summary>The pencil button next to the header's or the drawer's user block: the name-only modal (<see cref="ProfileNameModal"/>). The avatar's camera-icon overlay is a separate, modal-less flow (<see cref="AvatarEditor"/>).</summary>
    private void OpenNameModal()
    {
        _nameEditor.Open();
        _nameModal.Show(w => _nameEditor.Render(w));
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    protected override void BuildRenderTree(MarkupWriter w)
    {
        if (!_account.IsSignedIn)
        {
            if (_protectedWasVisible) { _auth.Reset(); _protectedWasVisible = false; }
            CloseProtectedOverlays();
            w.WriteLiteral("<style>" + _css + "</style><body class=\"shell-body\"><main id=\"main-scroll\" class=\"shell-main\"><div class=\"shell-content\">");
            if (!_account.SignOutMarkerUnreadable) _auth.Render(w);
            if (_account.Session == SessionKind.Unavailable || _account.IsLoginHeld || _account.SignOutMarkerUnreadable || _account.SignOutMarkerError)
            {
                Press(w, "button", "login-options", "ui-btn ui-btn--outline ui-btn--md", OpenOptions);
                w.WriteLiteral(">" + E(Loc.T("Options.WindowTitle")) + "</button>");
            }
            if (_account.SignOutMarkerError)
                w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(Loc.T("Client.SessionPolicy.Error")) + "</div>");
            if (_account.SignInIdentityMismatch)
                w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(Loc.T("Client.Auth.IdentityMismatch")) + "</div>");
            w.WriteLiteral("</div></main>");
            _optionsModal.Render(w);
            _modals.Render(w, () => { });
            w.WriteLiteral("</body>");
            return;
        }
        _protectedWasVisible = true;
        // The game settings modal's game is gone from config.json (removed in the other launcher or by hand): close it, for good, as the old screen's Current getter did.
        if (_gameModal.IsOpen && _library.GameById(_gameId) == null) CloseGameSettings();
        // Escape or a backdrop click closes the name overlay directly (the ModalController's own handling, no callback here): catch it so
        // a stale in-flight save cannot keep the form in an open state the controller no longer shows. A no-op once Cancel or a successful
        // Save already closed the form (Closed is idempotent).
        if (!_nameModal.IsOpen) _nameEditor.Closed();
        // Same idiom, for the file explorer's own backdrop/Escape close (ModalController's own handling: the overlay is
        // already gone by the time this runs, so the picker's pending task must still be completed with "cancelled").
        if (!_fileExplorerModal.IsOpen) _filePicker.ClosedExternally();

        var signedIn = _account.IsSignedIn;
        var userName = signedIn ? _account.User!.DisplayName : "";
        var current = Current;
        _capture.AdminVisible = current == Screen.Admin;   // the card's 1 s loop follows the screen that is drawn (the Admin fallback to the library counts)

        w.WriteLiteral("<style>" + _css + "</style><body class=\"shell-body\"");
        w.WriteEventAttribute("onclick", (UiEventHandler)(e =>
        {
            if (!_langOpen || e.Target.Closest("details")?.HasClass("sn-lang") == true) return;
            _langOpen = false;
            StateHasChanged();
        }));
        w.WriteLiteral("><header class=\"shell-header\"><div class=\"shell-header__start\">");
        Press(w, "a", "nav-brand", "shell-brand", () => Show(Screen.Home));
        w.WriteLiteral("><img class=\"shell-brand__logo\" src=\"" + AssetImages.Scheme + "skynet-logo.png\" alt=\"SKYNET\"><span class=\"shell-brand__name\">SKYNET<span class=\"shell-accent\">EMU</span></span></a>");
        w.WriteLiteral("<nav class=\"shell-nav\">");
        Press(w, "a", "nav-home", "shell-nav__link" + Active(current == Screen.Home), () => Show(Screen.Home));
        w.WriteLiteral(">" + E(Loc.T("Nav.Dashboard")) + "</a>");
        Press(w, "a", "nav-library", "shell-nav__link" + Active(current == Screen.Library || _gameModal.IsOpen), () => Show(Screen.Library));
        w.WriteLiteral(">" + E(Loc.T("Nav.Library")) + "</a>");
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

        if (DebugExportAllowed)
        {
            Press(w, "button", "shell-debug-export", "shell-signout", ExportCurrentScreen);
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.Debug.Export")) + "\" aria-label=\"" + E(Loc.T("Client.Debug.Export"))
                + "\"><i class=\"fas fa-code shell-icon\"></i></button>");
        }
        LanguageMenu(w);
        if (signedIn)
        {
            var headerAvatar = _avatars.Url(_account.User!.SteamId);
            w.WriteLiteral("<div class=\"shell-user\"><div class=\"dash-box-3 hover-group\">");
            if (headerAvatar is not null) w.WriteLiteral("<img id=\"shell-user-avatar\" class=\"users-img\" src=\"" + E(headerAvatar) + "\" alt=\"\">");
            Press(w, "button", "shell-avatar-edit", "dash-label", () => { _ = _avatarEditor.PickAndUploadAsync(); });
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\" aria-label=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\"><i class=\"fas fa-camera dash-icon\"></i></button></div>");
            w.WriteLiteral("<p class=\"shell-user__name\">" + E(userName) + "</p><p class=\"shell-user__status\">" + E(Loc.T("Status.Online")) + "</p></div>");
            Press(w, "a", "shell-signout", "shell-signout", SignOut);
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.SignOut")) + "\" aria-label=\"" + E(Loc.T("Client.SignOut"))
                + "\"><i class=\"fas fa-right-from-bracket shell-icon\"></i></a>");
        }
        else
        {
            Press(w, "a", "shell-login", "shell-login", Login);
            w.WriteLiteral(">" + E(Loc.T("Client.Login")) + "</a>");
        }
        Press(w, "a", "shell-options", "shell-signout", OpenOptions);
        w.WriteLiteral(" title=\"" + E(Loc.T("Options.WindowTitle")) + "\" aria-label=\"" + E(Loc.T("Options.WindowTitle")) + "\"><i class=\"fas fa-gear shell-icon\"></i></a>");
        Press(w, "button", "menu-open", "shell-menu-btn", () => _navOpen = true);
        w.WriteLiteral(" aria-label=\"" + E(Loc.T("Client.Menu.Open")) + "\"><i class=\"fas fa-bars shell-icon\"></i></button></div></header>");

        w.WriteLiteral("<main id=\"main-scroll\" class=\"shell-main\"><div class=\"shell-content\">");
        if (_writer.Notice is { } notice && notice.Display.Length > 0)
        {
            // The one line a failed (or refused) config write leaves; closed by its button, cleared by the next good write.
            w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\"><div class=\"ui-action-row\"><span class=\"ui-note\">" + E(notice.Display) + "</span>");
            Press(w, "button", "cfg-notice-close", "ui-btn ui-btn--outline ui-btn--md", _writer.ClearNotice);
            w.WriteLiteral(">" + E(Loc.T("Common.Close")) + "</button></div></div>");
        }
        switch (current)
        {
            case Screen.Home: _library.RenderHome(w); break;
            case Screen.Library: _library.Render(w); break;
            case Screen.Stats:
                w.WriteLiteral("<div class=\"games-box\"><header class=\"ui-card ui-hero\"><div class=\"games-stack\"><div class=\"games-box-2\"><h1 class=\"ui-hero-title\">"
                    + E(Loc.T("Stats.Title")) + "</h1><p class=\"ui-note games-subtitle\">" + E(Loc.T("Stats.Text")) + "</p></div></div></header></div>");
                break;
            case Screen.Users: _users.Render(w); break;
            case Screen.Admin: _admin.Render(w); break;
            case Screen.Login: _auth.Render(w); break;
            default: _library.RenderHome(w); break;   // unreachable in practice; safe fallback to the landing screen
        }
        w.WriteLiteral("</div></main>");

        Drawer(w, signedIn, userName);
        _library.RenderRemoveModal(w);
        _gameModal.Render(w);
        _optionsModal.Render(w);
        _nameModal.Render(w);
        // MUST stay the last ModalController.Render call (see the field's own comment): this is what makes the file
        // explorer's overlay paint on top of _gameModal/_optionsModal/_nameModal whenever one of them is already open.
        _fileExplorerModal.Render(w);
        _modals.Render(w, () => _langOpen = false);
        w.WriteLiteral("</body>");
    }

    /// <summary>
    /// Debug export button's action (plan-A23): captures the CURRENT full render (same <see cref="RenderMarkup"/> call the engine's own
    /// repaint uses, so it is byte-identical to what is on screen, header+active screen+drawer+modals), wraps it as a standalone HTML
    /// file and opens it in the OS default browser so the owner can compare it against a real browser render. Diagnostic/comparison
    /// only: it must never change behaviour and must never break the client, so every failure (temp dir unwritable, no browser
    /// association, Process.Start throwing) is a silent no-op.
    /// </summary>
    private void ExportCurrentScreen()
    {
        try
        {
            var html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>SKYNET Aether export</title></head>"
                + RenderMarkup() + "</html>";
            var path = Path.Combine(Path.GetTempPath(), $"skynet-export-{DateTime.Now:yyyyMMdd-HHmmss}.html");
            File.WriteAllText(path, html);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { /* a debug export must never break the client */ }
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
        if (screen == Screen.Login) _auth.Reset();
    }

    private void SignOut()
    {
        CloseProtectedOverlays();
        _auth.Reset();
        _protectedWasVisible = false;
        if (_screen == Screen.Admin) _screen = Screen.Home;
        _account.SignOut();
    }

    private void CloseProtectedOverlays()
    {
        CloseGameSettings();
        _nameModal.Close();
        _fileExplorerModal.Close();
        _nameEditor.Closed();
        _filePicker.ClosedExternally();
        _modals.CancelExcept("options");
        _capture.AdminVisible = false;
        _langOpen = false;
        _navOpen = false;
    }

    /// <summary>Shows the in-app login/register screen (plan-A20) instead of shelling out to the browser; the server's own /login, /register pages and their browser-redirect handling are unmodified and still work for anyone who reaches them directly. With the server unavailable the press opens Options instead (the launcher's rule: there is nothing to log in to until the address is right).</summary>
    private void Login()
    {
        if (_account.Session == SessionKind.Unavailable) OpenOptions();
        else Show(Screen.Login);
    }

    /// <summary>Applies the language live and stores it as the launcher's <c>uiLanguage</c> (choosing is storing, also for the detected one). A write that fails leaves the language applied and shows the notice.</summary>
    private void ChooseLanguage(string code)
    {
        Loc.SetLanguage(code);
        _ = _writer.WriteAsync(c => c.UiLanguage = code);
    }

    /// <summary>Language, as the server's _LangMenu: details.sn-lang.shell-lang > summary + the menu div (emitted only while open, see _langOpen).</summary>
    private void LanguageMenu(MarkupWriter w)
    {
        w.WriteLiteral("<details class=\"sn-lang shell-lang\"" + (_langOpen ? " open" : "") + "><summary id=\"lang-summary\" class=\"sn-lang-btn\" title=\"" + E(Loc.T("Client.Lang.Change"))
            + "\" aria-label=\"" + E(Loc.T("Client.Lang.Change")) + "\"");
        w.WriteEventAttribute("onclick", (UiEventHandler)(e =>
        {
            e.PreventDefault();
            _langOpen = !_langOpen;
            StateHasChanged();
        }));
        w.WriteLiteral("><i class=\"fas fa-globe\" aria-hidden=\"true\"></i><span>" + E(Loc.NativeName(Loc.Language)) + "</span><i class=\"fas fa-chevron-down sn-lang-chev\" aria-hidden=\"true\"></i></summary>");
        if (_langOpen)
        {
            w.WriteLiteral("<div id=\"lang-menu\" class=\"sn-lang-menu\">");
            foreach (var code in Loc.Languages)
            {
                Press(w, "a", "lang-opt-" + LibraryScreen.Id(code), "sn-lang-opt", () => ChooseLanguage(code));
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
        Press(w, "a", "drawer-home", "shell-drawer__link" + Active(current == Screen.Home), () => Show(Screen.Home));
        w.WriteLiteral(">" + E(Loc.T("Nav.Dashboard")) + "</a>");
        Press(w, "a", "drawer-library", "shell-drawer__link" + Active(current == Screen.Library || _gameModal.IsOpen), () => Show(Screen.Library));
        w.WriteLiteral(">" + E(Loc.T("Nav.Library")) + "</a>");
        Press(w, "a", "drawer-users", "shell-drawer__link" + Active(current == Screen.Users), () => Show(Screen.Users));
        w.WriteLiteral(">" + E(Loc.T("Nav.Users")) + "</a>");
        Press(w, "a", "drawer-stats", "shell-drawer__link" + Active(current == Screen.Stats), () => Show(Screen.Stats));
        w.WriteLiteral(">" + E(Loc.T("Nav.Stats")) + "</a>");
        if (AdminAllowed)
        {
            Press(w, "a", "drawer-admin", "shell-drawer__link" + Active(current == Screen.Admin), () => Show(Screen.Admin));
            w.WriteLiteral(">" + E(Loc.T("Nav.Admin")) + "</a>");
        }
        Press(w, "a", "drawer-options", "shell-drawer__link" + Active(_optionsModal.IsOpen), OpenOptions);
        w.WriteLiteral(">" + E(Loc.T("Options.WindowTitle")) + "</a>");
        w.WriteLiteral("</nav><div class=\"shell-drawer__foot\"><div class=\"shell-drawer__lang\"><p class=\"shell-drawer__lang-label\">"
            + "<i class=\"fas fa-globe shell-icon-gap\" aria-hidden=\"true\"></i>" + E(Loc.T("Client.Lang.Label")) + "</p><div class=\"sn-lang-grid\">");
        foreach (var code in Loc.Languages)
        {
            Press(w, "a", "drawer-lang-" + LibraryScreen.Id(code), "sn-lang-opt sn-lang-opt-box", () => ChooseLanguage(code), keepDrawer: true);
            w.WriteLiteral(" lang=\"" + E(code) + "\"" + (code == Loc.Language ? " aria-current=\"true\"" : "") + ">" + E(Loc.NativeName(code)) + "</a>");
        }
        w.WriteLiteral("</div></div>");
        if (signedIn)
        {
            var drawerAvatar = _avatars.Url(_account.User!.SteamId);
            w.WriteLiteral("<div class=\"shell-drawer__user\"><div class=\"dash-box-3 hover-group\">");
            if (drawerAvatar is not null) w.WriteLiteral("<img id=\"drawer-user-avatar\" class=\"users-img\" src=\"" + E(drawerAvatar) + "\" alt=\"\">");
            Press(w, "button", "drawer-avatar-edit", "dash-label", () => { _ = _avatarEditor.PickAndUploadAsync(); });
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\" aria-label=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\"><i class=\"fas fa-camera dash-icon\"></i></button></div>");
            w.WriteLiteral("<div class=\"shell-drawer__who\"><p class=\"shell-drawer__name\">" + E(userName) + "</p><p class=\"shell-user__status\">"
                + E(Loc.T("Status.Online")) + "</p></div>");
            Press(w, "a", "drawer-user-edit", "ui-icon-btn ui-icon-frame", OpenNameModal);
            w.WriteLiteral(" title=\"" + E(Loc.T("Client.Profile.EditName")) + "\" aria-label=\"" + E(Loc.T("Client.Profile.EditName")) + "\"><i class=\"fas fa-pen shell-icon\"></i></a>");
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
