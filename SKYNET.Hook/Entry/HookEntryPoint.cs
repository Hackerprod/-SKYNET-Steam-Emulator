using System.Diagnostics;
using System.Runtime.InteropServices;
using EasyHook;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Injected into the game exe by the launcher. Loads the game's own steam_api64.dll while the process is still suspended,
/// memory-patches its exports (Hooks) and answers the Steamworks calls from the SKYNET server. Writes steam_api[.suffix].log and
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
            Srv.C = new Cfg { Server = cfg.ServerUrl, AccountId = cfg.AccountId, Persona = cfg.PersonaName, Instance = cfg.ClientInstanceId,
                AppId = cfg.AppId, ReportedAppId = cfg.ReportedAppId, Language = cfg.Language, Role = cfg.Role, UseActiveWebUser = cfg.UseActiveWebUser };
            RemoteStorage.Init(outDir, cfg.AccountId);
            Log.W("hook up in pid " + Process.GetCurrentProcess().Id + " config: " + cfg);
            Log.W("specs: " + SpecStore.Names().Count + " embedded");
            // The game calls SteamAPI_Init microseconds after it loads steam_api64.dll, so polling for the module is a lost race
            // (measured: "SteamAPI_Init failed" at +0.01 s of the game log). Load the SAME file ourselves while the process is
            // still suspended and patch it before the main thread runs; the game's later LoadLibrary reuses this module.
            IntPtr pre = IntPtr.Zero;
            try
            {
                pre = N.LoadLibrary(Path.Combine(exeDir, "steam_api64.dll"));
                Log.W("pre-wake LoadLibrary(steam_api64.dll) = 0x" + ((long)pre).ToString("X"));
                if (pre != IntPtr.Zero) { var n0 = Hooks.Install(pre); foreach (var r in Hooks.Report) Log.W("hook: " + r); Log.W("pre-wake hooks installed: " + n0 + "/" + Hooks.Report.Count); _preInstalled = true; }
            }
            catch (Exception ex) { Log.W("pre-wake patch failed: " + ex.Message); }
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

    private bool _preInstalled;

    private void Main(string outDir)
    {
        IntPtr mod;
        var sw = Stopwatch.StartNew();
        while ((mod = N.GetModuleHandle("steam_api64.dll")) == IntPtr.Zero)
        {
            if (sw.Elapsed.TotalSeconds > 180) { Log.W("steam_api64.dll never loaded"); return; }
            Thread.Sleep(1);
        }
        Log.W("steam_api64.dll loaded after " + sw.ElapsedMilliseconds + " ms base=0x" + ((long)mod).ToString("X"));
        if (!_preInstalled)
        {
            var n = Hooks.Install(mod);
            foreach (var r in Hooks.Report) Log.W("hook: " + r);
            Log.W("LATE hooks installed (after game load): " + n + "/" + Hooks.Report.Count);
        }

        // The hits table is rewritten every 2 s for as long as the game runs; the process ending ends this thread.
        while (true)
        {
            try { File.WriteAllText(Path.Combine(outDir, _hitsFile), Factory.HitsTsv()); }
            catch (Exception ex) { Log.W("hits table: " + ex.Message); }
            Thread.Sleep(2000);
        }
    }
}
