using System.Globalization;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Dialogs.Options;

/// <summary>
/// The Options screen's logic (the markup is <c>OptionsScreenView.cs</c>; no engine types here): the WPF launcher's Options window as a screen of the shell. The server URL (with DETECT), the
/// discovery port, auto-discover, the tray flag and RESET CLIENT; the interface language is not repeated here (the header language menu is the setting, live and stored at once).
/// <para>
/// The form holds its own copy of the values, read from config.json when the screen opens (a typed read with the same 50 ms retry as the library's): the config poll and the library's reloads never
/// touch it. SAVE writes the four fields as absolute values through <see cref="ConfigWriter"/>; a refused or failed write keeps the form and the shell's notice says why. Everything the screen
/// reaches outside itself is a seam (the read, the discovery, the reset, the window close, what a successful save triggers), so a test never broadcasts, deletes or closes anything real.
/// Threading: UI thread only; the awaits resume there; reads, discovery and the delete run on the pool.
/// </para>
/// </summary>
internal sealed partial class OptionsScreen
{
    /// <summary>The discovery port the launcher uses when the text is not a number.</summary>
    internal const int DefaultDiscoveryPort = 27081;

    private const string Owner = "options";

    private readonly ConfigWriter _writer;
    private readonly Modals _modals;
    private readonly Func<AppRead> _read;                              // pool: the typed config read
    private readonly Func<int, string?> _discover;                     // pool: the discovery broadcast on this port (bound in ShellView)
    private readonly Func<bool> _launcherRunning;                      // the write guard (the WPF launcher's mutex)
    private readonly Func<bool, IReadOnlyList<ResetLine>> _reset;      // pool: the delete (remove the configuration too?)
    private readonly Func<bool> _closeWindow;                          // asks the window to close; false = it could not
    private readonly Action<bool> _saved;                              // a write worked (the URL changed?): the shell refreshes the server check and the session, then leaves
    private readonly Action _leave;                                    // CANCEL: back to the library
    private readonly Action _invalidate;

    private bool _open;
    private int _loadSeq;
    private bool _loaded;
    private LocText? _loadError;
    private string _url = "", _port = "";
    private bool _auto, _tray;
    private string _loadedUrl = "";        // the URL the file had when the form opened: a different saved URL means the session must move to the new server
    private string? _detectKey;
    private object? _detectArg;
    private bool _detecting;
    private int _detectSeq;
    private bool _saving;
    private bool _resetting;
    private bool _closeFailed;

    public OptionsScreen(ConfigWriter writer, Modals modals, Func<AppRead> read, Func<int, string?> discover, Func<bool> launcherRunning, Func<bool, IReadOnlyList<ResetLine>> reset,
        Func<bool> closeWindow, Action<bool> saved, Action leave, Action invalidate)
    {
        _writer = writer;
        _modals = modals;
        _read = read;
        _discover = discover;
        _launcherRunning = launcherRunning;
        _reset = reset;
        _closeWindow = closeWindow;
        _saved = saved;
        _leave = leave;
        _invalidate = invalidate;
    }

    public bool IsOpen => _open;
    public bool Loaded => _loaded;
    public LocText? LoadError => _loadError;
    public string Url => _url;
    public string Port => _port;
    public bool AutoDiscover => _auto;
    public bool CloseToTray => _tray;
    public bool Detecting => _detecting;
    public bool Saving => _saving;
    public bool Resetting => _resetting;
    public bool CloseFailed => _closeFailed;

    /// <summary>The detect status line, rendered now (it follows the language); empty when there is none.</summary>
    public string DetectStatus => _detectKey is null ? "" : _detectArg is null ? Loc.T(_detectKey) : Loc.T(_detectKey, _detectArg);

    /// <summary>The screen is shown: reads config.json (a missing file is the defaults, so a first run can set the URL; an unreadable one is an error and no form). UI thread.</summary>
    public void Open()
    {
        _open = true;
        _loaded = false;
        _loadError = null;
        _detecting = false;
        _detectKey = null;
        _detectArg = null;
        _detectSeq++;
        _closeFailed = false;
        _ = LoadAsync(++_loadSeq);
    }

    /// <summary>The screen is left (any way): a read or a DETECT still running ends unseen, a pending dialog of the screen is answered "cancel". UI thread.</summary>
    public void Closed()
    {
        if (!_open) return;
        _open = false;
        _loadSeq++;
        _detectSeq++;
        _detecting = false;
        _modals.CancelOwner(Owner);
    }

    private async Task LoadAsync(int seq)
    {
        var r = await Task.Run(_read);
        if (seq != _loadSeq || !_open) return;
        if (r.Config is { } c)
        {
            _url = c.ServerUrl ?? "";
            _loadedUrl = _url;
            _port = c.DiscoveryPort.ToString(CultureInfo.InvariantCulture);
            _auto = c.AutoDiscoverServer;
            _tray = c.CloseMinimizesToTray;
            _loaded = true;
        }
        else _loadError = r.Error ?? new LocText("Client.Config.Unreadable", "");
        _invalidate();
    }

