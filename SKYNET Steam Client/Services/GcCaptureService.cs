using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EasyHook;
using Microsoft.Win32;

namespace SKYNET.Client.Services;

/// <summary>
/// Records the game coordinator traffic of the game while it runs against the REAL Steam client (admin tool, local files only).
/// Starts the game itself with SKYNET.Hook.dll injected in the "capture" role: that role arms none of the emulator, it only wraps the real
/// interface and appends every message to gc.jsonl in a new timestamped folder under %LOCALAPPDATA%\SKYNET Steam Client\gc-capture.
/// The emulated launch path (GameLauncher / HookInjector) is not involved: no ini is written, nothing is added to the game folder.
/// One instance lives for the whole client session (App.GcCapture), so a running capture survives tab switches and a window hidden to the tray.
/// Everything here is called on the UI thread; a start sets the "starting" flag before any blocking call, so a second start cannot overlap.
/// </summary>
public sealed class GcCaptureService
{
    private const string AppId = "570";
    private const string GameProcessName = "dota2";
    private const string GameName = "Dota 2";
    private const string LogFileName = "gc.jsonl";
    private const string CaptureRole = "capture";

    private static readonly Regex DirType = new("\"dir\":\"(send|recv|meta)\",\"type\":(\\d+)", RegexOptions.Compiled);

    private readonly object _gate = new();
    private Process? _process;
    private bool _starting;
    private CancellationTokenSource? _cancel;
    private string _failure = "";
    private string? _folder;
    private bool _everStarted;

    // Incremental reader of gc.jsonl: only complete lines are counted, only the head of a line is kept (the body is base64).
    private long _readPos;
    private readonly StringBuilder _lineHead = new();
    private bool _lineHeadFull;
    private int _messages;
    private bool _hooked;
    private string _last = "";

    /// <summary>Raised (on a thread-pool thread) when the captured game exits.</summary>
    public event Action? Exited;

    public bool IsRunning { get { lock (_gate) return _process != null; } }

    public bool IsBusy { get { lock (_gate) return _process != null || _starting; } }

    /// <summary>Path of the game's executable, or null when it is not installed (used to show the game's own icon).</summary>
    public string? GameExecutable => LocateGameExe();

    /// <summary>Folder of the current or last capture of this session, else the newest one on disk, else null.</summary>
    public string? Folder => _folder ?? NewestFolder();

    private static string RootFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SKYNET Steam Client", "gc-capture");

    /// <summary>Refusal text, or null when a capture may start.</summary>
    public string? Preflight()
    {
        if (IsBusy) return "A capture is already running.";
        return CheckEnvironment();
    }

