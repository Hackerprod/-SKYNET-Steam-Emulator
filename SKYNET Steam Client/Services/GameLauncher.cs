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
}

/// <summary>
/// Starts Dota 2 with SKYNET.Hook.dll injected. Nothing is written into the game folder except the SKYNET\steam_api.ini
/// settings and the logs. EasyHook creates the game suspended and loads the hook before the game's own code runs; the hook
/// patches the exports of the game's own steam_api64.dll in memory (see <see cref="HookInjector"/>).
/// </summary>
public sealed class GameLauncher
{
    public event Action<GameEntry>? GameExited;

    public LaunchResult Launch(GameEntry game, AppConfig app, WebUser? user, string? extraArgs = null, LaunchOptions? options = null)
    {
        options ??= new LaunchOptions();
        if (!game.ExeExists)
            return LaunchResult.Fail($"Executable not found:\n{game.ExecutablePath}");

        if (!string.Equals(Path.GetFileName(game.ExecutablePath), "dota2.exe", StringComparison.OrdinalIgnoreCase))
            return LaunchResult.Fail("SKYNET launches Dota 2 (dota2.exe) only.");

        try
        {
            IniWriter.Write(game, app, user);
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
            return LaunchResult.Fail($"Failed to inject into the game:\n{ex.Message}");
        }

        game.LastPlayedUtc = DateTimeOffset.UtcNow;
        return LaunchResult.Ok(proc);
    }
}
