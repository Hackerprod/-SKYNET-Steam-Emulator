using System.Diagnostics;
using System.Security.Cryptography;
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

/// <summary>

/// with nothing written into the game folder. The emulator DLL shipped in the
/// launcher's payload folder is copied to an isolated per-build shadow path, and
/// EasyHook (see DllInjector) creates the game suspended and loads it before the
/// game's own code - including the Windows loader's own static-import
/// resolution - ever runs, so the game uses our emulator without the original
/// file ever being touched. The shadow path keeps Windows' loader lock away from
/// the launcher's payload, so rebuilding the client can refresh its bundled DLL
/// while a launched game is still running.
/// </summary>
public sealed class GameLauncher
{

    public event Action<GameEntry>? GameExited;

    public LaunchResult Launch(GameEntry game, AppConfig app, WebUser? user, string? extraArgs = null)
    {
        if (!game.ExeExists)
            return LaunchResult.Fail($"Executable not found:\n{game.ExecutablePath}");

        // The PE header is authoritative. A stale/manual architecture selection
        // must never make us inject an x86 DLL into an x64 executable (or vice versa).
        var detectedArch = PeArch.Detect(game.ExecutablePath);
        var arch = detectedArch != GameArch.Unknown ? detectedArch : game.Arch;
        if (arch == GameArch.Unknown)
            return LaunchResult.Fail("Could not determine game architecture (x86/x64).");

        // SKYNET.Hook.dll (patches the original steam_api64.dll in memory) is the only payload and supports Dota 2 x64.
        if (arch != GameArch.X64 ||
            !string.Equals(Path.GetFileName(game.ExecutablePath), "dota2.exe", StringComparison.OrdinalIgnoreCase))
            return LaunchResult.Fail("SKYNET.Hook supports Dota 2 (dota2.exe, x64) only.");

        // The emulator resolves steam_api.ini / logs from the game process's own
        // exe folder (Common.GetPath uses MainModule), so the payload DLL can stay
        // in the launcher's payload directory while per-game config lives with the game.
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
                var pid = HookInjector.Start(game.ExecutablePath, args, workDir);
                proc = Process.GetProcessById(pid);
            }
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => GameExited?.Invoke(game);
            if (HookInjector.ShowWindow)
                GameWindowActivator.BringToFrontWhenReady(proc);
        }
        catch (Exception ex)
        {
            return LaunchResult.Fail($"Failed to inject into the game:\n{ex.Message}");
        }

        game.LastPlayedUtc = DateTimeOffset.UtcNow;
        return LaunchResult.Ok(proc);
    }

    private static bool ContainsArgument(string? arguments, string expected)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return false;

        return arguments!
            .Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(argument => string.Equals(argument, expected, StringComparison.OrdinalIgnoreCase));
    }
}
