using System.Net;
using System.Text;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>
/// The library screen: games from the launcher's config.json (read-only), sort, PLAY/STOP, one status line. It renders into the shell's
/// markup and asks the shell for a re-render through <c>invalidate</c>; every text is a Loc key rendered at draw time.
/// <para>
/// Threading: all screen state is touched on the UI thread only (constructor, render, click handlers and the work posted back with
/// <c>post</c>); background threads (launcher exit and report events, the server probe) do their I/O and post the result. So the screen
/// needs no lock of its own; <see cref="LaunchBridge"/> keeps its own gate because pool threads share it.
/// </para>
/// </summary>
internal sealed class LibraryScreen
{
    private readonly GameIcons _icons;
    private readonly LaunchBridge _bridge = new();
    private readonly Action _invalidate;
    private readonly Action<Action> _post;   // runs the action on the UI thread; safe from any thread, never inline
    private List<GameEntry> _games = new();
    private string _sortMode = "Recent";   // "Recent" | "Name"
    private bool _descending = true;
    private LocText? _status;
    private bool _statusIsError;
    private ServerStatusResult? _server;   // null until the first check ends
    private bool _checking;
    private bool _checkAgain;   // a trigger arrived while a check was running: its answer may predate the trigger

    private readonly Action _onPress;   // the shell's "a pressable was pressed" hook (closes its language menu)
    private readonly Account _account;
    private readonly AvatarImages _avatars;

    /// <summary>Raised (UI thread) on every server check trigger: start, launcher exit and the Check chip; the shell refreshes the account session with it.</summary>
    public event Action? CheckRequested;

    public LibraryScreen(GameIcons icons, Account account, AvatarImages avatars, Action invalidate, Action<Action> post, Action onPress)
    {
        _onPress = onPress;
        _account = account;
        _avatars = avatars;
        _icons = icons;
        _invalidate = invalidate;
        _post = post;

        ApplyConfig(ReadConfig());
        _bridge.RunChanged += () => _post(() =>
        {
            var r = _bridge.RunningAny();
            if (r != null) SetStatus(new LocText("Client.Status.Running", r.Name), false);
            _invalidate();
        });
        _bridge.RunEnded += (run, code) =>
        {
            var config = ReadConfig();   // pool thread: the launcher saved LastPlayedUtc, so re-read to make "Recent" current
            _post(() =>
            {
                ApplyConfig(config);
                if (code == 0) SetStatus(new LocText("Client.Status.Exited", run.Name), false);
                else SetStatus(code switch
                {
                    1 => new LocText("Client.Status.LaunchFailed"),
                    2 => new LocText("Client.Status.UnknownGame"),
                    _ => new LocText("Client.Status.LauncherError", code),
                }, true);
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

    private sealed record ConfigRead(List<GameEntry> Games, LocText? Error);

    /// <summary>Read-only load (ConfigStore.Load is not used: it saves a default file when none exists). Touches no screen state: callable from any thread.</summary>
    private static ConfigRead ReadConfig()
    {
        List<GameEntry> games = new();
        LocText? error = null;
        try
        {
            var path = ConfigPath();
            if (!File.Exists(path)) error = new LocText("Client.Config.NotFound");
            else
            {
                var cfg = ConfigFile.Load(path);
                // Tolerate a hand-edited file: skip null entries and entries without an id, keep the first of duplicate ids.
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var skipped = 0;
                foreach (var g in cfg.Games ?? new List<GameEntry>())
                {
                    if (g is null || string.IsNullOrWhiteSpace(g.Id) || !seen.Add(g.Id)) { skipped++; continue; }
                    g.Name ??= "";
                    g.ExecutablePath ??= "";
                    games.Add(g);
                }
                if (skipped > 0) error = new LocText(skipped == 1 ? "Client.Config.Skipped.one" : "Client.Config.Skipped.other", skipped);
            }
        }
        catch (Exception ex) { error = new LocText("Client.Config.Unreadable", ex.Message); }

        return new ConfigRead(games, error);
    }

    /// <summary>UI thread only.</summary>
    private void ApplyConfig(ConfigRead read)
    {
        _games = read.Games;
        foreach (var g in read.Games) _icons.Set(g.Id, g.IconPng);
        if (read.Error != null) SetStatus(read.Error, true);
    }

    private void SetStatus(LocText? text, bool error) { _status = text; _statusIsError = error; }

    /// <summary>Applies a state change and asks the shell for a re-render. UI thread only (click handlers).</summary>
    private void Update(Action change)
    {
        _onPress();
        change();
        _invalidate();
    }

    private IEnumerable<GameEntry> Sorted()
    {
        var g = _games.AsEnumerable();
        if (_sortMode == "Name")
            return _descending ? g.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase) : g.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
        return _descending ? g.OrderByDescending(x => x.LastPlayedUtc ?? x.AddedUtc) : g.OrderBy(x => x.LastPlayedUtc ?? x.AddedUtc);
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
        Chip(w, "sort-recent", Loc.T("Library.Sort.Recent"), _sortMode == "Recent", () => Update(() => _sortMode = "Recent"));
        Chip(w, "sort-name", Loc.T("Library.Sort.Name"), _sortMode == "Name", () => Update(() => _sortMode = "Name"));
        Chip(w, "sort-dir", Loc.T(_descending ? "Client.Sort.Desc" : "Client.Sort.Asc"), false, () => Update(() => _descending = !_descending));
        w.WriteLiteral("</div></div></header>");

        w.WriteLiteral("<div class=\"ui-section-head\"><div><h2 class=\"ui-title\">" + E(Loc.T("Library.Title")) + "</h2><p class=\"ui-summary-line\">" + count + "</p></div></div>");
        ServerStrip(w);
        if (_status is not null && _status.Display.Length > 0)
            w.WriteLiteral(_statusIsError ? "<div class=\"ui-alert ui-alert--danger\">" + E(_status.Display) + "</div>" : "<p class=\"ui-note\">" + E(_status.Display) + "</p>");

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
        w.WriteLiteral("</div>");
        if (stopReason is not null) w.WriteLiteral("<p class=\"ui-hint\">" + E(stopReason.Display) + "</p>");
        w.WriteLiteral("</div></article>");
    }

    private void Play(GameEntry game)
    {
        // Runs on the UI thread inside an event handler.
        var error = _bridge.Play(game);
        Update(() => SetStatus(error ?? new LocText("Client.Status.Launching", game.Name), error != null));
    }
}
