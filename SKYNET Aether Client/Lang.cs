using System.Globalization;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>
/// Interface language, resolved the way the launcher does at start-up: the built-in English and Spanish tables plus the drop-in packs
/// of the LAUNCHER's <c>languages</c> folder (the client ships none), then the language stored in config.json (<c>uiLanguage</c>), else the
/// Windows display language. Read-only: a never-chosen language is detected in memory and not saved (this client does not write the config).
/// </summary>
internal static class Lang
{
    public static void Init()
    {
        var launcher = LaunchBridge.FindLauncher();
        if (launcher is not null)
            Loc.LoadDropIns(Path.Combine(Path.GetDirectoryName(launcher)!, "languages"), Log);

        string? stored = null;
        try
        {
            var path = Path.Combine(ConfigStore.RootDir, "config.json");
            if (File.Exists(path)) stored = ConfigFile.Load(path).UiLanguage;
        }
        catch { /* an unreadable config: the library screen reports it; the language falls back to the system one */ }

        Loc.SetLanguage(string.IsNullOrWhiteSpace(stored) ? CultureInfo.CurrentUICulture.Name : stored);
    }

    private static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.RootDir);
            File.AppendAllText(CssLog.FilePath, $"{DateTimeOffset.Now:HH:mm:ss.fff}  lang  {line}{Environment.NewLine}");
        }
        catch { /* a log line must never break start-up */ }
    }
}
