using System.Diagnostics;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

public sealed class LaunchResult
{
    public bool Success { get; set; }
    /// <summary>English text of the failure (logs, self-checks); the dialogs show <see cref="ErrorDisplay"/>.</summary>
    public string? Error { get; set; }
    /// <summary>The failure as a message code, when it has one.</summary>
    public LocText? ErrorText { get; set; }
    /// <summary>The failure in the interface language (the English text when it has no code).</summary>
    public string? ErrorDisplay => ErrorText?.Display ?? Error;
    public Process? Process { get; set; }

    public static LaunchResult Fail(string error) => new() { Success = false, Error = error };
    public static LaunchResult Fail(LocText error) => new() { Success = false, Error = error.English, ErrorText = error };
    public static LaunchResult Ok(Process p) => new() { Success = true, Process = p };
}

/// <summary>Which build of the hook goes into a game: SKYNET.Hook.dll (x64 exe) or SKYNET.Hook.x86.dll (32-bit exe).</summary>
public enum HookArch { X64, X86 }

/// <summary>How a launch differs from an interactive one: process role, log-file suffix and window visibility.</summary>
public sealed class LaunchOptions
{
    /// <summary>"client" or "dedicated": SKYNET.Hook answers as the game client or as the dedicated server.</summary>
    public string Role { get; set; } = "client";

    /// <summary>Log and hits file name part: steam_api.&lt;suffix&gt;.log; empty = steam_api.log.</summary>
    public string LogSuffix { get; set; } = "";

    /// <summary>Start the game with its windows hidden (dedicated servers).</summary>
    public bool Hidden { get; set; }

    /// <summary>The server's compatibility hint for the game (see GameCompatHint); set by the launcher right before the start.</summary>
    public GameCompatHint? Compat { get; set; }

    /// <summary>Overrides the game's "Diagnose problems" setting for this launch (`--diagnose on|off`); null = the setting.</summary>
    public bool? Diagnose { get; set; }

    /// <summary>Never observe this launch (a headless launch whose launcher exits at once: nobody would be left to watch).</summary>
    public bool NoObserve { get; set; }

    /// <summary>Self-check seam, set only by `--verify-diag`: the exe is started with Process.Start, without the server queries and without injection.</summary>
    public bool ObserveOnly { get; set; }

    /// <summary>The hook build of the game's exe, set by the launcher from the PE header (the gate in <see cref="GameLauncher.Launch"/>).</summary>
    public HookArch Arch { get; set; } = HookArch.X64;

    /// <summary>Self-check seam: thresholds of the observer (null = the defaults).</summary>
    public Diag.DiagThresholds? DiagThresholds { get; set; }
}

/// <summary>
/// Starts a game with SKYNET.Hook.dll injected. Nothing is written into the game folder except the SKYNET\steam_api.ini
/// settings and the logs. EasyHook creates the game suspended and loads the hook before the game's own code runs; the hook
/// arms the game's own steam_api64.dll in memory (import slots only) (see <see cref="HookInjector"/>).
/// Any x64 or 32-bit (x86) game exe can be launched (the PE header picks the hook build); its AppID comes from steam_appid.txt beside the exe, else from the library entry.
/// </summary>
public sealed class GameLauncher
{
    /// <summary>What the server said about its relay for one launch: the relay when it serves a module for the game and listens, else null; Hosts are the host patterns of the enabled modules.</summary>
    public sealed class BackendRelayAnswer
    {
        public BackendRelayAnswer(NetRelayInfo? info, IReadOnlyList<string>? hosts = null) { Info = info; Hosts = hosts ?? Array.Empty<string>(); }
        public NetRelayInfo? Info { get; }
        public IReadOnlyList<string> Hosts { get; }
    }

    public event Action<GameEntry>? GameExited;

    /// <summary>A diagnosed game changed state (raised on a pool thread; the UI marshals).</summary>
    public event Action<GameEntry, Diag.VerdictResult>? DiagStatusChanged;

    /// <summary>A diagnosed run ended (pool thread).</summary>
    public event Action<Diag.RunReport>? DiagFinished;

