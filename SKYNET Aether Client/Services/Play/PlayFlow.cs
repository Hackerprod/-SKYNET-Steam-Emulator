using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Screens.Admin;
using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Services.Updates;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Shell;
namespace SKYNET.Aether.Client.Services.Play;

/// <summary>
/// What PLAY and LAUNCH NOW do, the WPF launcher's play flow with the admin toggles (<c>AppConfig.Emulation</c>, <c>GcCapture</c>, <c>NetworkCapture</c>) applied. In order: the update gate
/// (a running update refuses, an unfinished install asks), a fresh read of config.json, then
/// <list type="bullet">
/// <item>not a signed-in admin, or Emulation on: the emulated launch. The relay (the server's backend modules for the game) is asked, its CA is installed once for this Windows user (Windows
/// shows its own confirmation), then the launcher starts the game through <c>--launch</c>;</item>
/// <item>admin, Emulation off, no recorder: the real Steam is asked to start the game (<c>steam://run/&lt;AppID&gt;</c>); nothing runs here, no RUNNING badge;</item>
/// <item>admin, Emulation off, a recorder on: the launcher's preflight (<c>--capture-real --preflight</c>), the warning with its confirm, then the launcher's <c>--capture-real</c> injects
/// the recorders into the real game. The injection stays in the launcher.</item>
/// </list>
/// A second press for a game whose flow is running is ignored (a second launch is a real accident). After every await the game is looked up again: a game removed meanwhile ends the flow.
/// UI thread only; the config read, the server queries, the trust store and the process work run on the pool.
/// </summary>
internal sealed class PlayFlow
{
    private readonly GameUpdates _updates;
    private readonly Modals _modals;
    private readonly IAccountView _account;
    private readonly IRelayCa _ca;
    private readonly IShellStart _shell;
    private readonly IPlayServer _server;
    private readonly LaunchBridge _bridge;
    private readonly CaptureTracker _capture;
    private readonly ConfigWriter _writer;
    private readonly Func<string, GameEntry?> _gameById;
    private readonly Func<AppConfig> _readConfig;
    private readonly Action<LocText?, bool> _setStatus;
    private readonly Action _invalidate;
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="readConfig">A fresh read of config.json on a pool thread (<see cref="ReadFreshConfig"/>): a toggle just written, or written by the WPF launcher, decides.</param>
    /// <param name="setStatus">The library's one status line (text, is an error).</param>
    public PlayFlow(GameUpdates updates, Modals modals, IAccountView account, IRelayCa ca, IShellStart shell, IPlayServer server, LaunchBridge bridge, CaptureTracker capture,
        ConfigWriter writer, Func<string, GameEntry?> gameById, Func<AppConfig> readConfig, Action<LocText?, bool> setStatus, Action invalidate)
    {
        _updates = updates;
        _modals = modals;
        _account = account;
        _ca = ca;
        _shell = shell;
        _server = server;
        _bridge = bridge;
        _capture = capture;
        _writer = writer;
        _gameById = gameById;
        _readConfig = readConfig;
        _setStatus = setStatus;
        _invalidate = invalidate;
    }

    /// <summary>The launcher's config.json read now; a missing or unreadable file gives the defaults (Emulation on: the emulated launch, never the real Steam). Pool thread.</summary>
    public static AppConfig ReadFreshConfig()
    {
        try
        {
            var path = Path.Combine(ConfigStore.RootDir, "config.json");
            return File.Exists(path) ? ConfigFile.Load(path) : new AppConfig();
        }
        catch (Exception) { return new AppConfig(); }
    }

    private bool Gone(string id) => _gameById(id) == null;

    /// <summary>True when something was started (the launcher, a capture, or the real Steam was asked); LAUNCH NOW then returns to the library.</summary>
    public async Task<bool> PlayAsync(GameEntry game)
    {
        var id = game.Id;
        if (!_running.Add(id)) return false;
        try { return await RunAsync(game); }
        finally { _running.Remove(id); }
    }

    private async Task<bool> RunAsync(GameEntry game)
    {
        var id = game.Id;
        if (!await _updates.MayPlayAsync(id, game.ExecutablePath, _modals) || Gone(id)) return false;

        var cfg = await Task.Run(_readConfig);
        if (Gone(id)) return false;
        var isAdmin = _account.CaptureAllowed();
        if (!isAdmin || cfg.Emulation) return await EmulatedAsync(game, cfg);
        if (!cfg.GcCapture && !cfg.NetworkCapture) return await RealSteamAsync(game);
        return await CaptureAsync(game, cfg);
    }

