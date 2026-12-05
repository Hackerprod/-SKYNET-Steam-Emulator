using System.Windows;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Client.Views;

/// <summary>
/// What the Play button of a library game does, with the admin toggles of the Admin tab (AppConfig.Emulation / GcCapture / NetworkCapture) applied.
/// Emulation on, or any other account than an admin: the emulated launch (GameLauncher; both capture toggles are applied there). Emulation off: the game is started through the
/// real Steam client; with a recorder on it is injected with the recorders the toggles choose (RealSteamCapture), after the confirmation that the injection can be detected by Valve Anti-Cheat, with both off it starts without any hook.
/// </summary>
public static class PlayFlow
{
    /// <summary>
    /// The emulated launch result, or null when no emulated process was started: the real-Steam launch was requested, or it was refused or cancelled (the user was told).
    /// </summary>
    public static async Task<LaunchResult?> PlayAsync(Window owner, GameEntry game, WebUser? user)
    {
        var cfg = App.Store.Config;
        // A half-applied update is a warning, never a wall: the player decides, and UPDATE in the game's settings finishes it.
        var unfinished = SKYNET.Client.Services.Updates.InstallRecord.UnfinishedMessage(game.ExecutablePath);
        if (unfinished != null && !Dialog.Confirm(owner, "Unfinished update", unfinished, "LAUNCH ANYWAY", cancelIsDefault: true)) return null;
        if (user?.IsAdmin != true || cfg.Emulation)
        {
            // One query per launch, off the UI thread; the certificate step and the launch both use its answer.
            var appId = GameLauncher.ResolveAppId(game);
            var url = IniWriter.ResolveServerUrl(game.Ini, cfg);
            var relay = appId == 0 ? new GameLauncher.BackendRelayAnswer(null) : await GameLauncher.QueryBackendRelayAsync(url, appId);
            if (relay.Info != null) await InstallRelayCertificateAsync(url, relay.Info, cfg);
            return App.Launcher.Launch(game, cfg, user, backendRelay: relay);
        }

        if (!cfg.GcCapture && !cfg.NetworkCapture)
        {
            var realAppId = GameLauncher.ResolveAppId(game);
            if (realAppId == 0) { Dialog.Info(owner, "Play", "The game has no AppID, so Steam cannot be asked to start it."); return null; }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("steam://run/" + realAppId) { UseShellExecute = true }); }
            catch (Exception ex) { Dialog.Info(owner, "Play", "Steam could not be asked to start the game: " + ex.Message); }
            return null;
        }
        var refusal = App.RealCapture.Preflight(game);
        if (refusal != null) { Dialog.Info(owner, "Capture", refusal); return null; }

        var what = cfg.GcCapture && cfg.NetworkCapture ? "the game coordinator messages and the network traffic" : cfg.GcCapture ? "the game coordinator messages" : "the network traffic";
        var message = "This starts the game with the REAL Steam and attaches a recording component to the game process. " +
                      "Launching a game with an injected component can be detected by Valve Anti-Cheat and may get this Steam account banned: use an account you accept that risk for.\n\n" +
                      "The capture records " + what + " of this account (account id, friends, party and lobby data, inventory, tokens and similar). " +
                      "It is sent to the SKYNET server and stored there; share it only with the developer.\n\nContinue?";
        if (RealSteamCapture.SteamLooksSignedOut()) message += "\n\nSteam does not appear to be signed in.";
        if (!Dialog.Confirm(owner, "Start capture", message, "START", cancelIsDefault: true)) return null;

        var error = App.RealCapture.Start(game, cfg.GcCapture, cfg.NetworkCapture);
        if (error != null) Dialog.Info(owner, "Capture", error);
        return null;
    }

    /// <summary>
    /// When the game's connections go through the relay and its CA is not trusted by this Windows user, installs it (Windows asks its own confirmation). The attempt is recorded first and made once, so a
    /// declined confirmation does not come back on every launch. Never blocks or warns: any failure just leaves the CA out and the game starts anyway.
    /// </summary>
    private static async Task InstallRelayCertificateAsync(string url, NetRelayInfo info, AppConfig cfg)
    {
        try
        {
            if (cfg.RelayCertificateAsked || info.CaThumbprint.Length == 0 || NetRelayCa.IsInstalled(info.CaThumbprint)) return;
            cfg.RelayCertificateAsked = true;
            App.Store.Save();
            var der = await App.Server.GetNetRelayCaAsync(url);
            if (der != null && string.Equals(NetRelayCa.Thumbprint(der), info.CaThumbprint, StringComparison.OrdinalIgnoreCase)) NetRelayCa.Install(der);
        }
        catch { }
    }
}
