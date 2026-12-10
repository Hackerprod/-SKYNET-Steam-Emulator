using System.Net;
using System.Text;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Screens.Admin;
using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Services.Play;
using SKYNET.Aether.Client.Services.Updates;
using SKYNET.Aether.Client.Shell;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Services.Diag;
namespace SKYNET.Aether.Client.Screens.Library;

/// <summary>
/// The library screen: games from the launcher's config.json (read here, changed only through <see cref="ConfigWriter"/>: sort, remove), sort,
/// PLAY/STOP, one status line. It renders into the shell's markup and asks the shell for a re-render through <c>invalidate</c>; every text is a Loc key
/// rendered at draw time.
/// <para>
/// Threading: all screen state is touched on the UI thread only (constructor, render, click handlers and the work posted back with
/// <c>post</c>); background threads (launcher exit and report events, the server probe) do their I/O and post the result. So the screen
/// needs no lock of its own; <see cref="LaunchBridge"/> keeps its own gate because pool threads share it.
/// </para>
/// </summary>
internal sealed class LibraryScreen
{
    private readonly GameIcons _icons;
    private readonly LaunchBridge _bridge;
    private readonly PlayFlow _flow;
    private readonly CapturePanel _capture;   // gets the capture fields of every clean read
    private readonly Action _invalidate;
    private readonly Action<Action> _post;   // runs the action on the UI thread; safe from any thread, never inline
    private List<GameEntry> _games = new();
    private string _sortMode = "RecentlyPlayed";   // the persisted values the launcher reads: RecentlyPlayed | Name | DateAdded | AppId
    private bool _descending = true;
    private LocText? _configError;   // why config.json could not be read (or a note about it); cleared by the next clean read, separate from launch messages
    private string? _removeId;       // the game whose remove confirmation is open
    private int _reloadSeq;          // only the newest reload applies (an older read may finish later)
    private LocText? _status;
    private bool _statusIsError;
    private ServerStatusResult? _server;   // null until the first check ends
    private bool _checking;
    private bool _checkAgain;   // a trigger arrived while a check was running: its answer may predate the trigger
    private string _search = "";   // the RAW text of the search box (trimmed only when filtering, so the input's value is what was typed); in memory only, as the launcher's

    private readonly Action _onPress;   // the shell's "a pressable was pressed" hook (closes its language menu)
    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly ConfigWriter _writer;
    private readonly ConfigWatcher _watcher;
    private readonly GameUpdates _updates;
    private readonly Modals _modals;
    private readonly Action<string> _openDetail;   // the shell shows the game's detail screen
    private readonly Action _openOptions;          // the shell shows the Options screen (the strip's SERVER OPTIONS)
    private readonly Action<string> _openFolder;   // opens a folder in the OS file manager (real: RelayCaStore.cs; no default, so a test cannot reach a real one)
    private readonly Func<Task> _pickAvatar;       // ProfileCard's camera-icon overlay: AvatarEditor.PickAndUploadAsync, same instance ShellView's own avatar uses
    private readonly Action _openNameModal;        // ProfileCard's pencil button: ShellView.OpenNameModal (the shared name-only modal)

    /// <summary>Raised (UI thread) on every server check trigger: start, launcher exit and the Check chip; the shell refreshes the account session with it.</summary>
    public event Action? CheckRequested;

