using System.Diagnostics;
using SKYNET.Client.Diag;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
namespace SKYNET.Aether.Client.Services.Inject;

/// <summary>
/// <see cref="ILauncherRunner"/> that drives <see cref="GameInjector"/> directly (plan-A17 S3) instead of
/// shelling out to the legacy launcher's <c>--launch</c> CLI, gated by <c>SKYNET_NATIVE_INJECT=1</c>
/// (<c>ShellView.cs</c>); x64 PLAY only, folding the hidden-suspended and delayed-for-compat-hint forms
/// (plan-A17 §4 rows 1-3). STOP needs no change: <c>LaunchBridge</c> already stops by the pid its own
/// report-pid file names, and that pid is now the game's own pid the instant <see cref="Spawn"/> returns --
/// there is no separate launcher process any more for this path. Hang detection (plan-A17 S4) is in-process:
/// a diagnosed launch gets its own <see cref="RunObserver"/>, constructed before the game starts (so its log-
/// family snapshot is not skewed) and attached to the real game <see cref="Process"/> the instant <see cref="GameInjector"/>
/// returns it -- no <c>--status-file</c>, no polling, see <see cref="GameProcessSpawned.Observer"/> and
/// <c>LaunchBridge.Play</c>'s own wiring of it. The admin network/GC capture toggles (<c>RealSteamCapture</c>'s
/// equivalent, S6) are not implemented by this path yet: a launch that asks for that, or whose
/// exe is not a 64-bit image (x86 is S5), or whose native injection files are not shipped beside the client
/// yet, transparently falls back to the legacy CLI runner instead of silently losing the feature --
/// <see cref="LaunchBridge"/>/<c>CaptureTracker</c> (which stays on its own, always-legacy runner; S6 is
/// untouched by this slice) see no difference either way.
/// </summary>
internal sealed class NativeOrLegacyRunner : ILauncherRunner
{
    private readonly ILauncherRunner _legacy;
    private readonly Func<string, GameEntry?> _gameById;
    private readonly Func<AppConfig> _readApp;
    private readonly Func<WebUser?> _currentUser;

    public NativeOrLegacyRunner(ILauncherRunner legacy, Func<string, GameEntry?> gameById, Func<AppConfig> readApp, Func<WebUser?> currentUser)
    {
        _legacy = legacy;
        _gameById = gameById;
        _readApp = readApp;
        _currentUser = currentUser;
    }

    public string? FindLauncher() => _legacy.FindLauncher();

    public ISpawned? Spawn(IReadOnlyList<string> args, out LocText? error)
    {
        var native = NativeLauncherRunner.TrySpawn(args, _gameById, _readApp, _currentUser, out var unsupported, out error);
        if (native != null) return native;
        return unsupported ? _legacy.Spawn(args, out error) : null; // unsupported: fall back silently; a real native failure is reported as-is, never masked
    }
}