    private Task Info(string owner, string titleKey, Func<string> text) => _modals.AskAsync(owner, Modals.Info(titleKey, text));

    // ---------------------------------------------------------------- emulated

    private async Task<bool> EmulatedAsync(GameEntry game, AppConfig cfg)
    {
        var id = game.Id;
        var url = IniWriter.ResolveServerUrl(game.Ini, cfg);   // the game's own server URL wins, as in the WPF launcher (only here)
        var relay = await Task.Run(async () =>
        {
            var appId = GameAppId.Resolve(game);
            return appId == 0 ? new BackendRelayAnswer(null) : await BackendRelay.QueryAsync(_server.BackendsForAppAsync, _server.RelayInfoAsync, url, appId);
        });
        if (Gone(id)) return false;
        if (relay.Info != null) await RelayCertificateAsync(url, relay.Info, cfg);
        if (Gone(id)) return false;

        // The game's "Diagnose problems" in the fresh config decides, as the launcher's own rule does; off: the launcher gets no diagnosis argument and the client watches nothing.
        var diagnose = cfg.Games.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase)) is { } saved && saved.Ini.DiagnoseProblems;
        var error = _bridge.Play(game, diagnose);
        _setStatus(error ?? new LocText("Client.Status.Launching", game.Name), error != null);
        _invalidate();
        return error is null;
    }

    /// <summary>
    /// When the game's connections go through the relay and its CA is not trusted by this Windows user, installs it once. The once-only record is written FIRST and its outcome decides: written, then the
    /// download, the thumbprint comparison and the install (Windows asks); not written (the WPF launcher runs, or the config is busy) means no install, because the user is in the WPF flow and the record is
    /// what stops a repeated Windows prompt. Never blocks or warns: any failure just leaves the CA out and the game starts anyway.
    /// </summary>
    private async Task RelayCertificateAsync(string url, NetRelayInfo info, AppConfig cfg)
    {
        try
        {
            if (cfg.RelayCertificateAsked || info.CaThumbprint.Length == 0) return;
            if (await Task.Run(() => _ca.IsInstalled(info.CaThumbprint))) return;
            var written = await _writer.WriteAsync(c => c.RelayCertificateAsked = true, silent: true);
            if (!written.Ok) return;
            var der = await _server.RelayCaAsync(url);
            if (der != null && string.Equals(_ca.Thumbprint(der), info.CaThumbprint, StringComparison.OrdinalIgnoreCase))
                await Task.Run(() => _ca.Install(der));
        }
        catch (Exception) { /* the game starts anyway */ }
    }

    // ---------------------------------------------------------------- real Steam, no recorder

    private async Task<bool> RealSteamAsync(GameEntry game)
    {
        var id = game.Id;
        var appId = await Task.Run(() => GameAppId.Resolve(game));
        if (Gone(id)) return false;
        if (appId == 0)
        {
            await Info(id, "Play.Title", () => Loc.T("Play.NoAppId"));
            return false;
        }
        try { _shell.RunSteam(appId); }
        catch (Exception ex)
        {
            var message = ex.Message;
            await Info(id, "Play.Title", () => Loc.T("Play.SteamFailed", message));
            return false;
        }
        return true;
    }

    // ---------------------------------------------------------------- real Steam, with a recorder

    private async Task<bool> CaptureAsync(GameEntry game, AppConfig cfg)
    {
        var id = game.Id;
        if (_capture.IsBusy)
        {
            await Info(id, "Play.CaptureTitle", () => Loc.T("CapErr.Busy"));
            return false;
        }
        var pre = await _capture.PreflightAsync(id);
        if (Gone(id)) return false;
        if (pre.Refusal is { } refusal)
        {
            await Info(id, "Play.CaptureTitle", () => refusal.Display);
            return false;
        }

        var whatKey = cfg.GcCapture && cfg.NetworkCapture ? "Play.What.Both" : cfg.GcCapture ? "Play.What.Gc" : "Play.What.Net";
        var signedOut = pre.SignedOut;
        Func<string> text = () => Loc.T("Play.CaptureWarn", Loc.T(whatKey)) + (signedOut ? "\n\n" + Loc.T("Play.SignedOut") : "");
        if (!await _modals.AskAsync(id, Modals.Confirm("capture", "Play.StartTitle", text, "Play.Start", danger: true)) || Gone(id)) return false;

        var error = _capture.Start(id, game.Name, cfg.GcCapture, cfg.NetworkCapture);
        if (error != null)
        {
            await Info(id, "Play.CaptureTitle", () => error.Display);
            return false;
        }
        _setStatus(new LocText("Capture.Status.Waiting", game.Name), false);
        _invalidate();
        return true;
    }
}
