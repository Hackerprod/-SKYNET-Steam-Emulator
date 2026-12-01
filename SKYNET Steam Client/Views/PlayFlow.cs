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
    public static LaunchResult? Play(Window owner, GameEntry game, WebUser? user)
    {
        var cfg = App.Store.Config;
        if (user?.IsAdmin != true || cfg.Emulation)
            return App.Launcher.Launch(game, cfg, user);

        if (!cfg.GcCapture && !cfg.NetworkCapture)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("steam://run/" + GameLauncher.ResolveAppId(game)) { UseShellExecute = true }); }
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
}
