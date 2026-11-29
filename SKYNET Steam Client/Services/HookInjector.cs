using EasyHook;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// Starts the game exe with SKYNET.Hook.dll injected (the game's own steam_api64.dll loads and is patched in memory).
/// Injection arguments: the log folder, the process role and the log-file suffix (see HookEntryPoint).
/// A hidden start creates the game suspended with SW_HIDE, injects, waits for the hook's ready event (named
/// Local\SKYNET_HOOK_READY_&lt;pid&gt;, signalled once steam_api64.dll is patched) and only then resumes the game;
/// the hook also keeps the game's console window hidden (see HiddenStart).
/// </summary>
internal static class HookInjector
{
    public static int Start(GameEntry game, string gameArgs, string win64, LaunchOptions options)
    {
        var baseDir = LongPath.Normalize(AppContext.BaseDirectory);
        // EasyHook resolves its native helpers (EasyHook32/64.dll, EasyHook*Svc.exe) from DependencyPath, which defaults to the folder the
        // launcher was started from; when that folder is reached through a short path the injection fails with Code 15.
        Config.DependencyPath = baseDir;
        Config.HelperLibraryLocation = baseDir;
        var hookDll = Path.Combine(baseDir, "SKYNET.Hook.dll");
        if (!File.Exists(hookDll)) throw new FileNotFoundException("SKYNET.Hook.dll is missing beside the launcher", hookDll);
        var hook = LongPath.Normalize(HookShadow.Prepare(hookDll, Path.Combine(baseDir, "EasyHook.dll")));

        var exePath = LongPath.Normalize(game.ExecutablePath);
        win64 = LongPath.Normalize(win64);
        var outDir = LongPath.NormalizeFolder(IniWriter.SkynetDir(game));
        var reportedAppId = game.CompatibilityAppId != 0 ? game.CompatibilityAppId : game.AppId;
        Environment.SetEnvironmentVariable("SteamAppId", reportedAppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", reportedAppId.ToString());

        int pid;
        if (!options.Hidden)
        {
            RemoteHooking.CreateAndInject(exePath, gameArgs, 0, InjectionOptions.Default, hook, hook, out pid,
                outDir, options.Role, options.LogSuffix);
        }
        else
        {
            pid = HiddenStart.StartSuspendedHidden(exePath, gameArgs, win64, out var hThread, out var hProcess);
            try
            {
                using var ready = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
                RemoteHooking.Inject(pid, InjectionOptions.Default, hook, hook, outDir, options.Role, options.LogSuffix);
                ready.WaitOne(60000);
                HiddenStart.Resume(hThread);
            }
            catch { HiddenStart.Terminate(hProcess); throw; }
            finally { HiddenStart.Close(hThread); HiddenStart.Close(hProcess); }
        }
        return pid;
    }
}
