using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Shell;
namespace SKYNET.Aether.Client.Services.Config;

/// <param name="Failed">The read did not work: <c>Error</c> is why, and nothing else of the record is meaningful (the screen keeps its last good data).</param>
/// <param name="Missing">config.json did not exist for the whole retry: not a clean read either (the file may be mid-replace or deleted), so the screen keeps the games, the sort,
/// the capture fields and the running updates of the last good read; <c>Error</c> is the "not found" line.</param>
/// <param name="Error">With a good read: a note about the file (entries skipped).</param>
/// <param name="Stamp">config.json's stamp taken just before the read.</param>
/// <param name="Emulation">The capture card's three fields.</param>
/// <param name="CloseToTray">The launcher's close-to-tray flag (the shell hides the window on close while it is on).</param>
internal sealed record ConfigRead(bool Failed, List<GameEntry> Games, LocText? Error, string SortMode, bool Descending, (long, long) Stamp, bool Emulation = true, bool Gc = false, bool Net = false, bool Missing = false, bool CloseToTray = true);

/// <summary>The form of Options: a typed read of the config, or why it could not be read.</summary>
internal sealed record AppRead(AppConfig? Config, LocText? Error);

/// <summary>
/// Read-only loads of the launcher's config.json (ConfigStore.Load is not used: it saves a default file when none exists). No screen state and no engine types: callable from any
/// thread. An IOException or a vanished file (the instant of a launcher's File.Replace) is retried once after <c>retryMs</c> (about 50 ms) before it is reported.
/// </summary>
internal static class ConfigReader
{
    private static readonly string[] SortModes = { "RecentlyPlayed", "Name", "DateAdded", "AppId" };

    private static string DefaultPath() => Path.Combine(ConfigStore.RootDir, "config.json");

    /// <summary>The library's read: games (hand-edited entries tolerated), sort and capture fields. A file that stays missing is <see cref="ConfigRead.Missing"/>.</summary>
    public static ConfigRead ReadLibrary(string? path = null, int retryMs = 50)
    {
        var stamp = ConfigStore.Stamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                path ??= DefaultPath();
                if (!File.Exists(path))
                {
                    if (attempt == 0) { Thread.Sleep(retryMs); continue; }
                    return new ConfigRead(false, new List<GameEntry>(), new LocText("Client.Config.NotFound"), "RecentlyPlayed", true, stamp, Missing: true);
                }
                var cfg = ConfigFile.Load(path);
                // Tolerate a hand-edited file: skip null entries and entries without an id, keep the first of duplicate ids.
                var games = new List<GameEntry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var skipped = 0;
                foreach (var g in cfg.Games ?? new List<GameEntry>())
                {
                    if (g is null || string.IsNullOrWhiteSpace(g.Id) || !seen.Add(g.Id)) { skipped++; continue; }
                    g.Name ??= "";
                    g.ExecutablePath ??= "";
                    games.Add(g);
                }
                var note = skipped == 0 ? null : new LocText(skipped == 1 ? "Client.Config.Skipped.one" : "Client.Config.Skipped.other", skipped);
                var mode = SortModes.Contains(cfg.LibrarySortMode) ? cfg.LibrarySortMode : "RecentlyPlayed";   // unknown value = recently played, as the launcher
                return new ConfigRead(false, games, note, mode, cfg.LibrarySortDescending, stamp, cfg.Emulation, cfg.GcCapture, cfg.NetworkCapture, CloseToTray: cfg.CloseMinimizesToTray);
            }
            catch (IOException) when (attempt == 0) { Thread.Sleep(retryMs); }
            catch (Exception ex)
            {
                return new ConfigRead(true, new List<GameEntry>(), new LocText("Client.Config.Unreadable", ex.Message + " [" + ConfigStore.RootDir + "]"), "RecentlyPlayed", true, stamp);
            }
        }
    }

    /// <summary>Options' read: the whole config with the same retry. A file that stays missing is the defaults (a first run can set the server URL); unreadable is an error and no form.</summary>
    public static AppRead ReadApp(string? path = null, int retryMs = 50)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                path ??= DefaultPath();
                if (!File.Exists(path))
                {
                    if (attempt == 0) { Thread.Sleep(retryMs); continue; }
                    return new AppRead(new AppConfig(), null);
                }
                return new AppRead(ConfigFile.Load(path), null);
            }
            catch (IOException) when (attempt == 0) { Thread.Sleep(retryMs); }
            catch (Exception ex)
            {
                return new AppRead(null, new LocText("Client.Config.Unreadable", ex.Message + " [" + ConfigStore.RootDir + "]"));
            }
        }
    }
}