    public LibraryScreen(GameIcons icons, Account account, AvatarImages avatars, ConfigWriter writer, ConfigWatcher watcher, GameUpdates updates, Modals modals, LaunchBridge bridge, PlayFlow flow,
        CapturePanel capture, Action<string> openDetail, Action openOptions, Action invalidate, Action<Action> post, Action onPress, Action<string> openFolder, Func<Task> pickAvatar, Action openNameModal)
    {
        _openFolder = openFolder;
        _pickAvatar = pickAvatar;
        _openNameModal = openNameModal;
        _bridge = bridge;
        _flow = flow;
        _capture = capture;
        _updates = updates;
        _modals = modals;
        _openDetail = openDetail;
        _openOptions = openOptions;
        _writer = writer;
        _watcher = watcher;
        _onPress = onPress;
        _account = account;
        _avatars = avatars;
        _icons = icons;
        _invalidate = invalidate;
        _post = post;

        ApplyConfig(ConfigReader.ReadLibrary(), applySort: true);
        _bridge.RunChanged += () => _post(() =>
        {
            var r = _bridge.RunningAny();
            if (r != null) SetStatus(new LocText("Client.Status.Running", r.Name), false);
            _invalidate();
        });
        _bridge.DiagChanged += () => _post(_invalidate);   // the card line of a diagnosed run
        _bridge.RunEnded += (run, code) =>
        {
            _post(() =>
            {
                Reload(ownWrite: false);   // the launcher saved LastPlayedUtc: re-read to make "Recently played" current
                if (code == 0) SetStatus(new LocText("Client.Status.Exited", run.Name), false);
                else SetStatus(code switch
                {
                    1 => new LocText("Client.Status.LaunchFailed"),
                    2 => new LocText("Client.Status.UnknownGame"),
                    _ => new LocText("Client.Status.LauncherError", code),
                }, true);
                if (code == 1 && run.Failure is { } why)
                    _ = _modals.AskAsync(run.GameId, Modals.Info("Dlg.LaunchFailed", () => why.Display.Length > 0 ? why.Display : Loc.T("Dlg.UnknownError")));   // the launcher's own reason (an old launcher gives none: the short line stays)
                _ = DiagRunUi.ShowAsync(_modals, run, _openFolder);   // a diagnosed run that ended with a problem: one dialog (nothing for any other run)
                CheckServer();   // a launch that failed on the server is the moment the strip matters most
                _invalidate();
            });
        };
        CheckServer();
    }

    /// <summary>The shell's trigger after Options saved a server setting: the strip checks again (and the account session follows through <see cref="CheckRequested"/>). UI thread.</summary>
    public void RecheckServer() => CheckServer();

    /// <summary>Checks the server and the signed-in user: at start, after every launcher exit and on the Check chip. No timer: every probe is a session on the server.</summary>
    private void CheckServer()
    {
        CheckRequested?.Invoke();
        if (_checking) { _checkAgain = true; return; }
        _checking = true;
        _ = CheckLoopAsync();
    }

    /// <summary>
    /// One loop owns <c>_checking</c>. The probe runs on the pool; the continuation resumes on the UI thread (the engine installs its
    /// synchronization context for the window thread), so the result, the "run again?" decision and the end of the check are one
    /// UI-thread step: a trigger that arrives while the probe runs is either seen here or starts a new loop.
    /// </summary>
    private async Task CheckLoopAsync()
    {
        while (true)
        {
            var result = await Task.Run(ServerStatus.CheckAsync);
            _server = result;
            var again = _checkAgain;
            _checkAgain = false;
            if (!again) _checking = false;
            _invalidate();
            if (!again) break;
        }
    }

