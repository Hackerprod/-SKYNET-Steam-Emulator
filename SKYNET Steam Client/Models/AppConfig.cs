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

    /// <summary>Library sort field: "RecentlyPlayed" (default), "Name", "DateAdded", or "AppId".</summary>
    public string LibrarySortMode { get; set; } = "RecentlyPlayed";

    /// <summary>Sort direction for <see cref="LibrarySortMode"/>.</summary>
    public bool LibrarySortDescending { get; set; } = true;

    /// <summary>Admin tool: games launched from this client by an admin account record their network traffic into Captures\network (see IniWriter, [Capture]).</summary>
    public bool NetworkCapture { get; set; }

    public List<GameEntry> Games { get; set; } = new();
}