    /// <summary>The one boolean that decides whether anything of the diagnosis exists for a launch. Off: no observer object, no timer, no thread, no file read.</summary>
    public static bool DiagnosisEnabled(GameEntry game, LaunchOptions options) =>
        !options.NoObserve && (options.Diagnose ?? (game.Ini.DiagnoseProblems || Environment.GetEnvironmentVariable("SKYNET_DIAGNOSE") == "1"));

    public LaunchResult Launch(GameEntry game, AppConfig app, WebUser? user, string? extraArgs = null, LaunchOptions? options = null, BackendRelayAnswer? backendRelay = null)
    {
        options ??= new LaunchOptions();
        if (!game.ExeExists)
            return LaunchResult.Fail(new LocText("Launch.NotFound", game.ExecutablePath));

        // The gate: the PE header picks the hook build; what the 32-bit hook does not do yet is refused here, before anything is written or started.
        var archError = CheckArch(game.ExecutablePath, out var arch);
        if (archError != null)
            return LaunchResult.Fail(archError);
        options.Arch = arch;
        if (arch == HookArch.X86)
        {
            var gateError = CheckX86Launch(game, app, user, options);
            if (gateError != null)
                return LaunchResult.Fail(gateError);
        }

        var appId = ResolveAppId(game);
        if (appId == 0)
            return LaunchResult.Fail(new LocText("Launch.NoAppId", game.Name, game.ExecutablePath));
        game.AppId = appId;

        NetRelayInfo? trustInfo = null; string? trustServer = null;
        try
        {
            if (options.ObserveOnly) IniWriter.Write(game, app, user);   // self-check: no server query at all
            else {
            // Recording is an admin tool: it needs the toggles, an admin account and a server that answers. One session per launch is shared by the recorders;
            // the relay port is only given when the network capture is on and the server has the relay listening.
            string? captureSession = null; var relayPort = 0; bool captureNet = false, captureGc = false; IReadOnlyList<string>? relayHosts = null;
            if ((app.NetworkCapture || app.GcCapture) && user?.IsAdmin == true)
            {
                var serverUrl = IniWriter.ResolveServerUrl(game.Ini, app);
                if (app.NetworkCapture)
                {
                    var info = Task.Run(() => App.Server.GetNetRelayInfoAsync(serverUrl)).GetAwaiter().GetResult();
                    if (info != null)
                    {
                        captureNet = true;
                        if (info.Listening && info.Port > 0) relayPort = info.Port;
                    }
                }
                if (app.GcCapture && (captureNet || Task.Run(() => App.Server.IsReachableAsync(serverUrl)).GetAwaiter().GetResult()))
                    captureGc = true;
                if (captureNet || captureGc) captureSession = CaptureSessions.New(game.Name, captureGc ? "gc-" : "");
            }
            // The relay also serves the server's backend modules, for any player: when no capture set a relay and the server has an enabled module for this AppID,
            // only the hosts of the modules go through the relay, which stores them in the launch's session folder on the server like any relayed flow (nothing is kept on this PC).
            // The network capture redirects every connection instead.
            if (relayPort == 0)
            {
                // Asked here only when the caller did not ask already (a headless launch has no UI thread to spare).
                var answer = backendRelay ?? Task.Run(() => QueryBackendRelayAsync(IniWriter.ResolveServerUrl(game.Ini, app), appId)).GetAwaiter().GetResult();
                if (answer.Info != null && answer.Hosts.Count > 0) { relayPort = answer.Info.Port; relayHosts = answer.Hosts; trustInfo = answer.Info; trustServer = IniWriter.ResolveServerUrl(game.Ini, app); }
            }
            if (relayPort > 0 && captureSession == null) captureSession = CaptureSessions.New(game.Name);
            IniWriter.Write(game, app, user, captureSession, relayPort, captureNet, captureGc, relayHosts);
            }
        }
        catch (Exception ex)
        {
            return LaunchResult.Fail(new LocText("Launch.IniFailed", ex.Message));
        }

        // The single decision: with the setting off nothing below this line exists. On, the observer takes the start offsets of the hook log family BEFORE the game starts.
        Diag.RunObserver? observer = null;
        if (DiagnosisEnabled(game, options))
        {
            try
            {
                observer = new Diag.RunObserver(game, options.LogSuffix, options.DiagThresholds);
                var probeUrl = IniWriter.ResolveServerUrl(game.Ini, app);
                observer.ServerProbe = () => ProbeServer(probeUrl);
                observer.DumpEnabled = game.Ini.DiagnoseDump;
                observer.VerdictChanged += (g, v) => DiagStatusChanged?.Invoke(g, v);
                observer.Finished += r => DiagFinished?.Invoke(r);
            }
            catch (Exception ex) { App.LogToFile("diagnosis not started: " + ex.Message); observer?.Dispose(); observer = null; }
        }

        // A Mono game (Unity) validates TLS with Mono's own certificate store, not Windows': the relay CA goes there for the length of this run only (MonoRelayTrust).
        MonoRelayTrust.Hold? monoTrust = null;
        if (arch == HookArch.X86 && trustInfo != null && trustServer != null && MonoRelayTrust.UsesMono(game.ExeFolder))
        {
            try
            {
                var der = Task.Run(() => App.Server.GetNetRelayCaAsync(trustServer)).GetAwaiter().GetResult();
                // trustServer is IniWriter.ResolveServerUrl: the server URL of the launcher's own settings, the same one that gave the module list and the thumbprint.
                monoTrust = der == null ? null : MonoRelayTrust.Place(der, trustInfo.CaThumbprint);
                App.LogToFile(monoTrust != null ? $"launch: relay CA placed in Mono's user store for this run ({monoTrust.Path})" : "launch: relay CA not placed for Mono (the server gave no matching certificate)"); // i18n-ignore: launcher.log line, English by design
            }
            catch (Exception ex) { App.LogToFile("launch: relay CA for Mono failed: " + ex.Message); } // i18n-ignore: launcher.log line, English by design
        }

        Process proc;
        try
        {
            var workDir = string.IsNullOrWhiteSpace(game.ExeFolder) ? Path.GetDirectoryName(game.ExecutablePath)! : game.ExeFolder;
            // Launch arguments are passed through untouched; the game is given the same
            // environment Steam would (SteamPath, see SteamEnvironment) so its own
            // trusted-launch check can verify the process instead of refusing to join servers.
            var args = string.Join(" ",
                new[] { game.LaunchArguments, extraArgs }
                    .Where(a => !string.IsNullOrWhiteSpace(a)));

            if (options.ObserveOnly)
            {
                var psi = new ProcessStartInfo(game.ExecutablePath, args) { WorkingDirectory = workDir, UseShellExecute = false };
                proc = Process.Start(psi)!;
            }
            else
            {
                options.Compat = ResolveCompatHint(game, app, appId);
                using (SteamEnvironment.Apply())
                {
                    var pid = HookInjector.Start(game, args, workDir, options);
                    proc = Process.GetProcessById(pid);
                }
            }
            proc.EnableRaisingEvents = true;
            var trustHold = monoTrust;
            proc.Exited += (_, _) => { if (trustHold != null) { trustHold.Release(); App.LogToFile("relay CA file removed from Mono's user store (the game ended)"); } GameExited?.Invoke(game); }; // i18n-ignore: launcher.log line, English by design
            if (proc.HasExited) trustHold?.Release();
            observer?.Attach(proc);
            if (!options.Hidden && !options.ObserveOnly)
                GameWindowActivator.BringToFrontWhenReady(proc);
        }
        catch (Exception ex)
        {
            monoTrust?.Release();
            observer?.Dispose();
            App.LogToFile($"injection into {game.Name} (appId={appId}, {game.ExecutablePath}) failed: {ex}");
            return LaunchResult.Fail(new LocText("Launch.InjectFailed", ex.Message));
        }

        game.LastPlayedUtc = DateTimeOffset.UtcNow;
        return LaunchResult.Ok(proc);
    }

