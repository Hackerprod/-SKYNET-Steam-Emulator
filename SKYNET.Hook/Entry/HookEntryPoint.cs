using System.Diagnostics;
using System.Runtime.InteropServices;
using EasyHook;
using SKYNET.Capture;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Injected into the game exe by the launcher, and by itself into every x64 child process of the game under the game folder (ChildProcessHook). While the process is still
/// suspended it loads the game's own steam_api64.dll copies and patches only their import slots (ShimImports) so that the original DLL finds an in-memory steamclient64
/// (SteamClientShim) that answers the Steamworks calls from the SKYNET server. Two system functions are hooked, nothing else: CreateProcessInternalW (ChildProcessHook) and,
/// where no copy was found beforehand, LoadLibraryExW (LibraryWatch, arms a steam_api64.dll that loads later). Writes steam_api[.suffix].log and
/// steam_api[.suffix].hits.tsv (the slots the game called) into the SKYNET folder beside the game executable; a child process writes them only once it armed a steam_api64.dll.
/// The role "capture" is a different mode of the same entry point: it arms none of the above and only records the game coordinator traffic of a process running against the real Steam
/// client (GcTap) and sends every record to the SKYNET server (CaptureUploader, POST api/captures/&lt;session&gt;/gc); nothing is written on this machine. In that role the injection
/// arguments carry: outDir = the server base URL (http://host:port/), logSuffix = the capture session name (the folder name on the server), parentPid = 0.
/// An emulator launch with the admin network capture on gets its capture settings from the ini ([Capture] Session, RelayPort): NetRelay (redirect of outgoing TCP connections to the
/// server's net relay, installed first) and NetTap (records, sent to api/captures/&lt;Session&gt;/net).
/// </summary>
public sealed class HookEntryPoint : IEntryPoint
{
    private string _hitsFile = "steam_api.hits.tsv";
    private bool _child;

    // Injection arguments (all primitives, set by the launcher or by the parent hook): outDir = log folder, role = client|dedicated, logSuffix = steam_api.<suffix>.log,
    // parentPid = the process that created this one (0 = started by the launcher). Role "capture": outDir = server base URL, logSuffix = capture session (see the class comment).
    public HookEntryPoint(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix, int parentPid)
    {
    }

    public void Run(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix, int parentPid)
    {
        if (role == "capture") RunCapture(outDir, logSuffix);
        else RunEmulator(outDir, role, logSuffix, parentPid);
    }

    // Never returns (the recorder polls until the process ends). It touches none of the emulator's types, so none of their static state is initialised in a capture.
    private static void RunCapture(string serverUrl, string session)
    {
        CaptureUploader? uploader = null;
        try
        {
            uploader = new CaptureUploader((serverUrl.EndsWith("/") ? serverUrl : serverUrl + "/") + "api/captures/" + session + "/gc");
            var tap = new GcTap(uploader.Enqueue);
            tap.Run();
            GC.KeepAlive(tap);
        }
        catch (Exception ex)
        {
            // the error text goes to the server as a meta record of the same file
            try { uploader?.Enqueue("{\"t\":0,\"dir\":\"meta\",\"type\":0,\"proto\":false,\"size\":0,\"note\":\"hook-error: " + ex.ToString().Replace("\\", "/").Replace("\"", "'").Replace("\r", " ").Replace("\n", " ") + "\"}"); } catch { }
            try { RemoteHooking.WakeUpProcess(); } catch { }
            try { uploader?.Flush(5000); } catch { }
        }
    }

