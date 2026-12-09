namespace SKYNET.Client;

/// <summary>
/// Satisfies the two <c>App.LogToFile(...)</c> calls inside the real, unmodified
/// <c>SKYNET Steam Client\Services\Diag\RunObserver.cs</c> (linked verbatim here, plan-A17 S4): that file's
/// real <c>App</c> is <c>SKYNET.Client.App</c> in <c>App.xaml.cs</c>, a <c>System.Windows.Application</c> this
/// net10/AetherUI project does not and cannot reference. This type exists ONLY so the unmodified
/// <c>RunObserver.cs</c> compiles and runs in this project; it is a different assembly from the WPF launcher's
/// own <c>SKYNET.Client.App</c> and never collides with or replaces it. Same file name/line format as the real
/// one (also duplicated, for the identical reason, by
/// <see cref="SKYNET.Aether.Client.Services.Updates.UpdateEnvReal"/>'s own private <c>LogToFile</c>, and by the
/// harness's own <c>Shims.cs</c> in <c>DeveloperTools\InjectSpike\InjectSpike.Driver</c>).
/// </summary>
internal static class App
{
    internal static void LogToFile(string msg)
    {
        try
        {
            System.IO.Directory.CreateDirectory(SKYNET.Client.Services.ConfigStore.RootDir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(SKYNET.Client.Services.ConfigStore.RootDir, "launcher.log"),
                $"{DateTimeOffset.Now:HH:mm:ss.fff}  {msg}{Environment.NewLine}");
        }
        catch { }
    }
}