    /// <summary>The line of server.txt in a bundle: the same short reachability call the launcher uses elsewhere (yes/no and the time it took).</summary>
    private static string ProbeServer(string url)
    {
        var sw = Stopwatch.StartNew();
        bool ok;
        try { var t = Task.Run(() => App.Server.IsReachableAsync(url)); ok = t.Wait(2000) && t.Result; }
        catch { ok = false; }
        return "server reachable: " + (ok ? "yes" : "no") + ", " + sw.ElapsedMilliseconds + " ms"; // i18n-ignore: a line of the diagnostics bundle (server.txt), English by design
    }

    /// <summary>
    /// The server's compatibility hint for the game, asked right before the start (1 s). The last answer is cached in the config (an empty hint is cached too),
    /// so with the server unreachable or too old the cached answer is used, and without any answer the game starts the default way.
    /// </summary>
    private static GameCompatHint? ResolveCompatHint(GameEntry game, AppConfig app, uint appId)
    {
        var key = appId.ToString();
        GameCompatHint? hint = null;
        try
        {
            hint = Task.Run(() => App.Server.GetGameCompatAsync(IniWriter.ResolveServerUrl(game.Ini, app), appId)).GetAwaiter().GetResult();
            if (hint != null)
            {
                hint.InjectAfterModules = hint.InjectAfterModules.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToList();
                app.CompatHints ??= new();
                var changed = !app.CompatHints.TryGetValue(key, out var old)
                    || !old.InjectAfterModules.SequenceEqual(hint.InjectAfterModules) || old.InjectSettleMs != hint.InjectSettleMs;
                if (changed)
                {
                    if (hint.InjectAfterModules.Count == 0 && !app.CompatHints.ContainsKey(key)) { /* no entry and none cached: nothing to remember */ }
                    else
                    {
                        // The in-memory hint stays; the file write is a short read-modify-write under the config lock (this runs on the WPF UI thread through PlayFlow, next to a 1 s call).
                        app.CompatHints[key] = hint;
                        var saved = hint;
                        var r = ConfigStore.Mutate(c => c.CompatHints[key] = saved, budgetMs: 1000);
                        if (!r.Ok) App.LogToFile($"config not saved (compat hint): {r.Status} {r.Message}"); // i18n-ignore: launcher.log line, English by design
                    }
                }
            }
            else if (app.CompatHints != null && app.CompatHints.TryGetValue(key, out var cached)) hint = cached;
        }
        catch { }
        return hint is { InjectAfterModules.Count: > 0 } ? hint : null;
    }

