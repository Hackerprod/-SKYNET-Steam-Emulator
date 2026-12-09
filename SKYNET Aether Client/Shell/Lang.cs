using System.Globalization;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Shell;

/// <summary>
/// Interface language, resolved the way the launcher does at start-up: the built-in English and Spanish tables plus the drop-in packs
/// of the LAUNCHER's <c>languages</c> folder (the client ships none), then the language stored in config.json (<c>uiLanguage</c>), else the
/// Windows display language. This class only reads: a never-chosen language is applied in memory
/// and, when config.json exists with an empty <c>uiLanguage</c>, <see cref="DetectedToSave"/> carries the detected code for the shell to store (the
/// launcher does the same at its first start); the client never creates config.json for it.
/// </summary>
internal static class Lang
{
    /// <summary>The detected language code to store once (config.json exists, <c>uiLanguage</c> empty), else null.</summary>
    public static string? DetectedToSave { get; private set; }

    public static void Init()
    {
        var launcher = ProcessRunner.Find();
        if (launcher is not null)
            Loc.LoadDropIns(Path.Combine(Path.GetDirectoryName(launcher)!, "languages"), Log);

        string? stored = null;
        try
        {
            var path = Path.Combine(ConfigStore.RootDir, "config.json");
            if (File.Exists(path))
            {
                stored = ConfigFile.Load(path).UiLanguage;
                if (string.IsNullOrWhiteSpace(stored)) DetectedToSave = Loc.Detect(CultureInfo.CurrentUICulture);
            }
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
