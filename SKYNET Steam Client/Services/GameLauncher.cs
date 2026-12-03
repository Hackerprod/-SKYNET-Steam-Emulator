using System.Diagnostics;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

public sealed class LaunchResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public Process? Process { get; set; }

    public static LaunchResult Fail(string error) => new() { Success = false, Error = error };
    public static LaunchResult Ok(Process p) => new() { Success = true, Process = p };
}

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
}

/// <summary>
/// Starts a game with SKYNET.Hook.dll injected. Nothing is written into the game folder except the SKYNET\steam_api.ini
/// settings and the logs. EasyHook creates the game suspended and loads the hook before the game's own code runs; the hook
/// arms the game's own steam_api64.dll in memory (import slots only) (see <see cref="HookInjector"/>).
/// Any x64 game exe can be launched; its AppID comes from steam_appid.txt beside the exe, else from the library entry.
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

    public LaunchResult Launch(GameEntry game, AppConfig app, WebUser? user, string? extraArgs = null, LaunchOptions? options = null, BackendRelayAnswer? backendRelay = null)
    {
        options ??= new LaunchOptions();
        if (!game.ExeExists)
            return LaunchResult.Fail($"Executable not found:\n{game.ExecutablePath}");

        // The only gate: SKYNET.Hook is x64 only.
        var archError = CheckX64(game.ExecutablePath);
        if (archError != null)
            return LaunchResult.Fail(archError);

        var appId = ResolveAppId(game);
        if (appId == 0)
            return LaunchResult.Fail(
                $"No AppID for {game.Name}: there is no steam_appid.txt next to\n{game.ExecutablePath}\nand the library entry has no AppID. Set the AppID in the game settings.");
        game.AppId = appId;

        try
        {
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
                if (answer.Info != null && answer.Hosts.Count > 0) { relayPort = answer.Info.Port; relayHosts = answer.Hosts; }
            }
            if (relayPort > 0 && captureSession == null) captureSession = CaptureSessions.New(game.Name);
            IniWriter.Write(game, app, user, captureSession, relayPort, captureNet, captureGc, relayHosts);
        }
        catch (Exception ex)
        {
            return LaunchResult.Fail($"Failed to write steam_api.ini:\n{ex.Message}");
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

            options.Compat = ResolveCompatHint(game, app, appId);
            using (SteamEnvironment.Apply())
            {
                var pid = HookInjector.Start(game, args, workDir, options);
                proc = Process.GetProcessById(pid);
            }
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => GameExited?.Invoke(game);
            if (!options.Hidden)
                GameWindowActivator.BringToFrontWhenReady(proc);
        }
        catch (Exception ex)
        {
            App.LogToFile($"injection into {game.Name} (appId={appId}, {game.ExecutablePath}) failed: {ex}");
            return LaunchResult.Fail($"Failed to inject into the game:\n{ex.Message}");
        }

        game.LastPlayedUtc = DateTimeOffset.UtcNow;
        return LaunchResult.Ok(proc);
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
                    else { app.CompatHints[key] = hint; App.Store.Save(); }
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

    /// <summary>Null when the exe is a 64-bit (AMD64) PE image, else a message for the user.</summary>
    public static string? CheckX64(string exePath)
    {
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
            return $"Cannot read the executable to check its architecture:\n{exePath}\n{ex.Message}";
        }

        return machine switch
        {
            0x8664 => null,
            0x014C => $"{Path.GetFileName(exePath)} is a 32-bit (x86) executable. SKYNET.Hook is x64 only, so only 64-bit games can be launched.",
            _ => $"{Path.GetFileName(exePath)} is not an x64 executable (PE machine type 0x{machine:X4}). SKYNET.Hook is x64 only, so only 64-bit games can be launched."
        };
    }

    private static string NotPe(string exePath) => $"{Path.GetFileName(exePath)} is not a valid Windows executable (no PE header).";
}
