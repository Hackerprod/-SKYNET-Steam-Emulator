using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

namespace SKYNET.Aether.Client.Services.Updates;

/// <summary>
/// The real environment of the update flows (the only place that names the real Steam probe, process list and Steam close). The shell is the one caller; tests build
/// their own <see cref="UpdateEnv"/> and never include this file.
/// </summary>
internal static class UpdateEnvReal
{
    // "Account" alone is ambiguous here: Services.Updates and Services.Account are sibling namespaces, so the compiler resolves the bare name to the
    // namespace before any using. Fully qualified to the class.
    public static UpdateEnv Create(SKYNET.Aether.Client.Services.Account.Account account) => new()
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
