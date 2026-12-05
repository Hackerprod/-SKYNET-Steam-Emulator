using SKYNET.Client.Models;
using System.Diagnostics;
using EasyHook;
using Microsoft.Win32;

namespace SKYNET.Client.Services;

/// <summary>
/// Launches a library game through the REAL Steam client and records it (admin tool): the game coordinator messages, the network traffic, or both.
/// Steam is asked to start the game (steam://run/&lt;AppID&gt;, so the game gets exactly the environment Steam gives it) and a background watcher injects SKYNET.Hook.dll in the "capture" role
/// into the game process the moment it appears. That role arms none of the emulator: it installs only the recorders chosen here and sends every record to the SKYNET server, which stores it
/// under the capture session (api/captures/&lt;session&gt;/gc, /net and, from the net relay, /flows). Nothing is written on this PC and no ini is added to the game folder.
/// The injection arguments of this role (see HookEntryPoint): outDir = the server base URL, role = "capture:gc", "capture:net" or "capture:gc,net", logSuffix = the session name,
/// the int = the TCP port of the server's net relay (0 = none).
/// Which game: any library game; its AppID comes from <see cref="GameLauncher.ResolveAppId"/> and the process to watch is its executable's file name. The emulated launch (GameLauncher / HookInjector) is not involved.
/// One instance lives for the whole client session (App.RealCapture), so a running capture survives tab switches and a window hidden to the tray; the capture ends when the game is closed.
/// Everything here is called on the UI thread; a start sets the "starting" flag before any blocking call, so a second start cannot overlap.
/// </summary>
public sealed class RealSteamCapture
{
    private readonly object _gate = new();
    private Process? _process;
    private bool _starting;
    private string _failure = "";
    private string? _session;
    private string _serverUrl = "";
    private string _gameName = "";
    private bool _gc, _net;
    private bool _everStarted;

    // What the server reports of the session (api/captures/<session>/info), refreshed in the background by Status().
    private CaptureInfo? _info;
    private int _infoBusy;

    /// <summary>Raised (on a thread-pool thread) when the captured game exits or the watcher gave up.</summary>
    public event Action? Exited;

    public bool IsBusy { get { lock (_gate) return _process != null || _starting; } }

    /// <summary>Name of the current or last capture session (the folder name on the server), or null before the first capture.</summary>
    public string? Session => _session;

    /// <summary>Refusal text, or null when a launch of this game may start.</summary>
    public string? Preflight(GameEntry game)
    {
        if (IsBusy) return "A capture is already running.";
        return CheckEnvironment(game);
    }

    private static string? CheckEnvironment(GameEntry game)
    {
        if (!game.ExeExists) return "Executable not found:\n" + game.ExecutablePath;
        var arch = GameLauncher.CheckX64(game.ExecutablePath);
        if (arch != null) return arch;
        if (GameLauncher.ResolveAppId(game) == 0) return "No AppID for " + game.Name + ": there is no steam_appid.txt next to the executable and the library entry has no AppID. Set the AppID in the game settings.";
        if (Process.GetProcessesByName("steam").Length == 0) return "Start Steam and sign in first.";
        if (Process.GetProcessesByName(ProcessName(game)).Length > 0)
            return game.Name + " is already running. Close it first (a game launched by SKYNET Steam Client or a dedicated server counts too): " +
                   "a capture has to start the game itself so the recorders are in place from the beginning.";
        return null;
    }

    private static string ProcessName(GameEntry game) => Path.GetFileNameWithoutExtension(game.ExecutablePath);