    // ---- fields (the inputs write them; no re-render per keystroke: any other render re-applies the same value)
    public void SetUrl(string? v) => _url = v ?? "";
    public void SetPort(string? v) => _port = v ?? "";
    public void ToggleAuto() { _auto = !_auto; _invalidate(); }
    public void ToggleTray() { _tray = !_tray; _invalidate(); }

    /// <summary>CANCEL: the form is discarded, back to the library.</summary>
    public void Cancel() => _leave();

    /// <summary>The URL as the launcher saves it: trimmed; <c>http://</c> prepended when it has no http/https scheme (any case); a trailing <c>/</c> appended. Null when it is empty.</summary>
    internal static string? NormalizeUrl(string? text)
    {
        var url = (text ?? "").Trim();
        if (url.Length == 0) return null;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) url = "http://" + url;
        if (!url.EndsWith('/')) url += "/";
        return url;
    }

    /// <summary>The port field as a number (invariant culture), or null when it is not one.</summary>
    internal static int? ParsePort(string? text) => int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;

    // ---- DETECT
    /// <summary>
    /// DETECT: broadcasts on the pool with the port field (27081 when it is not a number); the URL field takes the answer. Only the newest request of an open screen applies (leaving the
    /// screen ends it unseen); an exception counts as no server.
    /// </summary>
    public void Detect()
    {
        if (_detecting || !_loaded) return;
        _detecting = true;
        var seq = ++_detectSeq;
        _detectKey = "Options.Searching";
        _detectArg = null;
        var port = ParsePort(_port) ?? DefaultDiscoveryPort;
        _invalidate();
        _ = DetectAsync(seq, port);
    }

    private async Task DetectAsync(int seq, int port)
    {
        string? found;
        try { found = await Task.Run(() => _discover(port)); }
        catch (Exception) { found = null; }
        if (seq != _detectSeq || !_open) return;
        _detecting = false;
        if (!string.IsNullOrWhiteSpace(found))
        {
            _url = found!;
            _detectKey = "Options.Found";
            _detectArg = found;
        }
        else { _detectKey = "Options.NoServer"; _detectArg = null; }
        _invalidate();
    }

    // ---- SAVE
    /// <summary>
    /// SAVE: an empty URL is an info dialog and the form stays; otherwise the four fields are written as absolute values (the port only when it is a number: otherwise the stored one stays).
    /// A refused or failed write keeps the form (the shell's notice says why). A write that worked calls <c>saved(urlChanged)</c>: the shell then leaves the screen.
    /// </summary>
    public async Task SaveAsync()
    {
        if (_saving || !_loaded || _resetting) return;
        var url = NormalizeUrl(_url);
        if (url is null)
        {
            _ = _modals.AskAsync(Owner, Modals.Info("Options.InvalidUrl.Title", () => Loc.T("Options.InvalidUrl.Text")));
            return;
        }
        var port = ParsePort(_port);
        var auto = _auto;
        var tray = _tray;
        var changed = !string.Equals(url, NormalizeUrl(_loadedUrl), StringComparison.Ordinal);
        _saving = true;
        _invalidate();
        WriteOutcome outcome;
        try
        {
            outcome = await _writer.WriteAsync(c =>
            {
                c.ServerUrl = url;
                c.AutoDiscoverServer = auto;
                c.CloseMinimizesToTray = tray;
                if (port is int p) c.DiscoveryPort = p;
            });
        }
        finally { _saving = false; }
        if (outcome.Ok) _saved(changed);   // the shell refreshes the server check and the session, and leaves this screen when it is still the one shown
        else _invalidate();
    }

    // ---- RESET CLIENT
    /// <summary>
    /// RESET CLIENT (the launcher's flow): the write guard first (a running WPF launcher shows its notice and nothing is asked); confirm, then confirm REMOVE SETTINGS (CANCEL keeps the settings);
    /// the delete on the pool; the report in a dialog; then the window is asked to close. If it cannot close (no window handle) the screen says to close it manually: the process is never
    /// ended from here, so the exit path (updates cancelled, the presence session offline) is not skipped. Running games are not stopped.
    /// </summary>
    public async Task ResetAsync()
    {
        if (_resetting) return;
        if (_launcherRunning()) { _writer.ShowOldLauncher(); _invalidate(); return; }
        _resetting = true;
        try
        {
            if (!await _modals.AskAsync(Owner, Modals.Confirm("reset", "Options.Reset.Title", () => Loc.T("Options.Reset.Text"), "Options.ResetClient", danger: true)) || !_open) return;
            var removeConfiguration = await _modals.AskAsync(Owner, Modals.Confirm("reset-settings", "Options.RemoveSettings.Title", () => Loc.T("Options.RemoveSettings.Text"), "Options.RemoveSettings.Button", danger: true));
            if (!_open) return;   // the screen was left while the question was open: nothing is deleted
            _invalidate();
            var report = await Task.Run(() => _reset(removeConfiguration));
            await _modals.AskAsync(Owner, Modals.Info("Options.ResetDone.Title", () => string.Join("\n", report.Select(l => l.Text.Display))));
            if (!_closeWindow()) _closeFailed = true;
        }
        finally { _resetting = false; _invalidate(); }
    }
}
