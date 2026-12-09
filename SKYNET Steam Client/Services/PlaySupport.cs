using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>What the server said about its relay for one launch: the relay when it serves a module for the game and listens, else null; Hosts are the host patterns of the enabled modules.</summary>
public sealed class BackendRelayAnswer
{
    public BackendRelayAnswer(NetRelayInfo? info, IReadOnlyList<string>? hosts = null) { Info = info; Hosts = hosts ?? Array.Empty<string>(); }
    public NetRelayInfo? Info { get; }
    public IReadOnlyList<string> Hosts { get; }
}

/// <summary>
/// The AppID of a library game: steam_appid.txt beside the exe (digits only), else the library entry's AppId; 0 when neither gives one. File reads only, no WPF type:
/// this file is linked into the Aether client as well (the two must never answer differently).
/// </summary>
public static class GameAppId
{
    public static uint Resolve(GameEntry game)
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
}

/// <summary>
/// The relay of the server and the hosts of its enabled backend modules for a game when the relay is listening; no relay otherwise (no module, relay down, server
/// unreachable or too old to know modules). Each of the two requests gives up after one second (in <see cref="ServerClient"/>).
/// </summary>
public static class BackendRelay
{
    public static Task<BackendRelayAnswer> QueryAsync(ServerClient server, string serverUrl, uint appId) =>
        QueryAsync(server.GetBackendsForAppAsync, server.GetNetRelayInfoAsync, serverUrl, appId);

    /// <summary>The same query over the two requests as functions (the Aether client reaches them through its server seam).</summary>
    public static async Task<BackendRelayAnswer> QueryAsync(Func<string, uint, Task<BackendsForApp?>> backendsForApp, Func<string, Task<NetRelayInfo?>> relayInfo, string serverUrl, uint appId)
    {
        var modules = await backendsForApp(serverUrl, appId).ConfigureAwait(false);
        if (modules == null || modules.Modules.Count == 0) return new BackendRelayAnswer(null);
        var info = await relayInfo(serverUrl).ConfigureAwait(false);
        var hosts = modules.Modules.SelectMany(m => m.Hosts).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new BackendRelayAnswer(info is { Listening: true, Port: > 0 } ? info : null, hosts);
    }
}