    /// <summary>
    /// The relay of the server and the hosts of its enabled backend modules for the game when the relay is listening; no relay otherwise (no module,
    /// relay down, server unreachable or too old to know modules). Each of the two requests gives up after one second.
    /// </summary>
    public static async Task<BackendRelayAnswer> QueryBackendRelayAsync(string serverUrl, uint appId)
    {
        var modules = await App.Server.GetBackendsForAppAsync(serverUrl, appId).ConfigureAwait(false);
        if (modules == null || modules.Modules.Count == 0) return new BackendRelayAnswer(null);
        var info = await App.Server.GetNetRelayInfoAsync(serverUrl).ConfigureAwait(false);
        var hosts = modules.Modules.SelectMany(m => m.Hosts).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new BackendRelayAnswer(info is { Listening: true, Port: > 0 } ? info : null, hosts);
    }

    /// <summary>steam_appid.txt beside the exe (digits only), else the library entry's AppId; 0 when neither gives one.</summary>
    public static uint ResolveAppId(GameEntry game)
    {
        var fromFile = ReadSteamAppId(game.ExeFolder);
        return fromFile != 0 ? fromFile : game.AppId;
    }

    /// <summary>The AppID in steam_appid.txt next to an exe, 0 when the file is missing or not a number.</summary>
    public static uint ReadSteamAppId(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return 0;
        try
        {
            var path = Path.Combine(directory, "steam_appid.txt");
            return File.Exists(path) &&
                   uint.TryParse(File.ReadAllText(path).Trim('\0', ' ', '\t', '\r', '\n'), out var appId)
                ? appId
                : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// What the 32-bit hook does not do: only the client role, no network/GC capture (the recorders and the capture role are x64 only; the backend relay of a game's modules does work on x86), and its files must be beside the launcher.
    /// Null when the launch may go on. A refused launch has started nothing and written nothing.
    /// </summary>
    internal static LocText? CheckX86Launch(GameEntry game, AppConfig app, WebUser? user, LaunchOptions options)
    {
        if (!options.ObserveOnly)
        {
            var missing = HookInjector.MissingX86Files();
            if (missing != null) return new LocText("Launch.X86.HookMissing", Path.GetFileName(game.ExecutablePath), missing);
        }
        if (!string.Equals(options.Role, "client", StringComparison.OrdinalIgnoreCase))
            return new LocText("Launch.X86.Role", Path.GetFileName(game.ExecutablePath));
        if ((app.NetworkCapture || app.GcCapture) && user?.IsAdmin == true)
            return new LocText("Launch.X86.Capture", Path.GetFileName(game.ExecutablePath));
        return null;
    }

    /// <summary>Null when the exe is a 64-bit (AMD64) PE image, else a message for the user.</summary>
    public static string? CheckX64(string exePath) => CheckX64Text(exePath)?.English;

    /// <summary>The same as a message code, for the dialogs.</summary>
    public static LocText? CheckX64Text(string exePath)
    {
        var err = CheckArch(exePath, out var arch);
        return err ?? (arch == HookArch.X64 ? null : new LocText("Launch.Arch.X86", Path.GetFileName(exePath)));
    }

    /// <summary>The hook build for an exe by its PE machine type (AMD64 = x64, I386 = x86); a message for anything else or an unreadable file.</summary>
    public static LocText? CheckArch(string exePath, out HookArch arch)
    {
        arch = HookArch.X64;
        ushort machine;
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return NotPe(exePath);
            fs.Position = 0x3C;
            var peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 > fs.Length) return NotPe(exePath);
            fs.Position = peOffset;
            if (br.ReadUInt32() != 0x00004550) return NotPe(exePath);
            machine = br.ReadUInt16();
        }
        catch (Exception ex)
        {
            return new LocText("Launch.Arch.Read", exePath, ex.Message);
        }

        if (machine == 0x8664) return null;
        if (machine == 0x014C)
        {
            // A managed "Any CPU" exe is an I386 image too, but without the 32BITREQUIRED flag Windows runs it as a 64-bit process: it gets the x64 hook.
            arch = RunsAs32Bit(exePath) ? HookArch.X86 : HookArch.X64;
            return null;
        }
        return new LocText("Launch.Arch.Other", Path.GetFileName(exePath), machine.ToString("X4"));
    }

