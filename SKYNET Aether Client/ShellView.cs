using System.Text;
using AetherUI.Runtime;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

/// <summary>
/// The window's root: the shared CSS, the top navigation and the active screen. Only screens that exist are in the navigation
/// (Library and Stats); the screen is chosen by the nav chips and kept in memory only.
/// </summary>
internal sealed class ShellView : UiComponent
{
    private static readonly string[] CssFiles =
    [
        "fonts-ttf.css", "base.css", @"components\button.css", @"components\badge.css",
        @"components\card.css", @"components\type.css", "library.css", "shell.css",
    ];

    private enum Screen { Library, Stats }

    private readonly string _css;
    private readonly LibraryScreen _library;
    private volatile Screen _screen = Screen.Library;

    public ShellView(GameIcons icons)
    {
        var sb = new StringBuilder();
        foreach (var f in CssFiles)
            sb.Append(File.ReadAllText(Path.Combine(Program.BaseDir, "css", f))).Append('\n');
        _css = sb.ToString();
        _library = new LibraryScreen(icons, Invalidate);
    }

    /// <summary>Asks for a re-render (the engine has no UI-thread dispatcher at this pin: see report).</summary>
    private void Invalidate()
    {
        // After the window is gone StateHasChanged throws ObjectDisposedException (component) or InvalidOperationException (host).
        try { StateHasChanged(); } catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }

    protected override void BuildRenderTree(MarkupWriter writer)
    {
        writer.WriteLiteral("<style>" + _css + "</style><body><nav class=\"shell-nav\"><span class=\"shell-brand\">SKYNET</span>");
        LibraryScreen.Chip(writer, Loc.T("Nav.Dashboard"), _screen == Screen.Library, () => Show(Screen.Library));
        LibraryScreen.Chip(writer, Loc.T("Nav.Stats"), _screen == Screen.Stats, () => Show(Screen.Stats));
        writer.WriteLiteral("</nav>");
        if (_screen == Screen.Stats)
            writer.WriteLiteral("<main class=\"stats\"><span class=\"ui-title\">" + System.Net.WebUtility.HtmlEncode(Loc.T("Stats.Title"))
                + "</span><p class=\"lib-empty\">" + System.Net.WebUtility.HtmlEncode(Loc.T("Stats.Text")) + "</p></main>");
        else
            _library.Render(writer);
        writer.WriteLiteral("</body>");
    }

    private void Show(Screen screen)
    {
        _screen = screen;
        Invalidate();
    }
}