    /// <summary>
    /// A hint only: Steam's registry value for the signed-in account is 0 when nobody is signed in. Unreadable or missing counts as fine,
    /// it never blocks a capture.
    /// </summary>
    public static bool SteamLooksSignedOut()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            return key?.GetValue("ActiveUser") is int user && user == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Asks Steam to start the game and returns at once; a background watcher injects the recorders into the new game process the moment it appears.
    /// <paramref name="gc"/> records the game coordinator messages, <paramref name="net"/> the network traffic (with the server's net relay when it is listening).
    /// Returns an error text, or null when the request was made.
    /// </summary>
    public string? Start(GameEntry game, bool gc, bool net)
    {
        if (!gc && !net) return "Nothing to record: turn on Game Coordinator capture or Network capture.";
        lock (_gate)
        {
            if (_process != null || _starting) return "A capture is already running.";
            _starting = true;
        }
        try
        {
            var refusal = CheckEnvironment(game);
            if (refusal != null) { lock (_gate) _starting = false; return refusal; }

            var serverUrl = App.Server.BaseUrl;
            var relayPort = 0;
            if (net)
            {
                var info = Task.Run(() => App.Server.GetNetRelayInfoAsync(serverUrl)).GetAwaiter().GetResult();
                if (info == null) { lock (_gate) _starting = false; return "The SKYNET server at " + serverUrl + " is not reachable: the capture is stored on the server."; }
                if (info.Listening && info.Port > 0) relayPort = info.Port;
            }
            else if (!Task.Run(() => App.Server.IsReachableAsync(serverUrl)).GetAwaiter().GetResult())
            { lock (_gate) _starting = false; return "The SKYNET server at " + serverUrl + " is not reachable: the capture is stored on the server."; }
            var session = CaptureSessions.New(game.Name, gc ? "gc-" : "");

            // Same preparation as an emulated launch: EasyHook finds its helpers through DependencyPath, the hook runs from a per-build shadow copy.
            var baseDir = LongPath.Normalize(AppContext.BaseDirectory);
            Config.DependencyPath = baseDir;
            Config.HelperLibraryLocation = baseDir;
            var hookDll = Path.Combine(baseDir, "SKYNET.Hook.dll");
            if (!File.Exists(hookDll)) { lock (_gate) _starting = false; return "SKYNET.Hook.dll is missing beside the launcher."; }
            var hook = LongPath.Normalize(HookShadow.Prepare(hookDll, Path.Combine(baseDir, "EasyHook.dll")));

            var appId = GameLauncher.ResolveAppId(game);
            var processName = ProcessName(game);
            var role = "capture:" + (gc && net ? "gc,net" : gc ? "gc" : "net");
            _session = session;
            _serverUrl = serverUrl;
            _gameName = game.Name;
            _gc = gc; _net = net;
            _everStarted = true;
            _failure = "";
            _info = null;

            Process.Start(new ProcessStartInfo("steam://run/" + appId) { UseShellExecute = true });
            _ = Task.Run(() => WatchAndInject(hook, serverUrl, role, session, relayPort, processName, game.Name));
            return null;
        }
        catch (Exception ex)
        {
            lock (_gate) _starting = false;
            return "The capture could not start: " + ex.Message;
        }
    }

    // Waits for the game process Steam creates and injects as early as possible: the recorders only have to be in place before the game talks to its coordinator or the network.
    private void WatchAndInject(string hook, string serverUrl, string role, string session, int relayPort, string processName, string gameName)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            Process? proc = null;
            while (DateTime.UtcNow < deadline)
            {
                var found = Process.GetProcessesByName(processName);
                if (found.Length > 0) { proc = found[0]; break; }
                Thread.Sleep(10);
            }
            if (proc == null) { _failure = "Steam did not start " + gameName + " within 2 minutes."; return; }

            RemoteHooking.Inject(proc.Id, InjectionOptions.Default, hook, hook, serverUrl, role, session, relayPort);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                lock (_gate) { if (ReferenceEquals(_process, proc)) _process = null; }
                try { Exited?.Invoke(); } catch { }
            };
            lock (_gate) _process = proc;
            if (proc.HasExited) lock (_gate) { if (ReferenceEquals(_process, proc)) _process = null; }
        }
        catch (Exception ex) { _failure = "The recorders could not be injected: " + ex.Message; }
        finally
        {
            lock (_gate) _starting = false;
            try { Exited?.Invoke(); } catch { }
        }
    }

    /// <summary>The status line, from what the server has stored of the session so far (it asks the server in the background; the next call shows the answer).</summary>
    public string Status()
    {
        Process? proc;
        lock (_gate) proc = _process;
        if (proc == null && _starting) return Loc.T("Capture.Status.Waiting", _gameName);
        if (proc == null && _failure.Length > 0) return _failure;
        if (proc == null)
        {
            if (!_everStarted || _session == null) return Loc.T("Capture.None");
            RefreshInfo();
            if (_info == null) return Loc.T("Capture.Status.EndedNoAnswer");
            return Loc.T("Capture.Status.Finished", _gameName, Counts());
        }
        RefreshInfo();
        if (_info == null) return Loc.T("Capture.Status.NothingYet", _gameName, proc.Id);
        return Loc.T("Capture.Status.Running", _gameName, proc.Id, Counts());
    }

    // gc file: the hook-loaded and gc-interface-hooked markers + one record per message; net file: the recorder's records; flows: the server relay's own HTTP exchanges
    private string Counts()
    {
        var parts = new List<string>();
        if (_gc)
        {
            var n = _info?.Records("gc") ?? 0;
            parts.Add(n < 2 ? Loc.T("Capture.Counts.WaitingGc") : Loc.N("Capture.Counts.Gc.one", "Capture.Counts.Gc.other", n - 2));
        }
        if (_net)
            parts.Add(Loc.N("Capture.Counts.Records.one", "Capture.Counts.Records.other", _info?.Records("net") ?? 0) + ", " + Loc.N("Capture.Counts.Requests.one", "Capture.Counts.Requests.other", _info?.Records("flows") ?? 0));
        return Loc.T("Capture.Counts.OnServer", string.Join("; ", parts));
    }

    private void RefreshInfo()
    {
        var session = _session; var url = _serverUrl;
        if (session == null || Interlocked.CompareExchange(ref _infoBusy, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { var info = await App.Server.GetCaptureInfoAsync(url, session).ConfigureAwait(false); if (info != null && _session == session) _info = info; }
            finally { Volatile.Write(ref _infoBusy, 0); }
        });
    }
}
