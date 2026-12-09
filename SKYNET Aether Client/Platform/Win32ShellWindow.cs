using System.Runtime.InteropServices;
using System.Text;

using SKYNET.Aether.Client.Shell;
namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// Real <see cref="IShellWindow"/>, TODAY ONLY: the AetherUI engine gives no window handle (H1), no cancelable close (H2) and no hide / show / restore / activate / icon (H3), so this file finds the
/// engine's window on the UI thread by its class name and subclasses it. When the engine offers those, only this file's body changes. It is the only file that names user32 for the window and the
/// engine's class name. Never created by a test. UI thread only.
/// </summary>
internal sealed class Win32ShellWindow : IShellWindow
{
    private const string EngineWindowClass = "AetherUI.NativeWindow.1";
    private const int GWLP_WNDPROC = -4;
    private const uint WM_CLOSE = 0x0010, WM_NCDESTROY = 0x0082, WM_SETICON = 0x0080;
    private const int SW_HIDE = 0, SW_SHOW = 5, SW_RESTORE = 9;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
    private static readonly IntPtr HWND_TOPMOST = new(-1), HWND_NOTOPMOST = new(-2);

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    private IntPtr _hwnd;
    private IntPtr _oldProc;
    private WndProc? _proc;           // kept alive for as long as the window is subclassed
    private Func<bool>? _onClose;

    public bool Attach(Func<bool> onCloseRequested)
    {
        _onClose = onCloseRequested;
        var found = IntPtr.Zero;
        var name = new StringBuilder(64);
        EnumThreadWindows(GetCurrentThreadId(), (h, _) =>
        {
            name.Clear();
            if (GetClassName(h, name, name.Capacity) > 0 && name.ToString() == EngineWindowClass) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        if (found == IntPtr.Zero) return false;
        _hwnd = found;
        _proc = WindowProc;
        _oldProc = SetWindowLongPtr(found, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_proc));
        return _oldProc != IntPtr.Zero;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLOSE && _onClose != null)
        {
            bool cancelled;
            try { cancelled = _onClose(); } catch (Exception) { cancelled = false; }
            if (cancelled) return IntPtr.Zero;
        }
        var result = CallWindowProc(_oldProc, hwnd, msg, wParam, lParam);
        if (msg == WM_NCDESTROY)
        {
            SetWindowLongPtr(hwnd, GWLP_WNDPROC, _oldProc);
            _hwnd = IntPtr.Zero;
        }
        return result;
    }

    public void Hide()
    {
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
    }

    public void Show()
    {
        if (_hwnd == IntPtr.Zero) return;
        // Restore only a minimized window (it returns to its maximized or normal state); a hidden one is just shown. A visible maximized window is never un-maximized.
        if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_RESTORE);
        else if (!IsWindowVisible(_hwnd)) ShowWindow(_hwnd, SW_SHOW);
        // The launcher's raise: a topmost toggle, then the foreground.
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        SetWindowPos(_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        SetForegroundWindow(_hwnd);
    }

    public bool Close()
    {
        // The normal path: the subclass lets WM_CLOSE pass, the engine destroys the window and the loop ends.
        if (_hwnd != IntPtr.Zero && PostMessage(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) return true;
        PostQuitMessage(0);   // no window (not found, already gone, or the post failed): end the loop, Program's after-loop code runs
        return true;
    }

    public void SetIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        SendMessage(_hwnd, WM_SETICON, IntPtr.Zero, AppIcons.Small.Handle);   // ICON_SMALL: title bar
        SendMessage(_hwnd, WM_SETICON, new IntPtr(1), AppIcons.Big.Handle);   // ICON_BIG: Alt+Tab, taskbar
    }

    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumProc proc, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")] private static extern IntPtr CallWindowProc(IntPtr proc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
}
