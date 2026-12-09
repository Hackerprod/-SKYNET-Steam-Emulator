using System.Net;
using System.Text;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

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

    private readonly Action _onPress;   // the shell's "a pressable was pressed" hook (closes its language menu)
    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly ConfigWriter _writer;
    private readonly ConfigWatcher _watcher;
    private readonly GameUpdates _updates;
    private readonly Modals _modals;
    private readonly Action<string> _openDetail;   // the shell shows the game's detail screen

    /// <summary>Raised (UI thread) on every server check trigger: start, launcher exit and the Check chip; the shell refreshes the account session with it.</summary>
    public event Action? CheckRequested;

    public LibraryScreen(GameIcons icons, Account account, AvatarImages avatars, ConfigWriter writer, ConfigWatcher watcher, GameUpdates updates, Modals modals, LaunchBridge bridge, PlayFlow flow,
        CapturePanel capture, Action<string> openDetail, Action invalidate, Action<Action> post, Action onPress)
    {
        _bridge = bridge;
        _flow = flow;
        _capture = capture;
        _updates = updates;
        _modals = modals;
        _openDetail = openDetail;
        _writer = writer;
        _watcher = watcher;
        _onPress = onPress;
        _account = account;
        _avatars = avatars;
        _icons = icons;
        _invalidate = invalidate;
        _post = post;

        ApplyConfig(ReadConfig(), applySort: true);
        _bridge.RunChanged += () => _post(() =>
        {
            var r = _bridge.RunningAny();
            if (r != null) SetStatus(new LocText("Client.Status.Running", r.Name), false);
            _invalidate();
        });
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
                CheckServer();   // a launch that failed on the server is the moment the strip matters most
                _invalidate();
            });
        };
        CheckServer();
    }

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

    /// <summary>config.json of the launcher (the same file the launcher we start reads).</summary>
    private static string ConfigPath() => Path.Combine(ConfigStore.RootDir, "config.json");

    /// <param name="Failed">The read did not work: <c>Error</c> is why, and nothing else of the record is meaningful (the screen keeps its last good data).</param>
    /// <param name="Error">With a good read: a note about the file (not found, entries skipped).</param>
    /// <param name="Stamp">config.json's stamp taken just before the read.</param>
    /// <param name="Emulation">The capture card's three fields (AppConfig defaults when the file is missing).</param>
    private sealed record ConfigRead(bool Failed, List<GameEntry> Games, LocText? Error, string SortMode, bool Descending, (long, long) Stamp, bool Emulation = true, bool Gc = false, bool Net = false);

    private static readonly string[] SortModes = { "RecentlyPlayed", "Name", "DateAdded", "AppId" };

    /// <summary>
    /// Read-only load (ConfigStore.Load is not used: it saves a default file when none exists). Touches no screen state: callable from any thread.
    /// An IOException or a vanished file (the instant of a launcher's File.Replace) is retried once after about 50 ms before it is reported.
    /// </summary>
    private static ConfigRead ReadConfig()
    {
        var stamp = ConfigStore.Stamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var path = ConfigPath();
                if (!File.Exists(path))
                {
                    if (attempt == 0) { Thread.Sleep(50); continue; }
                    return new ConfigRead(false, new List<GameEntry>(), new LocText("Client.Config.NotFound"), "RecentlyPlayed", true, stamp);
                }
                var cfg = ConfigFile.Load(path);
                // Tolerate a hand-edited file: skip null entries and entries without an id, keep the first of duplicate ids.
                var games = new List<GameEntry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var skipped = 0;
                foreach (var g in cfg.Games ?? new List<GameEntry>())
                {
                    if (g is null || string.IsNullOrWhiteSpace(g.Id) || !seen.Add(g.Id)) { skipped++; continue; }
                    g.Name ??= "";
                    g.ExecutablePath ??= "";
                    games.Add(g);
                }
                var note = skipped == 0 ? null : new LocText(skipped == 1 ? "Client.Config.Skipped.one" : "Client.Config.Skipped.other", skipped);
                var mode = SortModes.Contains(cfg.LibrarySortMode) ? cfg.LibrarySortMode : "RecentlyPlayed";   // unknown value = recently played, as the launcher
                return new ConfigRead(false, games, note, mode, cfg.LibrarySortDescending, stamp, cfg.Emulation, cfg.GcCapture, cfg.NetworkCapture);
            }
            catch (IOException) when (attempt == 0) { Thread.Sleep(50); }
            catch (Exception ex)
            {
                return new ConfigRead(true, new List<GameEntry>(), new LocText("Client.Config.Unreadable", ex.Message + " [" + ConfigStore.RootDir + "]"), "RecentlyPlayed", true, stamp);
            }
        }
    }

    /// <summary>
    /// UI thread only. A failed read changes only <c>_configError</c> (the games and the sort of the last good read stay) and makes the watcher retry on its
    /// next tick; a clean read replaces the games, sets the error line to its own note (null when none) and remembers the stamp.
    /// <paramref name="applySort"/>: take the persisted sort fields too (see <see cref="Reload"/>).
    /// </summary>
    private void ApplyConfig(ConfigRead read, bool applySort)
    {
        if (read.Failed) { _configError = read.Error; _watcher.Invalidate(); return; }
        var present = read.Games.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _games.Where(g => !present.Contains(g.Id))) _modals.CancelOwner(gone.Id);   // a game that vanished: nothing waits for an answer about it
        _games = read.Games;
        foreach (var g in read.Games) _icons.Set(g.Id, g.IconPng);
        _updates.Reconcile(present);
        _configError = read.Error;
        _watcher.Known = read.Stamp;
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

    private async Task ReloadAsync(bool ownWrite, int seq)
    {
        var read = await Task.Run(ReadConfig);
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
            + "</h1><p class=\"ui-note games-subtitle\">" + count + "</p></div><div class=\"games-row\">");
        Chip(w, "sort-recent", Loc.T("Library.Sort.Recent"), _sortMode == "RecentlyPlayed", () => SetSort("RecentlyPlayed", _descending));
        Chip(w, "sort-name", Loc.T("Library.Sort.Name"), _sortMode == "Name", () => SetSort("Name", _descending));
        Chip(w, "sort-date", Loc.T("Library.Sort.DateAdded"), _sortMode == "DateAdded", () => SetSort("DateAdded", _descending));
        Chip(w, "sort-appid", Loc.T("Library.Sort.AppId"), _sortMode == "AppId", () => SetSort("AppId", _descending));
        Chip(w, "sort-dir", Loc.T(_descending ? "Client.Sort.Desc" : "Client.Sort.Asc"), false, () => SetSort(_sortMode, !_descending));
        w.WriteLiteral("</div></div></header>");

        w.WriteLiteral("<div class=\"ui-section-head\"><div><h2 class=\"ui-title\">" + E(Loc.T("Library.Title")) + "</h2><p class=\"ui-summary-line\">" + count + "</p></div></div>");
        ServerStrip(w);
        if (_configError is not null && _configError.Display.Length > 0)
            w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(_configError.Display) + "</div>");
        RenderStatus(w);

        if (_games.Count == 0)
            w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Library.Empty")) + "</p>");
        w.WriteLiteral("<div class=\"ui-card-grid\">");
        foreach (var game in Sorted()) Card(w, game);
        w.WriteLiteral("</div></div>");
    }

    /// <summary>The signed-in user, from the server's Profile page hero (the nearest real markup; no friend actions or level here). Absent when not signed in.</summary>
    private void ProfileCard(MarkupWriter w)
    {
        if (!_account.IsSignedIn) return;
        var u = _account.User!;
        var avatar = _avatars.Url(u.SteamId);
        w.WriteLiteral("<section class=\"ui-card profile-section\"><div class=\"ui-hero__glow--soft\"></div><div class=\"profile-stack\"><div class=\"profile-box-2\">");
        if (avatar is not null) w.WriteLiteral("<img class=\"profile-img\" src=\"" + E(avatar) + "\" alt=\"\">");
        w.WriteLiteral("<div class=\"profile-row\"><div class=\"" + (u.Online ? "profile-box-3" : "profile-box-4") + "\"></div></div></div><div class=\"profile-box-5\">"
            + "<div class=\"profile-row-2\"><h1 class=\"profile-heading\">" + E(u.DisplayName) + "</h1></div><p class=\"ui-note profile-text\">SteamID " + u.SteamId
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
            // The launcher's SERVER OPTIONS action arrives with the Options slice; the button keeps its place and says why it does nothing.
            w.WriteLiteral("<button id=\"strip-options\" class=\"ui-btn ui-btn--outline ui-btn--md ui-btn--dims\" disabled>" + E(Loc.T("Banner.ServerOptions")) + "</button>");
        }
        w.WriteLiteral("</div>");
        if (state is ServerState.Unreachable or ServerState.NotFound or ServerState.Error)
            w.WriteLiteral("<p class=\"ui-hint\">" + E(Loc.T("Client.Options.Soon")) + "</p>");
        w.WriteLiteral("</div>");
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
        var name = game.Name.Length > 0 ? game.Name : Loc.T("Card.Unnamed");
        var id = Id(game.Id);
        w.WriteLiteral("<article class=\"ui-card ui-card--lift\"><div class=\"games-box-3\"><div class=\"ui-card-top\"><div class=\"lib-card__id\">");
        if (game.IconPng is { Length: > 0 })
            w.WriteLiteral("<img class=\"lib-card__icon\" src=\"" + GameIcons.Scheme + E(game.Id) + "\" width=\"48\" height=\"48\">");
        else
            w.WriteLiteral("<div class=\"lib-card__initial\">" + E(game.Name.Length > 0 ? game.Name[..1].ToUpperInvariant() : "?") + "</div>");
        w.WriteLiteral("<div class=\"games-box-4\"><span class=\"ui-micro\">" + E(game.AppId == 0 ? Loc.T("Card.NoAppId") : Loc.T("Card.AppId", game.AppId))
            + "</span><h2 class=\"games-heading\">" + E(name) + "</h2></div></div>");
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
        var name = game is null ? "" : game.Name.Length > 0 ? game.Name : Loc.T("Card.Unnamed");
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