    /// <summary>False only for an I386 PE32 image with a CLR header whose 32BITREQUIRED flag is clear (managed Any CPU: starts as a 64-bit process on 64-bit Windows); true for every native 32-bit image and when anything cannot be read.</summary>
    internal static bool RunsAs32Bit(string exePath)
    {
        try
        {
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs);
            fs.Position = 0x3C; var pe = br.ReadInt32();
            fs.Position = pe + 6; var sections = br.ReadUInt16();
            fs.Position = pe + 20; var optSize = br.ReadUInt16();
            var opt = pe + 24;
            fs.Position = opt; if (br.ReadUInt16() != 0x10B) return true;
            fs.Position = opt + 92; var dirs = br.ReadUInt32();
            if (dirs <= 14) return true;
            fs.Position = opt + 96 + 14 * 8; var clrRva = br.ReadUInt32(); var clrSize = br.ReadUInt32();
            if (clrRva == 0 || clrSize < 20) return true;
            var table = opt + optSize;
            for (var i = 0; i < sections; i++)
            {
                fs.Position = table + i * 40 + 8;
                var vsize = br.ReadUInt32(); var va = br.ReadUInt32(); var rawSize = br.ReadUInt32(); var raw = br.ReadUInt32();
                if (clrRva >= va && clrRva < va + Math.Max(vsize, rawSize))
                {
                    fs.Position = raw + (clrRva - va) + 16;   // IMAGE_COR20_HEADER.Flags
                    var cf = br.ReadUInt32(); return (cf & 2) != 0 || (cf & 1) == 0;   // ILONLY clear = mixed mode, runs 32-bit
                }
            }
            return true;
        }
        catch { return true; }
    }

    private static LocText NotPe(string exePath) => new LocText("Launch.Arch.NotPe", Path.GetFileName(exePath));
}
