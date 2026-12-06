using EasyHook;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// Starts the game exe with SKYNET.Hook.dll (x64 exe) or SKYNET.Hook.x86.dll (32-bit exe, chosen by <see cref="LaunchOptions.Arch"/>) injected (the hook arms the game's own steam_api64.dll copies: only their import slots change, in memory).
/// Injection arguments: the log folder, the process role, the log-file suffix and the parent pid (0 here; the hook injects itself into the game's child processes, see ChildProcessHook).
/// A hidden start creates the game suspended with SW_HIDE, injects, waits for the hook's ready event (named
/// Local\SKYNET_HOOK_READY_&lt;pid&gt;, signalled once the steam_api64.dll copies are armed) and only then resumes the game;
/// the hook also keeps the game's console window hidden (see HiddenStart).
/// </summary>
internal static class HookInjector
{
    public static int Start(GameEntry game, string gameArgs, string win64, LaunchOptions options)
    {
        var baseDir = LongPath.Normalize(AppContext.BaseDirectory);
        FileUnblocker.UnblockFolder(baseDir);
        // EasyHook resolves its native helpers (EasyHook32/64.dll, EasyHook*Svc.exe) from DependencyPath, which defaults to the folder the
        // launcher was started from; when that folder is reached through a short path the injection fails with Code 15.
        Config.DependencyPath = baseDir;
        Config.HelperLibraryLocation = baseDir;
        var hookDll = Path.Combine(baseDir, "SKYNET.Hook.dll");
        if (!File.Exists(hookDll)) throw new FileNotFoundException("SKYNET.Hook.dll is missing beside the launcher", hookDll);
        var hook = LongPath.Normalize(HookShadow.Prepare(hookDll, Path.Combine(baseDir, "EasyHook.dll")));
        if (options.Arch == HookArch.X86)
        {
            // A 32-bit game never starts without its own hook: a missing file is an error here, not a fallback to the x64 build (which cannot be loaded into it).
            var missing = MissingX86Files(baseDir);
            if (missing != null) throw new FileNotFoundException(missing + " is missing beside the launcher, so the 32-bit game was not started", Path.Combine(baseDir, missing));
            hook = LongPath.Normalize(HookShadow.X86Of(hook) ?? throw new FileNotFoundException(HookShadow.X86HookName + " is missing in the hook shadow folder", hook));
            // The 32-bit hook finds EasyHook32.dll for the children it follows through the injector's folder (a defensive default: the injection itself carries it).
            Environment.SetEnvironmentVariable("SKYNET_LAUNCHER_DIR", baseDir.TrimEnd('\\'));
        }
        App.LogToFile($"inject: {game.Name} is a {(options.Arch == HookArch.X86 ? "32-bit game, x86" : "64-bit game, x64")} hook chosen ({Path.GetFileName(hook)})"); // i18n-ignore: launcher.log line, English by design

        var exePath = LongPath.Normalize(game.ExecutablePath);
        win64 = LongPath.Normalize(win64);
        var outDir = LongPath.NormalizeFolder(IniWriter.SkynetDir(game));
        // The original steam_api64.dll's SteamAPI_RestartAppIfNecessary(id) compares this variable with the id the GAME passes (its own id): anything else makes it
        // run steam://run/<id> and return true, and the game quits. What the game is TOLD its id is (ReportedAppId, ISteamUtils::GetAppID) is the hook's business.
        Environment.SetEnvironmentVariable("SteamAppId", game.AppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", game.AppId.ToString());

        int pid;
        var (waitModules, settleMs, fromEnv) = ResolveWait(options.Compat);
        if (waitModules.Count > 0)
        {
            // Delayed injection: the game starts normally and the hook goes in once the modules are loaded, plus a short settle.
            pid = HiddenStart.StartNormal(exePath, gameArgs, win64, options.Hidden, out var hThread0, out var hProcess0);
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var found = WaitForModules(pid, waitModules, 30000);
                var waited = sw.ElapsedMilliseconds;
                if (settleMs > 0) System.Threading.Thread.Sleep(settleMs);
                var label = !fromEnv && waitModules.Any(m => string.Equals(m, "clr.dll", StringComparison.OrdinalIgnoreCase)) ? "CLR" : string.Join(",", waitModules);
                App.LogToFile($"inject: waited for {label} ({waited} ms){(found ? "" : " (timeout, injecting anyway)")}{(settleMs > 0 ? (fromEnv ? $" + {settleMs} ms delay" : $" + {settleMs} ms settle") : "")}");
                using var ready = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
                RemoteHooking.Inject(pid, InjectionOptions.Default, hook, hook, outDir, options.Role, options.LogSuffix, 0);
                ready.WaitOne(10000);
            }
            catch { HiddenStart.Terminate(hProcess0); throw; }
            finally { HiddenStart.Close(hThread0); HiddenStart.Close(hProcess0); }
            return pid;
        }
        if (!options.Hidden)
        {
            RemoteHooking.CreateAndInject(exePath, gameArgs, 0, InjectionOptions.Default, hook, hook, out pid,
                outDir, options.Role, options.LogSuffix, 0);
        }
        else
        {
            pid = HiddenStart.StartSuspendedHidden(exePath, gameArgs, win64, out var hThread, out var hProcess);
            try
            {
                using var ready = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
                RemoteHooking.Inject(pid, InjectionOptions.Default, hook, hook, outDir, options.Role, options.LogSuffix, 0);
                ready.WaitOne(60000);
                HiddenStart.Resume(hThread);
            }
            catch { HiddenStart.Terminate(hProcess); throw; }
            finally { HiddenStart.Close(hThread); HiddenStart.Close(hProcess); }
        }
        return pid;
    }

