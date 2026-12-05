namespace SKYNET.Client.Models;

/// <summary>
/// Launcher-wide settings + the game library. Persisted to
/// %AppData%\SKYNET\client\config.json.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Base URL of the SKYNET server.</summary>
    public string ServerUrl { get; set; } = "http://127.0.0.1:27080/";

    /// <summary>UDP port used to auto-discover the server by broadcast.</summary>
    public int DiscoveryPort { get; set; } = 27081;

    /// <summary>When true, try broadcast discovery if the configured URL is unreachable.</summary>
    public bool AutoDiscoverServer { get; set; } = true;

    /// <summary>Stable per-machine client id sent when resolving the web session.</summary>
    public string ClientInstanceId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>When true, the window Close button hides to the tray instead of
    /// exiting the app. Exit is still available from the tray icon menu.</summary>
    public bool CloseMinimizesToTray { get; set; } = true;

    /// <summary>Interface language of the launcher: "en" or "es" (config.json: uiLanguage). Null/empty = never chosen: the first start detects it from the Windows display language and saves it. Unrelated to the per-game steam_api.ini Language.</summary>
    public string? UiLanguage { get; set; }

    /// <summary>Library sort field: "RecentlyPlayed" (default), "Name", "DateAdded", or "AppId".</summary>
    public string LibrarySortMode { get; set; } = "RecentlyPlayed";

    /// <summary>Sort direction for <see cref="LibrarySortMode"/>.</summary>
    public bool LibrarySortDescending { get; set; } = true;

    /// <summary>Admin tool (Admin tab). When false, the Play button of a library game launches it through the REAL Steam client instead of the emulator (see RealSteamCapture); with both captures below off the game just starts through the real Steam client.</summary>
    public bool Emulation { get; set; } = true;

    /// <summary>Admin tool: record the game coordinator messages of the game: with the real Steam client those of the real coordinator, with the emulator those exchanged with the SKYNET server's coordinator.</summary>
    public bool GcCapture { get; set; }

    /// <summary>Admin tool: record the network traffic of the game (sockets, decrypted TLS, and the server relay's HTTP requests and responses). Applies to an emulated and to a real-Steam launch.</summary>
    public bool NetworkCapture { get; set; }

    /// <summary>True once the launcher tried to install the relay certificate for a game whose online services the server answers (Play does it silently; the attempt is not repeated, so a declined Windows prompt does not come back on every launch).</summary>
    public bool RelayCertificateAsked { get; set; }

    /// <summary>The last launch hint the server gave per AppID (an empty hint = none), kept so the launcher behaves the same while the server is unreachable.</summary>
    public Dictionary<string, GameCompatHint> CompatHints { get; set; } = new();

    public List<GameEntry> Games { get; set; } = new();
}
