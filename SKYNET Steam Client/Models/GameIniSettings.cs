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
}
