using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Config;
using SKYNET.Aether.Client.Services.Play;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Screens.Admin;

/// <summary>
/// The capture card of the Admin screen, the WPF launcher's Admin tab card: Emulation, Game Coordinator capture and Network capture (three of the launcher's config.json fields), the relay
/// line, the capture status line and where the capture is saved. This file is the state and the handlers (no engine types); the markup is <c>CapturePanelView.cs</c>.
/// <para>
/// The shown state is the last clean read of config.json, never an optimistic value: a toggle decides real Steam versus the emulator. A press writes the ABSOLUTE opposite of the shown
/// value through <see cref="ConfigWriter"/>, then asks for a reload (the watcher ignores the client's own writes); a refused write leaves the shown value and the shell's notice says why.
/// The client never reads the engine's checked state. Network capture on and off change the Windows trust store (the relay CA) and therefore check that the write can happen BEFORE the
/// first dialog: while the WPF launcher runs, the write is refused, so nothing is asked and nothing is installed or removed.
/// </para>
/// Threading: UI thread only; the trust store, the downloads and the server reads run on the pool and resume here.
/// </summary>
internal sealed partial class CapturePanel
{
    private const long RelayGapMs = 10_000;

    /// <summary>The owner of the card's dialogs (no game id: nothing cancels them but the user).</summary>
    private const string DialogOwner = "capture-card";

    private readonly IAccountView _account;
    private readonly IPlayServer _server;
    private readonly IRelayCa _ca;
    private readonly Modals _modals;
    private readonly ConfigWriter _writer;
    private readonly CaptureTracker _tracker;
    private readonly Action<bool> _reload;
    private readonly Action _invalidate;
    private readonly Func<bool> _launcherRunning;
    private readonly Func<long> _nowMs;
    private readonly Func<int, Task> _delay;

    private bool _emulation = true, _gc, _net;
    private bool _netBusy;                       // the network flow (dialogs, downloads, the write) runs: the input is disabled
    private NetRelayInfo? _relayInfo;
    private bool _relayAsked, _relayTrusted;
    private long _relayAt = long.MinValue / 2;
    private bool _relayBusy;
    private bool _adminVisible;
    private bool _loopRunning;

    /// <param name="reload">Asks the library for a re-read of config.json after the client's own write (<c>Reload(ownWrite: true)</c>).</param>
    /// <param name="launcherRunning">The write guard: the WPF launcher's single-instance mutex exists (<c>ConfigWriter.LauncherRunning</c>).</param>
    /// <param name="nowMs">A monotonic clock in milliseconds (the 10 s relay gate).</param>
    /// <param name="delay">The 1 s wait between two ticks of the loop.</param>
    public CapturePanel(IAccountView account, IPlayServer server, IRelayCa ca, Modals modals, ConfigWriter writer, CaptureTracker tracker, Action<bool> reload, Action invalidate,
        Func<bool> launcherRunning, Func<long> nowMs, Func<int, Task> delay)
    {
        _account = account;
        _server = server;
        _ca = ca;
        _modals = modals;
        _writer = writer;
        _tracker = tracker;
        _reload = reload;
        _invalidate = invalidate;
        _launcherRunning = launcherRunning;
        _nowMs = nowMs;
        _delay = delay;
    }

    public bool Emulation => _emulation;
    public bool Gc => _gc;
    public bool Net => _net;

    /// <summary>The toggles can be pressed: a signed-in admin session (the WPF launcher's client-side rule, not a security boundary).</summary>
    public bool Allowed => _account.CaptureAllowed();

    /// <summary>The capture fields of a clean read of config.json (every clean read, the client's own writes' reloads included).</summary>
    public void ApplyConfig(bool emulation, bool gc, bool net)
    {
        _emulation = emulation;
        _gc = gc;
        if (_net && !net) { _relayInfo = null; _relayAsked = false; _relayTrusted = false; }
        _net = net;
    }

    // ---------------------------------------------------------------- handlers

    public async Task ToggleEmulationAsync()
    {
        if (!Allowed) return;
        var value = !_emulation;
        await _writer.WriteAsync(c => c.Emulation = value);
        _reload(true);
    }

    public async Task ToggleGcAsync()
    {
        if (!Allowed) return;
        var value = !_gc;
        await _writer.WriteAsync(c => c.GcCapture = value);
        _reload(true);
    }

    /// <summary>
    /// Network capture, both directions (the WPF launcher's flow). The write guard comes first. ON: confirm, relay info from the effective server URL, the CA (download, thumbprint check,
    /// install on a pool thread: Windows shows its own prompt), problems gathered into one dialog, and the value is written also after a problem. OFF: when the CA is installed a confirm
    /// removes it; the value is written whatever the answer. Cancelling the ON confirm changes nothing.
    /// </summary>
    public async Task ToggleNetAsync()
    {
        if (!Allowed || _netBusy) return;
        if (_launcherRunning()) { _writer.ShowOldLauncher(); _invalidate(); return; }
        var turnOn = !_net;
        _netBusy = true;
        _invalidate();
        try
        {
            if (turnOn)
            {
                if (!await _modals.AskAsync(DialogOwner, Modals.Confirm("netcap-on", "CaptureDlg.Title", () => Loc.T("CaptureDlg.Confirm"), "CaptureDlg.Enable", danger: true))) return;
                await EnsureRelayCaAsync();
            }
            else if (await SafeAsync(() => _ca.AnyInstalled())
                && await _modals.AskAsync(DialogOwner, Modals.Confirm("netcap-off", "CaptureDlg.Title", () => Loc.T("CaptureDlg.RemoveText"), "Common.Remove", danger: true)))
            {
                try { await Task.Run(() => _ca.RemoveAll()); }
                catch (Exception ex)
                {
                    var message = ex.Message;
                    await _modals.AskAsync(DialogOwner, Modals.Info("CaptureDlg.Title", () => Loc.T("CaptureDlg.NotRemoved", message)));
                }
            }
            await _writer.WriteAsync(c => c.NetworkCapture = turnOn);
            _relayAt = long.MinValue / 2;   // the relay line asks again at once
            _reload(true);
        }
        finally
        {
            _netBusy = false;
            _invalidate();
        }
    }

