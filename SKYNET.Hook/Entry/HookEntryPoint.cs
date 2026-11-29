using System.Diagnostics;
using System.Runtime.InteropServices;
using EasyHook;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Injected into the game exe by the launcher. While the process is still suspended it loads the game's own steam_api64.dll copies and patches only their
/// import slots (ShimImports) so that the original DLL finds an in-memory steamclient64 (SteamClientShim) that answers the Steamworks calls from the SKYNET server. Writes steam_api[.suffix].log and
/// steam_api[.suffix].hits.tsv (the slots the game called) into the SKYNET folder beside the game executable.
/// </summary>
public sealed class HookEntryPoint : IEntryPoint
{
    private string _hitsFile = "steam_api.hits.tsv";

    // Injection arguments (all primitives, set by the launcher): outDir = log folder, role = client|dedicated, logSuffix = steam_api.<suffix>.log.
    public HookEntryPoint(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix)
    {
    }

    public void Run(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix)
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName)!;
            var cfg = HookConfig.Resolve(HookConfig.DefaultIniPath(exeDir), role, logSuffix);
            _hitsFile = cfg.HitsFileName;
            Log.Open(outDir, cfg.LogFileName);
            N.DataDir = outDir;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Log.W("UNHANDLED EXCEPTION (terminating=" + e.IsTerminating + "): " + e.ExceptionObject); } catch { } };
            Srv.C = new Cfg { Server = cfg.ServerUrl, AccountId = cfg.AccountId, Persona = cfg.PersonaName, Instance = cfg.ClientInstanceId,
                AppId = cfg.AppId, ReportedAppId = cfg.ReportedAppId, Language = cfg.Language, Role = cfg.Role, UseActiveWebUser = cfg.UseActiveWebUser };
            RemoteStorage.Init(cfg.AccountId);
            Log.W("hook up in pid " + Process.GetCurrentProcess().Id + " config: " + cfg);
            Log.W("specs: " + SpecStore.Names().Count + " embedded");
            // The game calls SteamAPI_Init microseconds after it loads steam_api64.dll, so everything is armed while the process is still suspended:
            // the fake steamclient64 is built, every steam_api64.dll under the game folder is loaded (by full path) and its IAT patched,
            // and only then the game runs (a later LoadLibrary of the same file, by path or by name, reuses the patched module). No export and no
            // system function is patched or hooked: the original steam_api64.dll runs unmodified except for its import slots.
            try { ShimImports.Install(); ShimImports.Arm(exeDir, cfg.AppId); }
            catch (Exception ex) { Log.W("ERROR SHIM-FATAL install/arm failed, the launch is aborted: " + ex); Process.GetCurrentProcess().Kill(); return; }
            SignalReady();
            Main(outDir);
        }
        catch (Exception ex) { Log.W("HOOK FATAL " + ex); SignalReady(); }
    }

    /// <summary>Lets the process run: a hidden start (launcher --hidden) created it suspended and waits for the named event; CreateAndInject children are woken by EasyHook.</summary>
    private static void SignalReady()
    {
        try
        {
            if (System.Threading.EventWaitHandle.TryOpenExisting(@"Local\SKYNET_HOOK_READY_" + Process.GetCurrentProcess().Id, out var ev)) { ev.Set(); ev.Dispose(); Log.W("hidden start: ready event signalled (patched before resume)"); StartWindowHider(); return; }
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
            try { File.WriteAllText(Path.Combine(outDir, _hitsFile), Factory.HitsTsv()); }
            catch (Exception ex) { Log.W("hits table: " + ex.Message); }
            try { ShimImports.MaybeLogStats(); } catch { }
            Thread.Sleep(2000);
        }
    }
}
