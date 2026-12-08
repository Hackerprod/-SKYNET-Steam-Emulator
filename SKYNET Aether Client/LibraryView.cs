using System.Net;
using System.Text;
using System.Text.Json;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>The library screen: games from the launcher's config.json (read-only), sort, PLAY/STOP, one status line.</summary>
internal sealed class LibraryView : UiComponent
{
    private static readonly string[] CssFiles =
    [
        "fonts-ttf.css", "base.css", @"components\button.css", @"components\badge.css",
        @"components\card.css", @"components\type.css", "library.css",
    ];

    private readonly object _sync = new();
    private readonly GameIcons _icons;
    private readonly LaunchBridge _bridge = new();
    private readonly string _css;
    private List<GameEntry> _games = new();
    private string _sortMode = "Recent";   // "Recent" | "Name"
    private bool _descending = true;
    private string _status = "";
    private bool _statusIsError;
    private ServerStatusResult? _server;   // null until the first check ends
    private bool _checking;
    private bool _checkAgain;   // a trigger arrived while a check was running: its answer may predate the trigger

    public LibraryView(GameIcons icons)
    {
        _icons = icons;
        var sb = new StringBuilder();
        foreach (var f in CssFiles)
            sb.Append(File.ReadAllText(Path.Combine(Program.BaseDir, "css", f))).Append('\n');
        _css = sb.ToString();

        Reload();
        _bridge.RunChanged += () => Update(() => { var r = _bridge.RunningAny(); if (r != null) SetStatus($"Running: {r.Name}", false); });
        _bridge.RunEnded += (run, code) => Update(() =>
        {
            Reload();   // the launcher saves LastPlayedUtc: re-read so "Recent" is current
            if (code == 0) SetStatus($"{run.Name} exited", false);
            else SetStatus(code switch
            {
                1 => $"Launch failed (exit 1, see launcher.log)",
                2 => "The launcher does not know this game (exit 2)",
                _ => $"Launcher error (exit {code}, see launcher.log)",
            }, true);
        });
        _bridge.RunEnded += (_, _) => CheckServer();   // a launch that failed on the server is the moment the strip matters most
        CheckServer();
    }