    /// <summary>The ON flow's certificate step: every problem ends in one info dialog and does not stop the write.</summary>
    private async Task EnsureRelayCaAsync()
    {
        Func<string>? problem = null;
        var url = _account.BaseUrl;   // the effective server URL (null before the first resolve: no answer)
        var info = url is null ? null : await _server.RelayInfoAsync(url);
        if (info == null) problem = () => Loc.T("CaptureDlg.NoAnswer");
        else if (info.CaThumbprint.Length > 0 && !await SafeAsync(() => _ca.IsInstalled(info.CaThumbprint)))
        {
            var der = await _server.RelayCaAsync(url!);
            if (der == null) problem = () => Loc.T("CaptureDlg.NoDownload");
            else if (!string.Equals(_ca.Thumbprint(der), info.CaThumbprint, StringComparison.OrdinalIgnoreCase)) problem = () => Loc.T("CaptureDlg.Mismatch");
            else
            {
                try { await Task.Run(() => _ca.Install(der)); }
                catch (Exception ex)
                {
                    var message = ex.Message;
                    problem = () => Loc.T("CaptureDlg.NotInstalled", message);
                }
            }
        }
        if (problem != null)
        {
            var p = problem;
            await _modals.AskAsync(DialogOwner, Modals.Info("CaptureDlg.Title", () => p() + "\n\n" + Loc.T("CaptureDlg.ProblemTail")));
        }
    }

    /// <summary>A trust-store question on a pool thread; an unreadable store counts as "no".</summary>
    private static async Task<bool> SafeAsync(Func<bool> question)
    {
        try { return await Task.Run(question); }
        catch (Exception) { return false; }
    }

    // ---------------------------------------------------------------- the loop

    /// <summary>The Admin screen is the effective screen of the shell (called from the shell's render: the Admin fallback to the library counts, a minimised or tray window still counts as visible).</summary>
    public bool AdminVisible
    {
        get => _adminVisible;
        set
        {
            if (_adminVisible == value) return;
            _adminVisible = value;
            EnsureLoop();
        }
    }

    private bool Wanted => _adminVisible || _tracker.Wanted;

    /// <summary>Starts the 1 s loop when it is wanted and not running: while the Admin screen is shown, or a capture is tracked and unanswered or running. It ends by itself.</summary>
    public void EnsureLoop()
    {
        if (_loopRunning || !Wanted) return;
        _loopRunning = true;
        _ = LoopAsync();
    }

    private async Task LoopAsync()
    {
        try
        {
            do
            {
                try { await TickAsync(); }
                catch (Exception) { /* a failed tick never ends the loop */ }
                _invalidate();
                await _delay(1000);
            }
            while (Wanted);
        }
        finally { _loopRunning = false; }
    }

    /// <summary>
    /// One tick. The redraw is local; the server reads are gated: the relay info at most every 10 s and only while Network capture is on (one request at a time), the capture counters
    /// one request at a time while a capture runs or just ended without an answer. Every request goes to the effective server URL. No server session is created.
    /// </summary>
    public async Task TickAsync()
    {
        if (_net && !_relayBusy && _account.BaseUrl is { } url && _nowMs() - _relayAt >= RelayGapMs)
        {
            _relayBusy = true;
            _relayAt = _nowMs();
            try
            {
                var info = await _server.RelayInfoAsync(url);
                var trusted = info is { Listening: true } && await SafeAsync(() => _ca.IsInstalled(info.CaThumbprint));
                if (_net) { _relayInfo = info; _relayAsked = true; _relayTrusted = trusted; }
            }
            catch (Exception) { /* the next gate asks again */ }
            finally { _relayBusy = false; }
        }
        await _tracker.PollAsync();
    }

    // ---------------------------------------------------------------- texts

    /// <summary>The network line (the WPF launcher's RefreshNetworkUi).</summary>
    public string RelayLine()
    {
        if (!_net) return Loc.T("Capture.Net.Off");
        var text = Loc.T("Capture.Net.On");
        if (_relayAsked && _relayInfo == null) text = Loc.T("Capture.Net.NoAnswer");
        else if (_relayInfo is { Listening: true }) text += " " + Loc.T(_relayTrusted ? "Capture.Net.ListeningTrusted" : "Capture.Net.ListeningUntrusted", _relayInfo.Port);
        else if (_relayAsked) text += " " + Loc.T("Capture.Net.NotListening");
        return text;
    }

    public string StatusLine() => _tracker.StatusText();

    /// <summary>Where the capture is stored on the server, or empty before the first one.</summary>
    public string SavedLine() => _tracker.Session is { } session ? Loc.T("Capture.SavedOnServer", session) : "";

    /// <summary>The network input is disabled while its flow runs, and for everyone but a signed-in admin.</summary>
    public bool NetEnabled => Allowed && !_netBusy;
}
