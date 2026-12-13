using AetherUI.Css;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Ui;

/// <summary>
/// Engine CSS diagnostics (ignored declarations, fonts the engine cannot decode) as one line each in
/// <c>&lt;client data folder&gt;\aether-client.log</c>, where the client data folder is the launcher's
/// (SKYNET_CLIENT_DIR or %AppData%\SKYNET\client). Only when the environment variable SKYNET_AETHER_CSS_LOG is 1: otherwise
/// no sink is registered and the engine does not even call back.
/// </summary>
internal static class CssLog
{
    public const string EnableVariable = "SKYNET_AETHER_CSS_LOG";

    public static string FilePath => Path.Combine(ConfigStore.RootDir, "aether-client.log");

    public static Action<CssStyleDiagnostic>? CreateSink()
    {
        if (Environment.GetEnvironmentVariable(EnableVariable) != "1") return null;
        var gate = new object();
        return d =>
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(ConfigStore.RootDir);
                    File.AppendAllText(FilePath, $"{DateTimeOffset.Now:HH:mm:ss.fff}  {d.Code}  {d.Property}: {d.Value}  -- {d.Message}{Environment.NewLine}");
                }
            }
            catch { /* a diagnostics log must never break the UI */ }
        };
    }
}