    /// <summary>Name of the first file the 32-bit hook needs that is not beside the launcher (the hook itself, EasyHook32.dll, its WOW64 helper EasyHook32Svc.exe), null when all are there.</summary>
    internal static string? MissingX86Files(string? baseDir = null)
    {
        baseDir ??= LongPath.Normalize(AppContext.BaseDirectory);
        foreach (var f in new[] { HookShadow.X86HookName, "EasyHook32.dll", "EasyHook32Svc.exe" })
            if (!File.Exists(Path.Combine(baseDir, f))) return f;
        return null;
    }

    /// <summary>Settle after the awaited modules are loaded when the hint does not say (the game's own runtime start-up must be done before the hook goes in).</summary>
    public const int DefaultSettleMs = 300;

    /// <summary>
    /// What to wait for before injecting: the env overrides (SKYNET_INJECT_WAIT_MODULE one module, SKYNET_INJECT_DELAY_MS its extra delay) win over the server's hint;
    /// no override and no hint = no wait (the hook goes in while the game is still suspended, as always).
    /// </summary>
    internal static (List<string> Modules, int SettleMs, bool FromEnv) ResolveWait(GameCompatHint? hint)
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_INJECT_WAIT_MODULE");
        if (!string.IsNullOrWhiteSpace(env))
        {
            int.TryParse(Environment.GetEnvironmentVariable("SKYNET_INJECT_DELAY_MS"), out var delay);
            return (new List<string> { env.Trim() }, Math.Max(0, delay), true);
        }
        if (hint is { InjectAfterModules.Count: > 0 })
            return (hint.InjectAfterModules.ToList(), hint.InjectSettleMs > 0 ? hint.InjectSettleMs : DefaultSettleMs, false);
        return (new List<string>(), 0, false);
    }

    /// <summary>
    /// Polls the module list of the process every 50 ms until all the named modules are loaded; false on timeout. Throws when the process exits first.
    /// A 32-bit (WOW64) target is listed with EnumProcessModulesEx(LIST_MODULES_ALL): Process.Modules of a 64-bit launcher never shows its 32-bit modules, so the wait would run out the whole
    /// timeout and the hook would go in 30 s late. ERROR_PARTIAL_COPY (the loader has not run yet) is retried; any other error that persists for a second ends the wait at once instead of a blind timeout.
    /// (The default for a 32-bit target stays the suspended path of Start: inject before the game's first instruction, no module wait.)
    /// </summary>
    internal static bool WaitForModules(int pid, IReadOnlyList<string> modules, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hardFailSince = -1L;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                if (p.HasExited) throw new InvalidOperationException("the game exited before the hook was injected");
                var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var wow = ModuleList.IsWow64(pid);
                if (wow == null)   // cannot tell 32 from 64 bit: never fall back to Process.Modules, it would be blind to a WOW64 target
                {
                    if (hardFailSince < 0) hardFailSince = sw.ElapsedMilliseconds;
                    else if (sw.ElapsedMilliseconds - hardFailSince > 1000) { App.LogToFile("inject: cannot open the game process to tell whether it is 32-bit, not waiting"); return false; }
                    System.Threading.Thread.Sleep(50);
                    continue;
                }
                if (wow == true)
                {
                    var names = ModuleList.Names(pid, out var err);
                    if (names == null)
                    {
                        if (err != ModuleList.ErrPartialCopy)
                        {
                            if (hardFailSince < 0) hardFailSince = sw.ElapsedMilliseconds;
                            else if (sw.ElapsedMilliseconds - hardFailSince > 1000) { App.LogToFile($"inject: module list of the 32-bit game failed (error {err}), not waiting"); return false; }
                        }
                        System.Threading.Thread.Sleep(50);
                        continue;
                    }
                    hardFailSince = -1;
                    foreach (var n in names) loaded.Add(n);
                }
                else foreach (System.Diagnostics.ProcessModule m in p.Modules) loaded.Add(m.ModuleName);
                if (modules.All(loaded.Contains)) return true;
            }
            catch (InvalidOperationException) { throw; }
            catch (ArgumentException) { throw new InvalidOperationException("the game exited before the hook was injected"); }
            catch { }
            System.Threading.Thread.Sleep(50);
        }
        return false;
    }
}
