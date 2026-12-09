using AetherUI.Primitives;
using AetherUI.Runtime;
using AetherUI.Windows.Hosting;

using SKYNET.Aether.Client.Platform;
using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Shell;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client;

internal static class Program
{
    // Own guard names: never the launcher's SingleInstanceGuard name.
    private const string MutexName = @"Local\SKYNET_AetherClient_SingleInstance";
    private const string ActivateName = @"Local\SKYNET_AetherClient_Activate";

    /// <summary>The longest the exit waits for cancelled update runs to end (bounded: a run that is slower stays resumable).</summary>
    private const int CancelWaitMs = 4000;

    public static string BaseDir { get; } = AppContext.BaseDirectory;

    [STAThread]
    private static int Main()
    {
        // The guard is held to the very end (a new instance must not start while the update journals flush).
        using var guard = new InstanceGuard(MutexName, ActivateName);
        if (!guard.IsFirst) { guard.SignalFirst(); return 0; }

        Lang.Init();
        var icons = new GameIcons();
        var avatars = new AvatarImages();
        var account = new Account(avatars);
        var writer = new ConfigWriter();
        using var stopWatcher = new CancellationTokenSource();
        var options = new UiHostOptions
        {
            Title = SKYNET.Client.Services.Loc.T("Client.WindowTitle"),
            Width = 1100,
            Height = 720,
            MinimumWidth = 420,
            MinimumHeight = 320,
            ClearColor = new ColorRgba(0.039f, 0.039f, 0.039f, 1f),
            ImageResolver = new ImageResourceResolver(new ImageLoaders(new AssetImages(), icons, avatars)),
            CssDiagnosticSink = CssLog.CreateSink(),
            FontResolver = url =>
            {
                var rel = url.TrimStart('/').Replace('/', '\\');
                var path = Path.GetFullPath(Path.Combine(BaseDir, rel));
                return path.StartsWith(BaseDir, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                    ? File.ReadAllBytes(path) : null;
            },
        };
        var lifecycle = new ShellLifecycle(new Win32ShellWindow(), () => new WinFormsTray(), guard, () => writer.Pending, ms => Task.Delay(ms), Log);
        ShellView? shell = null;
        try
        {
            var exit = WindowsUiApplication.Run(() => shell = new ShellView(icons, account, avatars, writer, lifecycle, stopWatcher.Token), options);
            stopWatcher.Cancel();
            // Closing the client cancels every game update and waits a few seconds for the runs to flush their journal: unlike the launcher's window, this process ends with its threads.
            shell?.CancelUpdates(CancelWaitMs);
            account.Shutdown();   // the launcher session goes offline (the server's presence timeout covers a crash)
            return exit;
        }
        finally { lifecycle.Dispose(); }   // also after a fatal UI exception: no ghost tray icon
    }

    /// <summary>One line of the shell's rare failures (tray, window, exit) in the client log; never throws.</summary>
    private static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(SKYNET.Client.Services.ConfigStore.RootDir);
            File.AppendAllText(CssLog.FilePath, $"{DateTimeOffset.Now:HH:mm:ss.fff}  shell  {line}{Environment.NewLine}");
        }
        catch { /* a log must never break the exit */ }
    }
}
