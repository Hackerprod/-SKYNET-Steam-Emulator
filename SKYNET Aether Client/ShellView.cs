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
    private Screen _screen = Screen.Library;   // UI thread only

    public ShellView(GameIcons icons)
    {
        var sb = new StringBuilder();
        foreach (var f in CssFiles)
            sb.Append(File.ReadAllText(Path.Combine(Program.BaseDir, "css", f))).Append('\n');
        _css = sb.ToString();

        // The engine installs its UI dispatcher as the synchronization context of the window thread before it creates this view.
        // Posting through it queues the work for the UI thread (never inline) and, once the window is gone, drops it.
        var ui = SynchronizationContext.Current ?? throw new InvalidOperationException("The window thread has no UI synchronization context.");
        _library = new LibraryScreen(icons, StateHasChanged, work => ui.Post(_ => work(), null));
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
        StateHasChanged();
    }
}