    private void RunEmulator(string outDir, string role, string logSuffix, int parentPid)
    {
        try
        {
            _child = parentPid != 0;
            var exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName)!;
            // The ini sits in the SKYNET folder next to the game's main executable, which is not this process's exe folder for a child.
            var ini = Path.Combine(outDir, "steam_api.ini");
            var cfg = HookConfig.Resolve(File.Exists(ini) ? ini : HookConfig.DefaultIniPath(exeDir), role, logSuffix);
            _hitsFile = cfg.HitsFileName;
            var up = "hook up in pid " + Process.GetCurrentProcess().Id + (_child ? " (child of pid " + parentPid + ")" : "") + " config: " + cfg;
            if (_child) Log.OpenLazy(outDir, cfg.LogFileName, up); else Log.Open(outDir, cfg.LogFileName);
            N.DataDir = outDir;
            // Many calls wait on a web request from a pool thread; a larger minimum lets a burst start at once instead of one thread per half second.
            try
            {
                ThreadPool.GetMinThreads(out var minW, out var minIo);
                var okMin = minW >= 32 || ThreadPool.SetMinThreads(32, minIo);
                ThreadPool.GetMinThreads(out var nowW, out var nowIo);
                Log.W("threadpool min workers " + minW + "->" + nowW + " io " + minIo + "->" + nowIo + (okMin ? "" : " (not applied)"));
            }
            catch (Exception ex) { Log.W("threadpool min failed: " + ex.Message); }
            AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Log.W("UNHANDLED EXCEPTION (terminating=" + e.IsTerminating + "): " + e.ExceptionObject); } catch { } };
            Srv.C = new Cfg { Server = cfg.ServerUrl, AccountId = cfg.AccountId, Persona = cfg.PersonaName, Instance = cfg.ClientInstanceId,
                AppId = cfg.AppId, ReportedAppId = cfg.ReportedAppId, Language = cfg.Language, Role = cfg.Role, UseActiveWebUser = cfg.UseActiveWebUser };
            RemoteStorage.Init(cfg.AccountId);
            if (!_child) { Log.W(up); Log.W("specs: " + SpecStore.Names().Count + " embedded"); }
            // The game calls SteamAPI_Init microseconds after it loads steam_api64.dll, so everything is armed while the process is still suspended:
            // the fake steamclient64 is built, every steam_api64.dll under the game folder is loaded (by full path) and its IAT patched,
            // and only then the game runs (a later LoadLibrary of the same file, by path or by name, reuses the patched module). The original steam_api64.dll runs
            // unmodified except for its import slots. A copy that is not there yet (a child process loads it as the dependency of an addon, from a folder nobody scanned) is
            // armed by LibraryWatch when it loads, before its LoadLibrary returns; the launcher's process installs that hook only when its scan found nothing.
            int armed;
            try { ShimImports.Install(); armed = ShimImports.Arm(exeDir, cfg.AppId, !_child); }
            catch (Exception ex) { Log.Activate(); Log.W("ERROR SHIM-FATAL install/arm failed, the launch is aborted: " + ex); Process.GetCurrentProcess().Kill(); return; }
            var watching = false;
            if (_child || armed == 0)
            {
                try { LibraryWatch.Install(); watching = true; }
                catch (Exception ex) { Log.Activate(); Log.W("SHIM-WARN lazy arming (LoadLibraryExW hook) not installed: " + ex.Message); }
            }
            if (!_child && armed == 0)
            {
                if (watching) Log.W("no steam_api64.dll to patch yet: armed when one loads");
                else { Interlocked.Increment(ref ShimStats.Warn); Log.W("SHIM-WARN no steam_api64.dll was patched (the game has none beside it, or statically linked Steamworks: unsupported)"); }
            }
            try { ChildProcessHook.Install(outDir, role, logSuffix); }
            catch (Exception ex) { Log.Activate(); Log.W("SHIM-WARN child processes are not followed (CreateProcessInternalW hook): " + ex.Message); }
            // The relay goes first: the later of two hooks on one function is the outer one, so NetTap sees the destination the game asked for and never the relay preamble.
            if (cfg.RelayPort > 0)
            {
                try
                {
                    NetRelay.Install(cfg.ServerUrl, cfg.RelayPort, cfg.CaptureSession);
                    Log.W("net relay armed: port " + cfg.RelayPort + ", session " + (cfg.CaptureSession.Length > 0 ? cfg.CaptureSession : "-") + (NetRelay.Failures.Count > 0 ? ", hooks missing: " + string.Join("; ", NetRelay.Failures) : "") + (NetRelay.ConnectExPointersMatch ? "" : ", ConnectEx pointers of the families differ"));
                }
                catch (Exception ex) { Log.Activate(); Log.W("NET-WARN net relay not installed (connections stay direct): " + ex.Message); }
            }
            if (cfg.CaptureSession.Length > 0)
            {
                try
                {
                    NetTap.Install((cfg.ServerUrl.EndsWith("/") ? cfg.ServerUrl : cfg.ServerUrl + "/") + "api/captures/" + cfg.CaptureSession + "/net", cfg.ServerUrl);
                    Log.W("network recorder installed, session " + cfg.CaptureSession);
                }
                catch (Exception ex) { Log.Activate(); Log.W("NET-WARN network recorder not installed: " + ex.Message); }
            }
            SignalReady();
            Main(outDir);
        }
        catch (Exception ex) { Log.Activate(); Log.W("HOOK FATAL " + ex); SignalReady(); }
    }

    /// <summary>Lets the process run: a hidden start (launcher --hidden) or the parent hook (ChildProcessHook) created it suspended and waits for the named event; CreateAndInject children are woken by EasyHook.</summary>
    private void SignalReady()
    {
        try
        {
            if (System.Threading.EventWaitHandle.TryOpenExisting(@"Local\SKYNET_HOOK_READY_" + Process.GetCurrentProcess().Id, out var ev)) { ev.Set(); ev.Dispose(); Log.W("hidden start: ready event signalled (patched before resume)"); if (!_child) StartWindowHider(); return; }
        }
        catch (Exception ex) { Log.W("ready event: " + ex.Message); }
        try { RemoteHooking.WakeUpProcess(); } catch { }
    }

    // The game shows its own console window explicitly (measured: STARTF_USESHOWWINDOW/SW_HIDE and CREATE_NO_WINDOW leave it visible),
    // so in a hidden start (ShowWindow=false) every visible top-level window of this process is hidden again, polled for the process lifetime.
    private static void StartWindowHider()
    {
        var t = new System.Threading.Thread(() =>
        {
            var pid = (uint)Process.GetCurrentProcess().Id; var first = 0L; var hidden = 0;
            var t0 = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    WinApi.EnumWindows((h, l) =>
                    {
                        WinApi.GetWindowThreadProcessId(h, out var p);
                        if (p == pid && WinApi.IsWindowVisible(h)) { WinApi.ShowWindow(h, 0); hidden++; if (first == 0) { first = t0.ElapsedMilliseconds; Log.W("hidden start: hid first window at +" + first + " ms after resume"); } }
                        return true;
                    }, IntPtr.Zero);
                }
                catch { }
                Thread.Sleep(15);
            }
        }) { IsBackground = true, Name = "skynet-hide-windows" };
        t.Start();
    }

    private static class WinApi
    {
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    }

    private void Main(string outDir)
    {
        // The hits table is rewritten every 2 s for as long as the game runs; the process ending ends this thread.
        while (true)
        {
            // a child process that did not arm a steam_api64.dll writes nothing
            if (!_child || Interlocked.Read(ref ShimStats.Iat) > 0)
            {
                try { File.WriteAllText(Path.Combine(outDir, _hitsFile), Factory.HitsTsv()); }
                catch (Exception ex) { Log.W("hits table: " + ex.Message); }
                try { ShimImports.MaybeLogStats(); } catch { }
            }
            Thread.Sleep(2000);
        }
    }
}