    /// <summary>
    /// UI thread only. A failed read changes only <c>_configError</c> (the games and the sort of the last good read stay) and makes the watcher retry on its
    /// next tick. A file that stayed missing (<see cref="ConfigRead.Missing"/>) is not a clean read either: the games, the sort, the capture fields and the running
    /// updates of the last good read stay, only the "not found" line shows and the stamp is remembered (the file coming back, e.g. a launcher's first save, changes it
    /// and is read on the next tick). A clean read replaces the games, sets the error line to its own note (null when none) and remembers the stamp.
    /// <paramref name="applySort"/>: take the persisted sort fields too (see <see cref="Reload"/>).
    /// </summary>
    private void ApplyConfig(ConfigRead read, bool applySort)
    {
        if (read.Failed) { _configError = read.Error; _watcher.Invalidate(); return; }
        if (read.Missing) { _configError = read.Error; _watcher.Known = read.Stamp; return; }
        var present = read.Games.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _games.Where(g => !present.Contains(g.Id))) _modals.CancelOwner(gone.Id);   // a game that vanished: nothing waits for an answer about it
        _games = read.Games;
        foreach (var g in read.Games) _icons.Set(g.Id, g.IconPng);
        _updates.Reconcile(present);
        _configError = read.Error;
        _watcher.Known = read.Stamp;
        _closeToTray = read.CloseToTray;
        _closeToTrayRead?.Invoke(read.CloseToTray);
        _capture.ApplyConfig(read.Emulation, read.Gc, read.Net);   // every clean read, the client's own writes' reloads included (the sort fields are the ones an own write must not apply)
        if (applySort) { _sortMode = read.SortMode; _descending = read.Descending; }
    }

    /// <summary>
    /// Re-reads config.json on the pool and applies it on the UI thread (only the newest request applies). A reload that follows the client's own write
    /// (<paramref name="ownWrite"/>) applies the games only, never the sort fields: the screen already holds the newest press and a later write may still be
    /// queued. Any other reload (a launched game ended, the file changed on disk) applies the persisted sort only while no write is pending; then the file is
    /// the truth and the "not saved" notice is cleared. UI thread.
    /// </summary>
    public void Reload(bool ownWrite)
    {
        _ = ReloadAsync(ownWrite, ++_reloadSeq);
    }

    /// <summary>The reload of a client write as an awaitable: it ends when the games it read are applied (or a newer read took over), so the caller can open a game that was just added. UI thread.</summary>
    public Task ReloadNowAsync() => ReloadAsync(ownWrite: true, ++_reloadSeq);

    /// <summary>The close-to-tray flag of every clean read (set by the shell; the lifecycle applies it).</summary>
    internal Action<bool>? CloseToTrayRead
    {
        get => _closeToTrayRead;
        set { _closeToTrayRead = value; value?.Invoke(_closeToTray); }   // the constructor's first read happened before the shell set this: catch up
    }
    private Action<bool>? _closeToTrayRead;
    private bool _closeToTray = true;

    /// <summary>ADD GAME (set by the shell once the flow exists; it needs this screen's reload and status).</summary>
    internal AddGame? AddFlow { get; set; }

    private async Task ReloadAsync(bool ownWrite, int seq)
    {
        var read = await Task.Run(() => ConfigReader.ReadLibrary());
        if (seq != _reloadSeq) return;
        var applySort = !ownWrite && _writer.Pending == 0;
        ApplyConfig(read, applySort);
        if (applySort && !read.Failed) _writer.ClearNotice();
        _invalidate();
    }

    private void SetStatus(LocText? text, bool error) { _status = text; _statusIsError = error; }

    /// <summary>The play flow's status line (UI thread).</summary>
    public void SetFlowStatus(LocText? text, bool error) => SetStatus(text, error);

    /// <summary>Applies a state change and asks the shell for a re-render. UI thread only (click handlers).</summary>
    private void Update(Action change)
    {
        _onPress();
        change();
        _invalidate();
    }

    private IEnumerable<GameEntry> Sorted()
    {
        // The launcher's SortGames, mode by mode.
        var g = _games.AsEnumerable();
        return _sortMode switch
        {
            "Name" => _descending ? g.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase) : g.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase),
            "DateAdded" => _descending ? g.OrderByDescending(x => x.AddedUtc) : g.OrderBy(x => x.AddedUtc),
            "AppId" => _descending ? g.OrderByDescending(x => x.AppId) : g.OrderBy(x => x.AppId),
            _ => _descending ? g.OrderByDescending(x => x.LastPlayedUtc ?? x.AddedUtc) : g.OrderBy(x => x.LastPlayedUtc ?? x.AddedUtc),
        };
    }

    /// <summary>Sort press: the order changes at once, then the absolute mode and direction are written (a failed write leaves the order and shows the notice).</summary>
    private void SetSort(string mode, bool descending)
    {
        Update(() => { _sortMode = mode; _descending = descending; });
        _ = _writer.WriteAsync(c => { c.LibrarySortMode = mode; c.LibrarySortDescending = descending; });
    }

    private void AskRemove(string id) => Update(() => _removeId = id);

    private void CancelRemove() => Update(() => _removeId = null);

    /// <summary>Confirmed: the game leaves config.json; on success its diagnostic bundles go too (as the launcher) and the icon is forgotten. On failure the game stays and the notice says why.</summary>
    private async Task ConfirmRemoveAsync()
    {
        var id = _removeId;
        _removeId = null;
        _invalidate();
        if (id is null) return;
        var outcome = await _writer.WriteAsync(c => c.Games.RemoveAll(g => g.Id == id));
        if (!outcome.Ok) return;   // the game stays: its update is not touched
        _updates.Abort(id);   // a running update of the game ends (otherwise a long download would go on with no screen to show it)
        _icons.Set(id, null);
        await Task.Run(() => SKYNET.Client.Diag.DiagBundles.DeleteFor(id));
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Read-only view of the server check for the shell's header (login or user). UI thread only.</summary>
    public (ServerStatusResult? Result, bool Checking) CurrentServer => (_server, _checking);

    /// <summary>Name of the library game with this AppId (first match), else null. UI thread only.</summary>
    public string? GameName(uint appId) => appId == 0 ? null : _games.FirstOrDefault(g => g.AppId == appId)?.Name;

    /// <summary>A server page of the URL the last status check used (for when the account client has not resolved a server yet), else null.</summary>
    public string? FallbackUrl(string page) => string.IsNullOrEmpty(_server?.Url) ? null : _server!.Url.TrimEnd('/') + "/" + page;

    /// <summary>A text as an element id: every character outside [A-Za-z0-9-] becomes _ plus the hex of its UTF-8 bytes, so ids are unique and valid.</summary>
    internal static string Id(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || c == '-')) sb.Append(c);
            else sb.Append('_').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Screen root: the server Games page's structure (hero, section head, strip, card grid) with the server's component classes.</summary>
    public void Render(MarkupWriter w)
    {
        var count = E(Loc.N("Library.Count.one", "Library.Count.other", _games.Count));
        w.WriteLiteral("<div class=\"games-box\">");
        ProfileCard(w);
        w.WriteLiteral("<header class=\"ui-card ui-hero\"><div class=\"ui-hero__glow\"></div><div class=\"games-stack\"><div class=\"games-box-2\">"
            + "<span class=\"ui-pill ui-pill--accent\">" + E(Loc.T("Client.Library.Eyebrow")) + "</span><h1 class=\"ui-hero-title\">" + E(Loc.T("Library.Title"))
            + "</h1><p class=\"ui-note games-subtitle\">" + count + "</p></div><div class=\"games-actions\">");
        // ADD GAME: the launcher's button (the OS file dialog, then the new game's settings); always shown, also with an empty library; dimmed while a dialog is open or the game is being written.
        // Grouped with the sort chips in games-actions (client-only: no web counterpart for this action) so it is a normal-flow sibling, never absolutely positioned, and can never overlap them.
        var addBusy = AddFlow is null || AddFlow.Busy;
        w.WriteLiteral("<button id=\"library-add\" class=\"ui-btn ui-btn--primary ui-btn--md" + (addBusy ? " ui-btn--dims\" disabled" : "\""));
        if (!addBusy) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = AddFlow!.RunAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Library.Add")) + "</button><div class=\"games-row\">");
        Chip(w, "sort-recent", Loc.T("Library.Sort.Recent"), _sortMode == "RecentlyPlayed", () => SetSort("RecentlyPlayed", _descending));
        Chip(w, "sort-name", Loc.T("Library.Sort.Name"), _sortMode == "Name", () => SetSort("Name", _descending));
        Chip(w, "sort-date", Loc.T("Library.Sort.DateAdded"), _sortMode == "DateAdded", () => SetSort("DateAdded", _descending));
        Chip(w, "sort-appid", Loc.T("Library.Sort.AppId"), _sortMode == "AppId", () => SetSort("AppId", _descending));
        Chip(w, "sort-dir", Loc.T(_descending ? "Client.Sort.Desc" : "Client.Sort.Asc"), false, () => SetSort(_sortMode, !_descending));
        w.WriteLiteral("</div></div></div></header>");

        // The search box is the server's (Users page): users-box-2 > icon + input.ui-input--search. A controlled input: value = the typed text, oninput writes it first and
        // re-renders (the engine keeps focus and caret across the rebuild by the id).
        var tip = E(Loc.T("Library.Search.Tip"));
        w.WriteLiteral("<div class=\"users-box-2\"><i class=\"fas fa-search ui-search-icon\"></i><input type=\"text\" id=\"library-search\" class=\"ui-input ui-input--search\" placeholder=\"" + tip
            + "\" aria-label=\"" + tip + "\" value=\"" + E(_search) + "\" autocomplete=\"off\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => { _search = e.Value ?? ""; _invalidate(); }));
        w.WriteLiteral("></div>");
        ServerStrip(w);
        if (_configError is not null && _configError.Display.Length > 0)
            w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(_configError.Display) + "</div>");
        RenderStatus(w);

        var view = LibrarySearch.View(Sorted(), _games.Count, _search, Loc.T("Card.Unnamed"));
        if (view.State == LibraryList.Empty)
            w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Library.Empty")) + "</p>");
        else if (view.State == LibraryList.NoMatch)
            w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Library.NoMatch")) + "</p>");
        w.WriteLiteral("<div class=\"ui-card-grid\">");
        foreach (var game in view.Shown) Card(w, game);
        w.WriteLiteral("</div></div>");
    }

    /// <summary>The signed-in user, from the server's Profile page hero (the nearest real markup; no friend actions or level here). Absent when not signed in.</summary>
    private void ProfileCard(MarkupWriter w)
    {
        if (!_account.IsSignedIn) return;
        var u = _account.User!;
        var avatar = _avatars.Url(u.SteamId);
        w.WriteLiteral("<section class=\"ui-card profile-section\"><div class=\"ui-hero__glow--soft\"></div><div class=\"profile-stack\"><div class=\"profile-box-2 dash-box-3 hover-group\">");
        if (avatar is not null) w.WriteLiteral("<img class=\"profile-img\" src=\"" + E(avatar) + "\" alt=\"\">");
        w.WriteLiteral("<button id=\"profile-avatar-edit\" class=\"dash-label\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = _pickAvatar(); }));
        w.WriteLiteral(" title=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\" aria-label=\"" + E(Loc.T("Client.Profile.Avatar.Change")) + "\"><i class=\"fas fa-camera dash-icon\"></i></button>");
        w.WriteLiteral("<div class=\"profile-row\"><div class=\"" + (u.Online ? "profile-box-3" : "profile-box-4") + "\"></div></div></div><div class=\"profile-box-5\">"
            + "<div class=\"profile-row-2\"><h1 class=\"profile-heading\">" + E(u.DisplayName) + "</h1>");
        w.WriteLiteral("<button id=\"profile-name-edit\" class=\"ui-icon-btn ui-icon-frame\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _openNameModal(); }));
        w.WriteLiteral(" title=\"" + E(Loc.T("Client.Profile.EditName")) + "\" aria-label=\"" + E(Loc.T("Client.Profile.EditName")) + "\"><i class=\"fas fa-pen shell-icon\"></i></button>");
        w.WriteLiteral("</div><p class=\"ui-note profile-text\">SteamID " + u.SteamId
            + "<span class=\"profile-label\"> &middot; </span><br class=\"profile-account\">" + E(Loc.T("Client.Profile.Account", u.AccountId)) + "</p>"
            + "<div class=\"profile-row-3\"><span class=\"ui-tag " + (u.Online ? "profile-label-2" : "ui-tag--muted") + "\"><i class=\"fas fa-circle profile-icon\"></i> "
            + E(Loc.T(u.Online ? "Status.Online" : "Status.Offline")) + "</span></div></div></div></section>");
    }

    /// <summary>Server connection and signed-in user: a client-only strip (no server counterpart) built from server classes; the alert tone is the state.</summary>
    private void ServerStrip(MarkupWriter w)
    {
        string badge, tone, text;
        var s = _server;
        if (_checking || s is null) { badge = Loc.T("Client.Server.Checking"); tone = "info"; text = Loc.T("Client.Server.CheckingText"); }
        else
        {
            var via = s.FoundByDiscovery ? Loc.T("Client.Server.Via", s.ConfiguredUrl) : "";
            switch (s.State)
            {
                case ServerState.SignedIn:
                    badge = Loc.T("Status.Online"); tone = "info";
                    text = Loc.T(s.IsAdmin ? "Client.Server.SignedInAdmin" : "Client.Server.SignedIn", s.UserName, s.Url, via);
                    break;
                case ServerState.NotLoggedIn:
                    badge = Loc.T("Banner.NotSignedIn.Title"); tone = "warn";
                    text = Loc.T("Client.Server.NotSignedInText", s.Url, via, s.LoginUrl);
                    break;
                case ServerState.NotFound:
                    badge = Loc.T("Status.Offline"); tone = "danger";
                    text = Loc.T("Client.Server.NotFoundText", s.Url, s.DiscoveryPort);
                    break;
                case ServerState.ConfigUnreadable:
                    badge = Loc.T("Client.Server.NotChecked"); tone = "info";
                    text = Loc.T("Client.Server.NotCheckedText");
                    break;
                case ServerState.Unreachable:
                    badge = Loc.T("Status.Offline"); tone = "danger";
                    text = Loc.T("Client.Server.UnreachableText", s.Url);
                    break;
                default:
                    badge = Loc.T("Client.Server.Error"); tone = "danger";
                    var detail = s.Detail ?? new LocText("Client.Server.Unknown");
                    text = s.Url.Length > 0 ? Loc.T("Client.Server.ErrorAt", s.Url, detail) : detail.Display;
                    break;
            }
        }
        w.WriteLiteral("<div class=\"ui-alert ui-alert--" + tone + "\"><div class=\"ui-action-row\"><span class=\"ui-badge ui-badge--info\">" + E(badge) + "</span><span class=\"ui-note\">" + E(text) + "</span>");
        w.WriteLiteral("<button id=\"check\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); CheckServer(); _invalidate(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Check")) + "</button>");
        var state = _checking ? null : s?.State;
        if (state == ServerState.NotLoggedIn)
        {
            w.WriteLiteral("<button id=\"strip-login\" class=\"ui-btn ui-btn--primary ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _account.Login(FallbackUrl("login")); _invalidate(); }));
            w.WriteLiteral(">" + E(Loc.T("Banner.OpenLogin")) + "</button>");
        }
        else if (state is ServerState.Unreachable or ServerState.NotFound or ServerState.Error)
        {
            // The launcher's SERVER OPTIONS action: opens the Options screen.
            w.WriteLiteral("<button id=\"strip-options\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _openOptions(); _invalidate(); }));
            w.WriteLiteral(">" + E(Loc.T("Banner.ServerOptions")) + "</button>");
        }
        w.WriteLiteral("</div></div>");
    }

    private void Chip(MarkupWriter w, string id, string label, bool on, Action click)
    {
        w.WriteLiteral("<button id=\"" + id + "\" class=\"ui-chip " + (on ? "ui-chip--on" : "ui-chip--off") + "\"");
        w.WriteEventAttribute("onclick", click);   // writes the whole ' onclick="token"' attribute
        w.WriteLiteral(">" + E(label) + "</button>");
    }

    private void Card(MarkupWriter w, GameEntry game)
    {
        var run = _bridge.Get(game.Id);
        var running = run != null;
        var name = LibrarySearch.DisplayName(game, Loc.T("Card.Unnamed"));
        var id = Id(game.Id);
        w.WriteLiteral("<article class=\"ui-card ui-card--lift\"><div class=\"games-box-3\"><div class=\"ui-card-top\"><div class=\"lib-card__id\">");
        if (game.IconPng is { Length: > 0 })
            w.WriteLiteral("<img class=\"lib-card__icon\" src=\"" + GameIcons.Scheme + E(game.Id) + "\" width=\"48\" height=\"48\">");
        else
            w.WriteLiteral("<div class=\"lib-card__initial\">" + E(game.Name.Length > 0 ? game.Name[..1].ToUpperInvariant() : "?") + "</div>");
        w.WriteLiteral("<div class=\"games-box-4\"><span class=\"ui-micro\">" + E(game.AppId == 0 ? Loc.T("Card.NoAppId") : Loc.T("Card.AppId", game.AppId))
            + "</span><h2 class=\"games-heading\">" + E(name) + "</h2>" + (run != null ? DiagRunUi.CardLine(run, id) : "") + "</div></div>");
        if (running) w.WriteLiteral("<span class=\"ui-badge ui-badge--info\">" + E(Loc.T("Card.Running")) + "</span>");
        w.WriteLiteral("</div><div class=\"ui-action-row\">");

        var stopReason = running ? LaunchBridge.StopUnavailableReason(run!) : null;
        if (!running)
        {
            w.WriteLiteral("<button id=\"play-" + id + "\" class=\"ui-btn ui-btn--primary ui-btn--md ui-btn--action\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); Play(game); }));
            w.WriteLiteral(">" + E(Loc.T("Card.Play")) + "</button>");
        }
        else if (stopReason is null)
        {
            w.WriteLiteral("<button id=\"stop-" + id + "\" class=\"ui-btn ui-btn--danger ui-btn--md ui-btn--action\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _bridge.Stop(run!); _invalidate(); }));
            w.WriteLiteral(">" + E(Loc.T("Card.Stop")) + "</button>");
        }
        else
        {
            w.WriteLiteral("<button id=\"stop-" + id + "\" class=\"ui-btn ui-btn--danger ui-btn--md ui-btn--action ui-btn--dims\" disabled>" + E(Loc.T("Card.Stop")) + "</button>");
        }
        // Settings: opens the game's detail screen (the launcher's SETTINGS button).
        w.WriteLiteral("<button id=\"settings-" + id + "\" class=\"ui-btn ui-btn--outline ui-btn--md ui-btn--action\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _openDetail(game.Id); _invalidate(); }));
        w.WriteLiteral(">" + E(Loc.T("Card.Settings")) + "</button>");
        // Remove: the server's icon-button pair (as the drawer's sign-out); the launcher has the same X on every card and no "running" check.
        w.WriteLiteral("<button id=\"remove-" + id + "\" class=\"ui-icon-btn ui-icon-frame\" title=\"" + E(Loc.T("Common.Remove")) + "\" aria-label=\"" + E(Loc.T("Common.Remove")) + "\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); AskRemove(game.Id); }));
        w.WriteLiteral("><i class=\"fas fa-times shell-icon\"></i></button>");
        w.WriteLiteral("</div>");
        if (stopReason is not null) w.WriteLiteral("<p class=\"ui-hint\">" + E(stopReason.Display) + "</p>");
        w.WriteLiteral("</div></article>");
    }

    /// <summary>
    /// The remove confirmation in the server's confirm markup (_Layout.cshtml snConfirm, shell.css .sn-confirm*), emitted at the shell root only while
    /// open (the server toggles is-hidden). A press on the backdrop cancels, as on the server.
    /// </summary>
    public void RenderRemoveModal(MarkupWriter w)
    {
        if (_removeId is null) return;
        var game = _games.FirstOrDefault(g => g.Id == _removeId);
        var name = game is null ? "" : LibrarySearch.DisplayName(game, Loc.T("Card.Unnamed"));
        w.WriteLiteral("<div id=\"remove-modal\" class=\"sn-confirm\"><div id=\"remove-backdrop\" class=\"ui-modal__backdrop\"");
        w.WriteEventAttribute("onclick", (Action)CancelRemove);
        w.WriteLiteral("></div><div class=\"ui-modal__center\"><div class=\"ui-card sn-confirm__dialog\"><div class=\"sn-confirm__head\"><div class=\"sn-confirm__icon\"></div>"
            + "<h3 class=\"sn-confirm__title\">" + E(Loc.T("Remove.Title")) + "</h3></div><p class=\"ui-note sn-confirm__msg\">" + E(Loc.T("Remove.Text", name))
            + "</p><div class=\"sn-confirm__actions\"><button id=\"remove-cancel\" class=\"sn-confirm__cancel\"");
        w.WriteEventAttribute("onclick", (Action)CancelRemove);
        w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button><button id=\"remove-confirm\" class=\"sn-confirm__btn sn-confirm__btn--danger\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = ConfirmRemoveAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Remove")) + "</button></div></div></div></div>");
    }

    /// <summary>The one status line (launch progress or failure), shared by the library and the detail screen.</summary>
    public void RenderStatus(MarkupWriter w)
    {
        if (_status is not null && _status.Display.Length > 0)
            w.WriteLiteral(_statusIsError ? "<div class=\"ui-alert ui-alert--danger\">" + E(_status.Display) + "</div>" : "<p class=\"ui-note\">" + E(_status.Display) + "</p>");
    }

    /// <summary>The game of this id in the last good read of config.json, or null (removed meanwhile). UI thread.</summary>
    public GameEntry? GameById(string id) => _games.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Runs the action on the UI thread (never inline; safe from any thread).</summary>
    public void Post(Action work) => _post(work);

    private void Play(GameEntry game) => _ = TryPlayAsync(game);

    /// <summary>
    /// PLAY / LAUNCH NOW: the whole play flow (<see cref="PlayFlow"/>: the update gate, the admin Emulation switch, the recorders, the relay certificate, the launcher). True when
    /// something was started. UI thread (the awaits resume there).
    /// </summary>
    public Task<bool> TryPlayAsync(GameEntry game) => _flow.PlayAsync(game);
}