/// <summary>
/// The actual <c>--launch</c>/<c>--report-pid</c>/<c>--result-file</c> arg parsing (the exact shape
/// <c>LaunchBridge.Play</c> already builds, see <c>Services\Play\LaunchBridge.cs</c>) and the
/// <see cref="GameInjector"/> call. A static helper, not a class the caller needs to keep state in.
/// </summary>
internal static class NativeLauncherRunner
{
    public static ISpawned? TrySpawn(IReadOnlyList<string> args, Func<string, GameEntry?> gameById, Func<AppConfig> readApp, Func<WebUser?> currentUser, out bool unsupported, out LocText? error)
    {
        unsupported = false;
        error = null;

        string? gameId = null, reportFile = null, resultFile = null;
        var diagnoseRequested = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--launch": gameId = args[++i]; break;
                case "--report-pid": reportFile = args[++i]; break;
                case "--result-file": resultFile = args[++i]; break;
                case "--status-file": ++i; diagnoseRequested = true; break; // the file path itself; --diagnose on|off follows as its own pair
                case "--diagnose": if (args[++i] == "on") diagnoseRequested = true; break;
            }
        }
        // Not a --launch call at all (e.g. --capture-real): not this runner's job, regardless of which ILauncherRunner it was handed to.
        if (gameId is null) { unsupported = true; return null; }

        var game = gameById(gameId);
        if (game is null) { unsupported = true; return null; } // let the legacy CLI give its own "unknown game" answer

        var app = readApp();
        if ((app.NetworkCapture || app.GcCapture) && currentUser()?.IsAdmin == true) { unsupported = true; return null; } // admin capture: S6, not this slice
        if (!IsX64Exe(game.ExecutablePath)) { unsupported = true; return null; } // x86 (S5) or unreadable: the legacy path already handles both correctly
        if (!NativeFilesPresent(LongPath.Normalize(AppContext.BaseDirectory))) { unsupported = true; return null; } // not shipped in this build yet: fall back cleanly, before any side effect

        if (!game.ExeExists) return Fail(resultFile, new LocText("Launch.NotFound", game.ExecutablePath), out error);

        var appId = GameAppId.Resolve(game);
        if (appId == 0) return Fail(resultFile, new LocText("Launch.NoAppId", game.Name, game.ExecutablePath), out error);
        game.AppId = appId;

        try { IniWriter.Write(game, app, currentUser()); }
        catch (Exception ex) { return Fail(resultFile, new LocText("Launch.IniFailed", ex.Message), out error); }

        var baseDir = LongPath.Normalize(AppContext.BaseDirectory);
        var outDir = LongPath.NormalizeFolder(IniWriter.SkynetDir(game));
        // The original steam_api64.dll's SteamAPI_RestartAppIfNecessary(id) compares this with the id the GAME passes: see HookInjector.Start's own comment.
        Environment.SetEnvironmentVariable("SteamAppId", game.AppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", game.AppId.ToString());

        var (waitModules, settleMs) = ResolveWait(app, appId);
        var workDir = string.IsNullOrWhiteSpace(game.ExeFolder) ? Path.GetDirectoryName(game.ExecutablePath)! : game.ExeFolder;

        // plan-A17 S4: the observer is built BEFORE the game starts (RunObserver's ctor snapshots the hook log
        // family's current lengths, exactly as GameLauncher.Launch already does for the legacy CLI path), then
        // attached to the real Process once GameInjector returns it. No status file: LaunchBridge wires its
        // VerdictChanged/Finished events straight into GameRun.Diag/FinalDiag (see GameProcessSpawned.Observer).
        RunObserver? observer = null;
        if (diagnoseRequested)
        {
            try { observer = new RunObserver(game, logSuffix: "", null); observer.DumpEnabled = game.Ini.DiagnoseDump; }
            catch { observer?.Dispose(); observer = null; }
        }

        GameInjector.StartResult result;
        using (SteamEnvironment.Apply())
            result = GameInjector.Start(game.ExecutablePath, game.LaunchArguments, workDir, baseDir, outDir, "client", "", waitModules, settleMs);

        if (!result.Ok)
        {
            observer?.Dispose();
            return Fail(resultFile, new LocText("Launch.InjectFailed", result.Error ?? ""), out error);
        }

        var proc = result.Process!;
        if (reportFile != null) { try { File.WriteAllText(reportFile, proc.Id.ToString()); } catch { } } // the pid is already known: LaunchBridge.WaitForReport's poll finds it at once
        try { observer?.Attach(proc); } catch { observer?.Dispose(); observer = null; }
        GameWindowActivator.BringToFrontWhenReady(proc);
        return new GameProcessSpawned(proc, observer);
    }

    private static ISpawned? Fail(string? resultFile, LocText failure, out LocText? error)
    {
        if (resultFile != null) CliResult.Failure(failure).Write(resultFile); // LaunchBridge reads this through CliResult.Read only after the launcher "exits"; here it reads it once the ISpawned null short-circuits
        error = failure;
        return null;
    }

    /// <summary>True for an AMD64 PE image; false (and therefore a legacy-path fallback, never a reimplementation of GameLauncher.CheckArch's Any-CPU/CLR-header nuance) for anything else, including a real 32-bit exe, an Any-CPU exe that runs 32-bit, or a file that cannot be read.</summary>
    private static bool IsX64Exe(string exePath)
    {
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return false;
            fs.Position = 0x3C;
            var peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 > fs.Length) return false;
            fs.Position = peOffset;
            if (br.ReadUInt32() != 0x00004550) return false;
            return br.ReadUInt16() == 0x8664;
        }
        catch { return false; }
    }

    private static bool NativeFilesPresent(string baseDir)
    {
        foreach (var name in new[] { "SKYNET.Hook.dll", "EasyHook.dll", GameInjector.BootstrapDllName, GameInjector.BridgeDllName, GameInjector.EasyLoadDllName, GameInjector.EasyHookSvcName })
            if (!File.Exists(Path.Combine(baseDir, name))) return false;
        return true;
    }

    /// <summary>The env overrides (<c>SKYNET_INJECT_WAIT_MODULE</c>/<c>SKYNET_INJECT_DELAY_MS</c>) win over the server's compat hint; the hint itself is read from the cached <c>AppConfig.CompatHints</c> the legacy launcher already fetched and saved on an earlier run (a fresh server round-trip here is a later slice's job, not this one's) -- mirrors <c>HookInjector.ResolveWait</c>.</summary>
    private static (List<string> Modules, int SettleMs) ResolveWait(AppConfig app, uint appId)
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_INJECT_WAIT_MODULE");
        if (!string.IsNullOrWhiteSpace(env))
        {
            int.TryParse(Environment.GetEnvironmentVariable("SKYNET_INJECT_DELAY_MS"), out var delay);
            return (new List<string> { env.Trim() }, Math.Max(0, delay));
        }
        if (app.CompatHints != null && app.CompatHints.TryGetValue(appId.ToString(), out var hint) && hint.InjectAfterModules.Count > 0)
            return (hint.InjectAfterModules.ToList(), hint.InjectSettleMs > 0 ? hint.InjectSettleMs : GameInjector.DefaultSettleMs);
        return (new List<string>(), 0);
    }

    /// <summary>Wraps the game process itself (there is no separate launcher process on this path) -- same shape as <c>ProcessRunner.SpawnedProcess</c>, plus the in-process observer of a diagnosed run (plan-A17 S4).</summary>
    private sealed class GameProcessSpawned : ISpawned, IObservedSpawned
    {
        private readonly Process _p;
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Non-null only when the launch was diagnosed (plan-A17 S4): <see cref="LaunchBridge"/> wires its events directly, no status file.</summary>
        public RunObserver? Observer { get; }

        /// <summary>
        /// <paramref name="p"/> arrives with <c>EnableRaisingEvents</c> already <c>true</c>:
        /// <see cref="GameInjector.StartHiddenSuspended"/>/<c>StartDelayed</c> arm it themselves, while the target
        /// was still provably alive (suspended, pre-<c>ResumeThread</c>), so the handle <c>EnableRaisingEvents</c>
        /// caches is guaranteed real -- not one opened by a fresh, racy <c>Process.GetProcessById(pid)</c> lookup
        /// after the fact. Setting it again here is a documented no-op when already true (no new <c>OpenProcess</c>
        /// call), so the statements below are now safe regardless of how fast the game exits or crashes; the same
        /// already-cached handle is what later makes <see cref="RunObserver.Step"/>'s own <c>ExitCode</c> read safe
        /// too (verdict-D20b: that read, racing the same gap, is what turned a real crash into a false "ok" verdict
        /// 9/10 times). The <c>catch</c> below is kept only as a defensive fallback for some other, unrelated cause.
        /// </summary>
        public GameProcessSpawned(Process p, RunObserver? observer)
        {
            _p = p;
            Observer = observer;
            Id = p.Id;
            try
            {
                p.Exited += (_, _) => Done();
                p.EnableRaisingEvents = true; // already true (see above): a no-op, not a fresh OpenProcess
                if (p.HasExited) Done();
            }
            catch (InvalidOperationException)
            {
                // Defensive fallback only -- should not be reachable now that p's handle is cached while the
                // target was provably still alive. Reported the same way Done() already treats an unreadable
                // ExitCode (fallback -1): an immediate, graceful "already exited", never an exception that would
                // otherwise propagate unhandled through TrySpawn/NativeOrLegacyRunner/LaunchBridge.Play.
                Done();
            }
        }

        private void Done()
        {
            int code;
            try { code = _p.ExitCode; } catch { code = -1; }
            _exit.TrySetResult(code);
        }

        public int Id { get; }
        public bool HasExited => _exit.Task.IsCompleted;
        public Task<int> Exit => _exit.Task;
        public void Kill() { try { _p.Kill(); } catch { /* already gone */ } }
    }
}
