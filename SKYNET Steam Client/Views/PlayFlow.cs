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
        if (user?.IsAdmin != true || cfg.Emulation)
        {
            // One query per launch, off the UI thread; the certificate question and the launch both use its answer.
            var appId = GameLauncher.ResolveAppId(game);
            var url = IniWriter.ResolveServerUrl(game.Ini, cfg);
            var relay = appId == 0 ? new GameLauncher.BackendRelayAnswer(null) : await GameLauncher.QueryBackendRelayAsync(url, appId);
            try { await AskRelayCertificateAsync(owner, url, relay.Info, cfg); }
            catch (Exception ex) { Dialog.Info(owner, "Relay certificate", "The relay certificate question failed: " + ex.Message + "\n\nThe game starts anyway."); }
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
    /// When the server answers online services of this game through its relay and the relay certificate is not trusted by this Windows user, asks once whether to install it. Whatever the
    /// answer (or a failure) the game is launched afterwards through the relay: clients that validate through the Windows store are covered by the hook alone. Never asks without a module for the game.
    /// </summary>
    private static async Task AskRelayCertificateAsync(Window owner, string url, NetRelayInfo? info, AppConfig cfg)
    {
        if (cfg.RelayCertificateAsked) return;
        if (info == null || info.CaThumbprint.Length == 0 || NetRelayCa.IsInstalled(info.CaThumbprint)) return;

        cfg.RelayCertificateAsked = true;
        App.Store.Save();
        var message = "The online services of this game are answered by your SKYNET server. The game's connections go through the server's relay, which needs its certificate to be trusted by this Windows user " +
                      "(Windows asks you to confirm). A game that runs as another or an elevated user looks at a different store and does not trust it.\n\n" +
                      "The server stores the relayed traffic in its capture folder. Trusting this certificate lets the server read the TLS traffic of this Windows user, so install it only for a server you run yourself.\n\n" +
                      "Install the relay certificate for this Windows user? The game starts either way; without it, encrypted connections of some games can fail.";
        if (!Dialog.Confirm(owner, "Relay certificate", message, "INSTALL", cancelIsDefault: true)) return;

        string? problem = null;
        var der = await App.Server.GetNetRelayCaAsync(url);
        if (der == null) problem = "The relay certificate could not be downloaded from the server.";
        else if (!string.Equals(NetRelayCa.Thumbprint(der), info.CaThumbprint, StringComparison.OrdinalIgnoreCase)) problem = "The relay certificate does not match the thumbprint the server reports; it was not installed.";
        else
        {
            try { NetRelayCa.Install(der); }
            catch (Exception ex) { problem = "The relay certificate was not installed: " + ex.Message; }
        }
        if (problem != null) Dialog.Info(owner, "Relay certificate", problem + "\n\nThe game starts anyway; encrypted connections that need the relay certificate may fail.");
    }
}