    private static string? CheckEnvironment()
    {
        if (LocateGameExe() == null) return GameName + " is not installed in a Steam library on this PC.";
        if (Process.GetProcessesByName("steam").Length == 0) return "Start Steam and sign in first.";
        if (Process.GetProcessesByName(GameProcessName).Length > 0)
            return GameName + " is already running. Close it first (a game launched by SKYNET Steam Client or a dedicated server counts too): " +
                   "a capture has to start the game itself so the recorder is in place from the beginning.";
        return null;
    }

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
    /// Asks Steam to start the game (the same request as a library launch, so the game gets exactly the environment Steam gives it) and returns at once;
    /// a background watcher injects the recorder into the new game process the moment it appears. Returns an error text, or null when the request was made.
    /// </summary>
    public string? Start()
    {
        lock (_gate)
        {
            if (_process != null || _starting) return "A capture is already running.";
            _starting = true;
        }
        try
        {
            var refusal = CheckEnvironment();
            if (refusal != null) { lock (_gate) _starting = false; return refusal; }

            var folder = Path.Combine(RootFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(folder);

            // Same preparation as an emulated launch: EasyHook finds its helpers through DependencyPath, the hook runs from a per-build shadow copy.
            var baseDir = LongPath.Normalize(AppContext.BaseDirectory);
            Config.DependencyPath = baseDir;
            Config.HelperLibraryLocation = baseDir;
            var hookDll = Path.Combine(baseDir, "SKYNET.Hook.dll");
            if (!File.Exists(hookDll)) { lock (_gate) _starting = false; return "SKYNET.Hook.dll is missing beside the launcher."; }
            var hook = LongPath.Normalize(HookShadow.Prepare(hookDll, Path.Combine(baseDir, "EasyHook.dll")));

            _folder = folder;
            _everStarted = true;
            _failure = "";
            _readPos = 0; _lineHead.Clear(); _lineHeadFull = false; _messages = 0; _hooked = false; _last = "";
            var cts = new CancellationTokenSource();
            _cancel = cts;

            Process.Start(new ProcessStartInfo("steam://run/" + AppId) { UseShellExecute = true });
            _ = Task.Run(() => WatchAndInject(hook, folder, cts.Token));
            return null;
        }
        catch (Exception ex)
        {
            lock (_gate) _starting = false;
            return "The capture could not start: " + ex.Message;
        }
    }

    // Waits for the game process Steam creates and injects as early as possible: the recorder only has to be in place before the game talks to its coordinator.
    private void WatchAndInject(string hook, string folder, CancellationToken token)
    {
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            Process? proc = null;
            while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                var found = Process.GetProcessesByName(GameProcessName);
                if (found.Length > 0) { proc = found[0]; break; }
                Thread.Sleep(10);
            }
            if (proc == null)
            {
                if (!token.IsCancellationRequested) _failure = "Steam did not start " + GameName + " within 2 minutes.";
                return;
            }

            RemoteHooking.Inject(proc.Id, InjectionOptions.Default, hook, hook, LongPath.NormalizeFolder(folder), CaptureRole, "", 0);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                lock (_gate) { if (ReferenceEquals(_process, proc)) _process = null; }
                try { Exited?.Invoke(); } catch { }
            };
            lock (_gate) _process = proc;
            if (proc.HasExited) lock (_gate) { if (ReferenceEquals(_process, proc)) _process = null; }
        }
        catch (Exception ex) { _failure = "The recorder could not be injected: " + ex.Message; }
        finally
        {
            lock (_gate) _starting = false;
            try { Exited?.Invoke(); } catch { }
        }
    }

    /// <summary>Closes the game this service started (never another process): window close first, kill after 5 seconds.</summary>
    public async Task StopAsync()
    {
        Process? proc;
        lock (_gate) proc = _process;
        _cancel?.Cancel();
        if (proc == null) return;
        await Task.Run(() =>
        {
            try
            {
                if (!proc.HasExited) proc.CloseMainWindow();
                if (!proc.WaitForExit(5000)) { proc.Kill(); proc.WaitForExit(5000); }
            }
            catch { }
        });
    }

    /// <summary>Reads what the recorder appended since the last call and returns the status line.</summary>
    public string Status()
    {
        Process? proc;
        lock (_gate) proc = _process;
        if (proc == null && _starting) return "Waiting for Steam to start " + GameName + "...";
        if (proc == null && _failure.Length > 0) return _failure;
        if (proc == null)
        {
            if (_everStarted && _folder != null)
            {
                ReadNew();
                return _hooked
                    ? "Capture finished: " + _messages + " messages."
                    : "Capture ended without attaching to the game coordinator interface (" + _messages + " messages). See the folder.";
            }
            if (Process.GetProcessesByName(GameProcessName).Length > 0)
                return GameName + " is running, not started by this client. Close it before starting a capture.";
            return "No capture running.";
        }
        ReadNew();
        if (!_hooked) return "Capturing: waiting for the game coordinator interface (pid " + proc.Id + ").";
        return "Capturing: " + _messages + " messages, pid " + proc.Id + (_last.Length > 0 ? ", last: " + _last : "");
    }

    private void ReadNew()
    {
        var path = _folder == null ? null : Path.Combine(_folder, LogFileName);
        if (path == null || !File.Exists(path)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(_readPos, SeekOrigin.Begin);
            var buf = new byte[64 * 1024];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                _readPos += n;
                for (var i = 0; i < n; i++)
                {
                    var b = buf[i];
                    if (b == (byte)'\n') { EndLine(); continue; }
                    if (!_lineHeadFull)
                    {
                        _lineHead.Append((char)b);
                        if (_lineHead.Length >= 200) _lineHeadFull = true;
                    }
                }
            }
        }
        catch { }
    }

    private void EndLine()
    {
        var head = _lineHead.ToString();
        _lineHead.Clear(); _lineHeadFull = false;
        var m = DirType.Match(head);
        if (!m.Success) return;
        if (m.Groups[1].Value == "meta")
        {
            if (head.Contains("gc-interface-hooked")) _hooked = true;
            return;
        }
        _messages++;
        _last = m.Groups[1].Value + " " + m.Groups[2].Value;
    }

    private static string? NewestFolder()
    {
        try
        {
            return Directory.Exists(RootFolder)
                ? Directory.GetDirectories(RootFolder).OrderByDescending(Path.GetFileName).FirstOrDefault()
                : null;
        }
        catch { return null; }
    }

    /// <summary>Path of the game's executable (found through Steam's library list), or null.</summary>
    private static string? LocateGameExe()
    {
        var steam = SteamEnvironment.ResolveSteamPath();
        if (steam == null) return null;
        var libraries = new List<string> { steam };
        try
        {
            var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }
        catch { }
        foreach (var lib in libraries)
        {
            var exe = Path.Combine(lib, "steamapps", "common", "dota 2 beta", "game", "bin", "win64", GameProcessName + ".exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }
}
