namespace SKYNET.Client.Models;

/// <summary>
/// The per-game settings written into steam_api.ini (in the game's SKYNET folder) just before launch;
/// SKYNET.Hook reads them from there.
/// </summary>
public sealed class GameIniSettings
{
    public string Language { get; set; } = Services.SteamLanguage.FromSystem();
    public string ServerUrl { get; set; } = "http://127.0.0.1:27080/";
    public bool UseActiveWebUser { get; set; } = true;

    /// <summary>"Diagnose problems": watch this game for hangs, crashes and failed server calls from the launcher and keep a small local report. Default off; an old config.json without the property reads false. Not an ini key: the hook is told nothing.</summary>
    public bool DiagnoseProblems { get; set; }

    /// <summary>"Allow SKYNET to update this Steam install": lets UPDATE change the files of an install that a Steam library owns and record it in Steam's state file (only with Steam closed). Default off; not an ini key.</summary>
    public bool AllowSteamUpdate { get; set; }

    /// <summary>With DiagnoseProblems: also write a memory dump (one per game, local only, 64 MB cap) when the game is judged hung. Default off.</summary>
    public bool DiagnoseDump { get; set; }
}
