using System.Drawing;
using System.Windows.Forms;

namespace SKYNET.Client.Services;

/// <summary>System tray icon with Open/Restore and Exit actions.</summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripItem _open, _exit;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public TrayIconService()
    {
        var menu = new ContextMenuStrip();
        _open = menu.Items.Add(Loc.T("Tray.Open"), null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        _exit = menu.Items.Add(Loc.T("Tray.Exit"), null, (_, _) => ExitRequested?.Invoke());

        _icon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "SKYNET",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
        Loc.LanguageChanged += OnLanguageChanged;
    }

    // The menu is built once, so it is relabelled when the language changes. Loc raises the event under its lock and on any thread: only queue the work.
    private void OnLanguageChanged()
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null || d.HasShutdownStarted) return;
        try { d.BeginInvoke(new Action(Relabel)); } catch (Exception) { /* shutting down */ }
    }

    private void Relabel()
    {
        if (_disposed) return;
        _open.Text = Loc.T("Tray.Open");
        _exit.Text = Loc.T("Tray.Exit");
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var path = System.Reflection.Assembly.GetExecutingAssembly().Location;
            return Icon.ExtractAssociatedIcon(path) ?? SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
