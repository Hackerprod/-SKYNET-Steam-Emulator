using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Services.Config;
namespace SKYNET.Aether.Client.Screens.Library;

/// <summary>The icon of an executable, read off the UI thread and never waited for without an end (a dead network share can block the shell call for a long time).</summary>
internal static class IconJobs
{
    /// <summary>How long ADD and SAVE wait for an icon before going on without it.</summary>
    public const int WaitMs = 5000;

    /// <summary>Starts the extraction on the pool; an exception is "no icon" (the launcher's IconExtractor gives null for anything it cannot read).</summary>
    public static Task<byte[]?> Start(Func<string, byte[]?> extract, string exe) => Task.Run(() => { try { return extract(exe); } catch { return null; } });

    /// <summary>The finished icon, or Done = false when it did not finish within <paramref name="ms"/> (the extraction itself is left to end on its own).</summary>
    public static async Task<(bool Done, byte[]? Png)> WaitAsync(Task<byte[]?> job, int ms, Func<int, Task> delay)
    {
        if (!job.IsCompleted && await Task.WhenAny(job, delay(ms)) != job) return (false, null);
        return (true, await job);
    }
}

/// <summary>
/// ADD GAME, as the launcher's AddGame_Click: the OS file dialog, then a library entry (name = the file name without its extension, AppId = the steam_appid.txt beside the exe else 0,
/// the exe's icon), saved to config.json through <see cref="ConfigWriter"/>, and the game's settings screen opens. No wizard, no folder picker, no executable check and no duplicate check
/// (the same exe added twice is two entries, as in the launcher). The write guard (the WPF launcher is running) is checked BEFORE the dialog, so a refusal never follows a pick.
/// A pick that ends after the library was left still adds the game; its settings screen opens only when the library is the screen shown. Engine-free; every outside thing is a seam. UI thread.
/// </summary>
internal sealed class AddGame
{
    private readonly ConfigWriter _writer;
    private readonly PickGate _gate;
    private readonly Func<string, byte[]?> _extractIcon;     // pool
    private readonly Func<bool> _launcherRunning;
    private readonly Func<Task> _reloadNow;                  // the library re-reads config.json and applies it
    private readonly Action<string> _open;                   // opens the settings screen of the game
    private readonly Func<bool> _libraryShown;
    private readonly Action<LocText?, bool> _setStatus;
    private readonly Action _invalidate;
    private readonly Func<int, Task> _delay;
    private readonly Func<string, bool> _gameExists;         // the library already holds the game
    private bool _adding;

    public AddGame(ConfigWriter writer, PickGate gate, Func<string, byte[]?> extractIcon, Func<bool> launcherRunning, Func<Task> reloadNow, Func<string, bool> gameExists, Action<string> open,
        Func<bool> libraryShown, Action<LocText?, bool> setStatus, Action invalidate, Func<int, Task> delay)
    {
        _gameExists = gameExists;
        _writer = writer;
        _gate = gate;
        _extractIcon = extractIcon;
        _launcherRunning = launcherRunning;
        _reloadNow = reloadNow;
        _open = open;
        _libraryShown = libraryShown;
        _setStatus = setStatus;
        _invalidate = invalidate;
        _delay = delay;
    }

    /// <summary>A dialog is open or an add is being written: ADD GAME is dimmed.</summary>
    public bool Busy => _gate.Busy || _adding;

    public async Task RunAsync()
    {
        if (Busy) return;
        if (_launcherRunning()) { _writer.ShowOldLauncher(); _invalidate(); return; }
        var pick = await _gate.PickAsync("File.SelectExe", "File.ExeFilter");
        if (!pick.Started) return;
        if (pick.Error is not null) { _setStatus(new LocText("Client.File.PickerFailed", pick.Error), true); _invalidate(); return; }
        if (string.IsNullOrEmpty(pick.Path)) return;
        _adding = true;
        _invalidate();
        try
        {
            var path = pick.Path;
            var icon = IconJobs.Start(_extractIcon, path);
            var (_, png) = await IconJobs.WaitAsync(icon, IconJobs.WaitMs, _delay);   // not done in time: the game is added without an icon
            var entry = await Task.Run(() => Build(path, png));
            var outcome = await _writer.WriteAsync(c => { if (!c.Games.Any(g => g.Id == entry.Id)) c.Games.Add(entry); });
            if (!outcome.Ok) return;   // the shell's notice says why; nothing opens
            // A newer reload can take over ours and return before the game is in the list: by id, read again (a few times) until the library holds it.
            for (var i = 0; i < 3 && !_gameExists(entry.Id); i++) await _reloadNow();
            if (_libraryShown() && _gameExists(entry.Id)) _open(entry.Id);
        }
        finally { _adding = false; _invalidate(); }
    }

    /// <summary>The new entry (pool: reads steam_appid.txt).</summary>
    internal static GameEntry Build(string path, byte[]? icon) => new()
    {
        Name = Path.GetFileNameWithoutExtension(path),
        ExecutablePath = path,
        AppId = GameAppId.ReadSteamAppId(Path.GetDirectoryName(path)),
        IconPng = icon,
    };
}
