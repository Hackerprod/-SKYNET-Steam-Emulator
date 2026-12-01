using System.Text;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>
/// Writes steam_api.ini into the game's SKYNET folder from a <see cref="GameEntry"/>; SKYNET.Hook reads it
/// (HookConfig.Resolve: the section and key names here must match).
/// </summary>
public static class IniWriter
{
    private static string B(bool v) => v ? "true" : "false";

    /// <summary>The SKYNET config folder next to the game executable.</summary>
    public static string SkynetDir(GameEntry game) => Path.Combine(game.ExeFolder, "SKYNET");

    public static string IniPath(GameEntry game) => Path.Combine(SkynetDir(game), "steam_api.ini");

    /// <param name="captureSession">Capture session on the server the hook sends the game's records to (api/captures/&lt;session&gt;/net and /gc), or null for no recording.</param>
    /// <param name="relayPort">TCP port of the server's net relay the hook redirects outgoing connections to; 0 = no relay.</param>
    /// <param name="captureNet">Record the network traffic (net).</param>
    /// <param name="captureGc">Record the messages between the game and the emulated game coordinator (gc).</param>
    /// <param name="relayHosts">Host patterns (exact names or *.suffix) the hook redirects to the relay; null or empty = every connection (the network capture).</param>
    public static void Write(GameEntry game, AppConfig app, WebUser? user, string? captureSession = null, int relayPort = 0, bool captureNet = false, bool captureGc = false, IReadOnlyList<string>? relayHosts = null)
    {
        var s = game.Ini;
        var serverUrl = ResolveServerUrl(s, app);
        s.ServerUrl = serverUrl;
        var sb = new StringBuilder();

        sb.AppendLine("[User Settings]");
        sb.AppendLine($"ClientInstanceId = {app.ClientInstanceId}");
        if (user != null)
        {
            sb.AppendLine($"FallbackPersonaName = {user.DisplayName}");
            sb.AppendLine($"FallbackAccountId = {user.AccountId}");
        }
        sb.AppendLine();

        sb.AppendLine("[Game Settings]");
        sb.AppendLine($"Languaje = {s.Language}");
        sb.AppendLine($"AppId = {game.AppId}");
        if (game.CompatibilityAppId != 0)
            sb.AppendLine($"CompatibilityAppId = {game.CompatibilityAppId}");
        sb.AppendLine();

        sb.AppendLine("[Network Settings]");
        sb.AppendLine($"ServerUrl = {serverUrl}");
        sb.AppendLine($"UseActiveWebUser = {B(s.UseActiveWebUser)}");
        sb.AppendLine();

        if (captureSession != null)
        {
            sb.AppendLine("[Capture]");
            sb.AppendLine($"Session = {captureSession}");
            if (captureNet) sb.AppendLine("Net = true");
            if (captureGc) sb.AppendLine("Gc = true");
            if (relayPort > 0) sb.AppendLine($"RelayPort = {relayPort}");
            if (relayPort > 0 && relayHosts is { Count: > 0 }) sb.AppendLine($"Hosts = {string.Join(",", relayHosts)}");
            sb.AppendLine();
        }

        Directory.CreateDirectory(SkynetDir(game));
        File.WriteAllText(IniPath(game), sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>The server URL the hook will be told (the game's own when set, else the launcher's).</summary>
    public static string ResolveServerUrl(GameIniSettings settings, AppConfig app)
    {
        var appUrl = NormalizeUrl(app.ServerUrl);
        var gameUrl = NormalizeUrl(settings.ServerUrl);
        if (string.IsNullOrWhiteSpace(gameUrl))
            return appUrl;

        // The launcher resolves/discovers the real backend before launch. The hook only reads
        // steam_api.ini, so a per-game localhost default must not win when the app-level server
        // already points to the host machine.
        if (IsLoopbackUrl(gameUrl) && !IsLoopbackUrl(appUrl))
            return appUrl;

        return gameUrl;
    }

    private static string NormalizeUrl(string? url)
    {
        var trimmed = (url ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return "http://127.0.0.1:27080/";

        return trimmed.EndsWith("/", StringComparison.Ordinal) ? trimmed : trimmed + "/";
    }

    private static bool IsLoopbackUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        return uri.IsLoopback;
    }
}
