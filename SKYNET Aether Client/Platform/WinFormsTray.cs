using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Shell;
namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// Real <see cref="ITrayIcon"/>: a NotifyIcon with the launcher's menu (Open, separator, Exit; tooltip SKYNET; double click opens). The only file that names NotifyIcon. Created on the UI
/// thread, whose message loop (the engine's) pumps the icon's hidden window. Never created by a test.
/// </summary>
internal sealed class WinFormsTray : ITrayIcon
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripItem _open, _exit;

    public event Action? OpenRequested;
    public event Action? ExitRequested;

    public WinFormsTray()
    {
        WindowsFormsSynchronizationContext.AutoInstall = false;   // the engine's UI context stays the current one
        var menu = new ContextMenuStrip();
        _open = menu.Items.Add(Loc.T("Tray.Open"), null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add(new ToolStripSeparator());
        _exit = menu.Items.Add(Loc.T("Tray.Exit"), null, (_, _) => ExitRequested?.Invoke());
        _icon = new NotifyIcon { Icon = AppIcons.Small, Text = "SKYNET", ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => OpenRequested?.Invoke();
    }

    public void Relabel()
    {
        _open.Text = Loc.T("Tray.Open");
        _exit.Text = Loc.T("Tray.Exit");
    }

    public void Hide() => _icon.Visible = false;

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();   // the shared icons stay: the window still uses them
    }
}

/// <summary>
/// The application icon at the sizes the shell asks for (small: title bar and tray, big: Alt+Tab and taskbar), taken from the exe's own icon resource (the csproj's ApplicationIcon) at exactly
/// those sizes; the 32 px associated icon or the generic one when that fails. Loaded once and kept for the process: WM_SETICON does not copy the icon.
/// </summary>
internal static class AppIcons
{
    private static Icon? _small, _big;

    public static Icon Small => _small ??= Load(GetSystemMetrics(49));   // SM_CXSMICON
    public static Icon Big => _big ??= Load(GetSystemMetrics(11));       // SM_CXICON

    private static Icon Load(int size)
    {
        var path = Environment.ProcessPath;
        try
        {
            if (path != null && size > 0)
            {
                var handles = new IntPtr[1];
                if (PrivateExtractIcons(path, 0, size, size, handles, null, 1, 0) == 1 && handles[0] != IntPtr.Zero)
                {
                    return Icon.FromHandle(handles[0]);   // the handle lives as long as the process (the window and the tray use it)
                }
            }
            if (path != null && Icon.ExtractAssociatedIcon(path) is { } assoc) return assoc;
        }
        catch (Exception) { /* fall through */ }
        return SystemIcons.Application;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[]? ids, uint count, uint flags);}
