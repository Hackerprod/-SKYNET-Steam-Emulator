using EasyHook;
using SKYNET.Hook;

namespace SKYNET.Client.Services;

/// <summary>
/// Starts dota2.exe with SKYNET.Hook.dll injected (the original steam_api64.dll loads and is patched in memory) instead of the
/// emulator payload. Selected by AppConfig.UseHook; used by GameLauncher.Launch for client and dedicated launches alike.
/// Per-launch data comes from the environment of this process (inherited by the game): SKYNET_PROCESS_ROLE, SKYNET_LOG_SUFFIX,
/// SKYNET_DEDICATED_* and SKYNET_SHOW_WINDOW=false (hidden start: suspended + SW_HIDE, resumed only after the payload patched
/// steam_api64.dll, see HiddenStart; the payload also keeps the game's console window hidden).
/// SKYNET.Hook.dll and EasyHook.dll are injected from a shadow copy under %TEMP%, so a rebuild never hits a locked file.
/// </summary>
internal static class HookInjector
{
    public static string HookDll => Path.Combine(AppContext.BaseDirectory, "SKYNET.Hook.dll");

    public static bool ShowWindow =>
        !string.Equals(Environment.GetEnvironmentVariable("SKYNET_SHOW_WINDOW"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Optional spec override folder: meta\ beside the launcher (the specs are embedded in SKYNET.Hook.dll otherwise).</summary>
    private static string SpecDir { get { var d = Path.Combine(AppContext.BaseDirectory, "meta"); return Directory.Exists(d) ? d : ""; } }

    public static int Start(string exe, string gameArgs, string win64)
    {
        if (!File.Exists(HookDll)) throw new FileNotFoundException("SKYNET.Hook.dll is missing beside the launcher", HookDll);
        var easyHook = Path.Combine(AppContext.BaseDirectory, "EasyHook.dll");
        var hook = PayloadShadow.Prepare(Path.Combine("SKYNETSteamClient", "hook-shadow"), HookDll, easyHook);

        var ini = HookConfig.DefaultIniPath(win64);      // written by IniWriter just before
        var role = HookConfig.ResolveRole("", gameArgs); // env SKYNET_PROCESS_ROLE first, then -dedicated; passed explicitly
        var logSuffix = HookConfig.SanitiseSuffix(Environment.GetEnvironmentVariable("SKYNET_LOG_SUFFIX") ?? "");
        var cfg = HookConfig.Resolve(ini, "", "", "", "", role, logSuffix, gameArgs);
        var outDir = Path.Combine(win64, "SKYNET");
        Directory.CreateDirectory(outDir);
        try { File.Delete(Path.Combine(outDir, cfg.StopFileName)); } catch { }
        Environment.SetEnvironmentVariable("SteamAppId", cfg.ReportedAppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", cfg.ReportedAppId.ToString());

        const int stage = 4, stage1Secs = 60;
        int pid;
        if (ShowWindow)
        {
            RemoteHooking.CreateAndInject(exe, gameArgs, 0, InjectionOptions.Default, hook, hook, out pid,
                outDir, SpecDir, ini, "", "", "", "", stage, stage1Secs, 1, role, logSuffix);
        }
        else
        {
            pid = HiddenStart.StartSuspendedHidden(exe, gameArgs, win64, out var hThread, out var hProcess);
            try
            {
                using var ready = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
                RemoteHooking.Inject(pid, InjectionOptions.Default, hook, hook,
                    outDir, SpecDir, ini, "", "", "", "", stage, stage1Secs, 1, role, logSuffix);
                ready.WaitOne(60000);
                HiddenStart.Resume(hThread);
            }
            catch { HiddenStart.Terminate(hProcess); throw; }
            finally { HiddenStart.Close(hThread); HiddenStart.Close(hProcess); }
        }
        return pid;
    }
}
