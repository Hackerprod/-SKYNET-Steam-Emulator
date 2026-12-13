using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Shell;

// The three seams of the tray and window integration (S9). ShellLifecycle takes them as constructor parameters WITHOUT defaults: a test that forgets a fake does not compile and
// nothing can reach a real window, tray icon, mutex or event. The real ones, each the only file that names its OS API: Win32ShellWindow.cs, WinFormsTray.cs, InstanceGuard.cs.
// No drawing type and no OS API name appears in this file.

/// <summary>The client's own window, as far as the lifecycle needs it. Real: Win32ShellWindow.cs. UI thread only.</summary>
internal interface IShellWindow
{
    /// <summary>
    /// Takes the window over (it exists only once the loop pumps). <paramref name="onCloseRequested"/> runs for every close request (X, Alt+F4) and returns true when the close was
    /// cancelled (the window was hidden or the exit is under way) and false to let it go. False return: no window was found (the callback never runs; X then closes natively).
    /// </summary>
    bool Attach(Func<bool> onCloseRequested);
    void Hide();
    /// <summary>Makes the window visible and brings it to the front; restores it only when it is minimized (a maximized window stays maximized).</summary>
    void Show();
    /// <summary>The normal close path: the callback is asked again and the lifecycle lets it pass. With no window to close it ends the message loop instead, so it never does nothing.</summary>
    bool Close();
    /// <summary>The application icon of the title bar and the taskbar.</summary>
    void SetIcon();
}

/// <summary>The notification-area icon: created visible, with the menu Open / Exit. Real: WinFormsTray.cs.</summary>
internal interface ITrayIcon : IDisposable
{
    event Action OpenRequested;
    event Action ExitRequested;
    void Relabel();
    /// <summary>Takes the icon away at once (the exit started; the process lives a few seconds more).</summary>
    void Hide();
}

/// <summary>One client per user session; a second start asks the first to come forward. Real: InstanceGuard.cs.</summary>
internal interface IInstanceGuard : IDisposable
{
    bool IsFirst { get; }
    /// <summary>A second instance: asks the first to show itself (a no-op when the first cannot be reached).</summary>
    void SignalFirst();
    /// <summary>The first instance: <paramref name="onActivate"/> runs on a background thread for every signal, also one sent before this call.</summary>
    void Listen(Action onActivate);
}

/// <summary>
/// What closing, minimizing and exiting do. Close (X, Alt+F4) hides the window to the tray while the config's close-to-tray flag is on (the launcher's default), else it exits; the
/// minimize button is the plain taskbar minimize; tray Open, a double click and a second start show the window again; Exit (tray, RESET CLIENT, X with the flag off) waits for pending config writes
/// (at most <see cref="DrainCapMs"/>), then closes the window, and <see cref="Program"/> ends the update runs after the loop. A running game or capture is never touched.
/// </summary>
internal sealed class ShellLifecycle : IDisposable
{
    public const int DrainCapMs = 4000;
    public const int DrainStepMs = 50;

    private readonly IShellWindow _window;
    private readonly Func<ITrayIcon> _trayFactory;
    private readonly IInstanceGuard _guard;
    private readonly Func<int> _pendingWrites;
    private readonly Func<int, Task> _delay;
    private readonly Action<string> _log;
    private Action<Action> _post = _ => { };
    private ITrayIcon? _tray;
    private bool _closeToTray = true;   // the AppConfig default until the first clean read of config.json
    private bool _exiting;
    private bool _closeAllowed;
    private bool _disposed;
    private bool _started;

    public ShellLifecycle(IShellWindow window, Func<ITrayIcon> trayFactory, IInstanceGuard guard, Func<int> pendingWrites, Func<int, Task> delay, Action<string> log)
    {
        _window = window;
        _trayFactory = trayFactory;
        _guard = guard;
        _pendingWrites = pendingWrites;
        _delay = delay;
        _log = log;
    }

    /// <summary>True from the moment an exit was asked until the process ends.</summary>
    public bool Exiting => _exiting;

    /// <summary>
    /// Once, on the UI thread, from the shell's constructor. <paramref name="post"/> queues work for the UI thread (never inline): the window exists only after the loop pumps, so it is
    /// taken over from there, and the tray handlers, the second-instance signal and the language event all arrive through it.
    /// </summary>
    public void Start(Action<Action> post)
    {
        if (_started) return;
        _started = true;
        _post = post;
        try
        {
            _tray = _trayFactory();
            _tray.OpenRequested += () => Safe(Restore);
            _tray.ExitRequested += () => Safe(() => Exit());
        }
        catch (Exception ex) { _tray = null; _log("tray icon not created: " + ex.Message); }
        _post(() =>
        {
            if (_exiting || _disposed) return;
            if (!_window.Attach(OnClose)) _log("window not found: the close button closes the client");
            else Safe(_window.SetIcon);
        });
        _guard.Listen(() => _post(Restore));
        Loc.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>The close-to-tray flag of the last clean read of config.json (UI thread).</summary>
    public void SetCloseToTray(bool on) => _closeToTray = on;

    /// <summary>X, Alt+F4 (UI thread). True = cancelled, false = let the close happen.</summary>
    private bool OnClose()
    {
        if (_closeAllowed) return false;
        if (_exiting) return true;                      // the drain is running: neither close early nor hide
        if (_closeToTray && _tray != null) { _window.Hide(); return true; }   // no tray icon means no way back: the close exits
        Exit();
        return true;
    }

    /// <summary>
    /// Tray Exit, X with the flag off and RESET CLIENT's last step. Returns true as soon as the exit is scheduled (or already running); the window closes after the pending config writes
    /// ended or <see cref="DrainCapMs"/> passed. A close that fails after the drain is only logged: Win32ShellWindow.Close falls back to ending the loop, so it does not fail.
    /// </summary>
    public bool Exit()
    {
        if (_exiting) return true;
        _exiting = true;
        try { _tray?.Hide(); } catch (Exception ex) { _log("tray hide failed: " + ex.Message); }
        _ = DrainThenClose();
        return true;
    }

    private async Task DrainThenClose()
    {
        try
        {
            for (var waited = 0; _pendingWrites() > 0 && waited < DrainCapMs; waited += DrainStepMs)
                await _delay(DrainStepMs);
        }
        catch (Exception ex) { _log("exit drain failed: " + ex.Message); }
        _closeAllowed = true;
        try { if (!_window.Close()) _log("window close failed"); }
        catch (Exception ex) { _log("window close failed: " + ex.Message); }
    }

    /// <summary>Tray Open, double click, a second start (UI thread).</summary>
    public void Restore()
    {
        if (_exiting || _disposed) return;
        _window.Show();
    }

    private void OnLanguageChanged()   // Loc raises it on any thread, under its lock: only queue the work
    {
        _post(() => { if (!_disposed) Safe(() => _tray?.Relabel()); });
    }

    private void Safe(Action a)
    {
        try { a(); } catch (Exception ex) { _log("shell handler failed: " + ex.Message); }
    }

    /// <summary>Removes the tray icon and the language subscription. The instance guard belongs to <see cref="Program"/>, which keeps it to the very end.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Loc.LanguageChanged -= OnLanguageChanged;
        try { _tray?.Dispose(); } catch (Exception ex) { _log("tray dispose failed: " + ex.Message); }
    }
}
