using AetherUI.Primitives;
using AetherUI.Runtime;
using AetherUI.Windows.Hosting;

namespace SKYNET.Aether.Client;

internal static class Program
{
    // Own guard: never the launcher's SingleInstanceGuard name.
    private const string MutexName = @"Local\SKYNET_AetherClient_SingleInstance";

    /// <summary>The longest the exit waits for cancelled update runs to end (bounded: a run that is slower stays resumable).</summary>
    private const int CancelWaitMs = 4000;

    public static string BaseDir { get; } = AppContext.BaseDirectory;

    [STAThread]
    private static int Main()
    {
        using var mutex = new Mutex(true, MutexName, out var first);
        if (!first) return 0;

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
        ShellView? shell = null;
        var exit = WindowsUiApplication.Run(() => shell = new ShellView(icons, account, avatars, writer, stopWatcher.Token), options);
        stopWatcher.Cancel();
        // Closing the client cancels every game update and waits a few seconds for the runs to flush their journal: unlike the launcher's window, this process ends with its threads.
        shell?.CancelUpdates(CancelWaitMs);
        account.Shutdown();   // the launcher session goes offline (the server's presence timeout covers a crash)
        return exit;
    }
}
