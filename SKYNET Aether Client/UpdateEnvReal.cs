using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

namespace SKYNET.Aether.Client;

/// <summary>
/// The real environment of the update flows (the only place that names the real Steam probe, process list and Steam close). The shell is the one caller; tests build
/// their own <see cref="UpdateEnv"/> and never include this file.
/// </summary>
internal static class UpdateEnvReal
{
    public static UpdateEnv Create(Account account) => new()
    {
        Access = account.UpdateAccessAsync,
        SteamRunning = SteamProbe.IsRunning,
        Processes = GameBusyGuard.Real,
        CloseDeps = () => new SteamCloseDeps(),
        ClientFor = _ => null,
        Ops = () => new RealFileOps(),
        Log = LogToFile,
        AssertUi = () => { },
    };

    /// <summary>The launcher's own log file and line format (<c>HH:mm:ss.fff  message</c>), append-only; a failure to write is ignored.</summary>
    private static void LogToFile(string msg)
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.RootDir);
            File.AppendAllText(Path.Combine(ConfigStore.RootDir, "launcher.log"), $"{DateTimeOffset.Now:HH:mm:ss.fff}  {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
