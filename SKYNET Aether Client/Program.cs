using AetherUI.Primitives;
using AetherUI.Runtime;
using AetherUI.Windows.Hosting;

namespace SKYNET.Aether.Client;

internal static class Program
{
    // Own guard: never the launcher's SingleInstanceGuard name.
    private const string MutexName = @"Local\SKYNET_AetherClient_SingleInstance";

    public static string BaseDir { get; } = AppContext.BaseDirectory;

    [STAThread]
    private static int Main()
    {
        using var mutex = new Mutex(true, MutexName, out var first);
        if (!first) return 0;

        Lang.Init();
        var icons = new GameIcons();
        var options = new UiHostOptions
        {
            Title = SKYNET.Client.Services.Loc.T("Client.WindowTitle"),
            Width = 1100,
            Height = 720,
            MinimumWidth = 420,
            MinimumHeight = 320,
            ClearColor = new ColorRgba(0.039f, 0.039f, 0.039f, 1f),
            ImageResolver = new ImageResourceResolver(new ImageLoaders(new AssetImages(), icons)),
            CssDiagnosticSink = CssLog.CreateSink(),
            FontResolver = url =>
            {
                var rel = url.TrimStart('/').Replace('/', '\\');
                var path = Path.GetFullPath(Path.Combine(BaseDir, rel));
                return path.StartsWith(BaseDir, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                    ? File.ReadAllBytes(path) : null;
            },
        };
        return WindowsUiApplication.Run(() => new ShellView(icons), options);
    }
}