    /// <summary>Checks the server and the signed-in user: at start, after every launcher exit and on the Check chip. No timer: every probe is a session on the server.</summary>
    private void CheckServer()
    {
        lock (_sync)
        {
            if (_checking) { _checkAgain = true; return; }
            _checking = true;
        }
        // One worker owns _checking. A trigger that arrives while it runs sets _checkAgain; the result, the "run again?"
        // decision and the end of the check are one step under the lock, so a trigger is either seen here or starts a new worker.
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var result = await ServerStatus.CheckAsync().ConfigureAwait(false);
                bool again;
                lock (_sync)
                {
                    _server = result;
                    again = _checkAgain;
                    _checkAgain = false;
                    if (!again) _checking = false;
                }
                Update(() => { });   // re-render
                if (!again) break;
            }
        });
    }

    /// <summary>config.json of the launcher (the same file the launcher we start reads).</summary>
    private static string ConfigPath() => Path.Combine(ConfigStore.RootDir, "config.json");

    /// <summary>Read-only load (ConfigStore.Load is not used: it saves a default file when none exists).</summary>
    private void Reload()
    {
        List<GameEntry> games = new();
        string? error = null;
        try
        {
            var path = ConfigPath();
            if (!File.Exists(path)) error = "config.json not found";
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
                if (skipped > 0) error = $"{skipped} config entr{(skipped == 1 ? "y" : "ies")} skipped (no id or duplicate id)";
            }
        }
        catch (Exception ex) { error = "config.json unreadable: " + ex.Message; }

        lock (_sync)
        {
            _games = games;
            foreach (var g in games) _icons.Set(g.Id, g.IconPng);
            if (error != null) SetStatus(error, true);
        }
    }

    private void SetStatus(string text, bool error) { _status = text; _statusIsError = error; }

    /// <summary>Applies a state change under the lock and asks for a re-render (the engine has no UI-thread dispatcher: see report).</summary>
    private void Update(Action change)
    {
        lock (_sync) change();
        // After the window is gone StateHasChanged throws ObjectDisposedException (component) or InvalidOperationException (host).
        try { StateHasChanged(); } catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }

    private IEnumerable<GameEntry> Sorted()
    {
        var g = _games.AsEnumerable();
        if (_sortMode == "Name")
            return _descending ? g.OrderByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase) : g.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
        return _descending ? g.OrderByDescending(x => x.LastPlayedUtc ?? x.AddedUtc) : g.OrderBy(x => x.LastPlayedUtc ?? x.AddedUtc);
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    protected override void BuildRenderTree(MarkupWriter writer)
    {
        lock (_sync)
        {
            writer.WriteLiteral("<style>" + _css + "</style>");
            writer.WriteLiteral("<body><main class=\"lib\"><div class=\"lib-head\"><div class=\"lib-title-row\"><span class=\"ui-title\">Library</span><span class=\"ui-caption\">"
                + _games.Count + (_games.Count == 1 ? " game" : " games") + "</span></div><div class=\"lib-sort\">");
            Chip(writer, "Recent", _sortMode == "Recent", () => Update(() => _sortMode = "Recent"));
            Chip(writer, "Name", _sortMode == "Name", () => Update(() => _sortMode = "Name"));
            Chip(writer, _descending ? "Desc" : "Asc", false, () => Update(() => _descending = !_descending));
            writer.WriteLiteral("</div></div>");
            ServerStrip(writer);
            writer.WriteLiteral("<p class=\"lib-status" + (_statusIsError ? " lib-status--err" : "") + "\">" + E(_status) + "</p>");

            if (_games.Count == 0)
                writer.WriteLiteral("<p class=\"lib-empty\">No games in the launcher library.</p>");
            writer.WriteLiteral("<div class=\"lib-grid\">");
            foreach (var game in Sorted()) Card(writer, game);
            writer.WriteLiteral("</div></main></body>");
        }
    }

    /// <summary>Server connection and signed-in user: a badge, one text line and a Check chip. The text says only what was checked.</summary>
    private void ServerStrip(MarkupWriter w)
    {
        string badge, tone, text;
        var s = _server;
        if (_checking || s is null) { badge = "Checking"; tone = "lib-badge-idle"; text = "Checking the server..."; }
        else
        {
            var via = s.FoundByDiscovery ? $" (found by discovery; configured: {s.ConfiguredUrl})" : "";
            switch (s.State)
            {
                case ServerState.SignedIn:
                    badge = "Online"; tone = "lib-badge-ok";
                    text = $"{s.UserName}{(s.IsAdmin ? " (admin)" : "")} on {s.Url}{via}";
                    break;
                case ServerState.NotLoggedIn:
                    badge = "Not signed in"; tone = "lib-badge-warn";
                    text = $"{s.Url} answers{via}, but nobody is signed in on the web from this machine. Sign in at {s.LoginUrl}";
                    break;
                case ServerState.NotFound:
                    badge = "Offline"; tone = "lib-badge-bad";
                    text = $"{s.Url} does not answer and no server was found by broadcast on port {s.DiscoveryPort}";
                    break;
                case ServerState.Unreachable:
                    badge = "Offline"; tone = "lib-badge-bad";
                    text = $"{s.Url} does not answer (automatic discovery is off)";
                    break;
                default:
                    badge = "Error"; tone = "lib-badge-bad";
                    text = (s.Url.Length > 0 ? s.Url + ": " : "") + (s.Detail ?? "unknown error");
                    break;
            }
        }
        w.WriteLiteral("<div class=\"lib-server\"><span class=\"ui-badge " + tone + "\">" + E(badge) + "</span><span class=\"lib-server__text\">" + E(text) + "</span>");
        Chip(w, "Check", false, () => CheckServer());
        w.WriteLiteral("</div>");
    }

    private static void Chip(MarkupWriter w, string label, bool on, Action click)
    {
        w.WriteLiteral("<button class=\"ui-chip " + (on ? "ui-chip--on" : "ui-chip--off") + "\"");
        w.WriteEventAttribute("onclick", click);   // writes the whole ' onclick="token"' attribute
        w.WriteLiteral(">" + E(label) + "</button>");
    }

    private void Card(MarkupWriter w, GameEntry game)
    {
        var run = _bridge.Get(game.Id);
        var running = run != null;
        w.WriteLiteral("<div class=\"ui-card lib-card\"><div class=\"lib-card__row\">");
        if (game.IconPng is { Length: > 0 })
            w.WriteLiteral("<img class=\"lib-card__icon\" src=\"" + GameIcons.Scheme + E(game.Id) + "\" width=\"48\" height=\"48\">");
        else
            w.WriteLiteral("<div class=\"lib-card__initial\">" + E(game.Name.Length > 0 ? game.Name[..1].ToUpperInvariant() : "?") + "</div>");
        w.WriteLiteral("<div class=\"lib-card__text\"><div class=\"lib-card__name\">" + E(game.Name) + "</div><div class=\"lib-card__sub\">AppId " + game.AppId + "</div></div>");
        if (running) w.WriteLiteral("<span class=\"ui-badge lib-badge-running\">Running</span>");
        w.WriteLiteral("</div><div class=\"lib-card__actions\">");

        var stopReason = running ? LaunchBridge.StopUnavailableReason(run!) : null;
        if (!running)
        {
            w.WriteLiteral("<button class=\"ui-btn ui-btn--primary ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => Play(game)));
            w.WriteLiteral(">Play</button>");
        }
        else if (stopReason is null)
        {
            w.WriteLiteral("<button class=\"ui-btn ui-btn--danger ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => _bridge.Stop(run!)));
            w.WriteLiteral(">Stop</button>");
        }
        else
        {
            w.WriteLiteral("<button class=\"ui-btn ui-btn--danger ui-btn--md ui-btn--dims\" disabled>Stop</button>");
        }
        w.WriteLiteral("</div>");
        if (stopReason is not null) w.WriteLiteral("<div class=\"lib-card__note\">" + E(stopReason) + "</div>");
        w.WriteLiteral("</div>");
    }

    private void Play(GameEntry game)
    {
        // Runs on the UI thread inside an event handler; the lock is not held there.
        var error = _bridge.Play(game);
        Update(() => SetStatus(error ?? $"Launching {game.Name}...", error != null));
    }
}
