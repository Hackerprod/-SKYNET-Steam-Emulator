using System.Text.Json;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Aether.Client.Services.Account;

namespace SKYNET.Aether.Client.Shell;

internal enum ServerState { SignedIn, NotLoggedIn, Unreachable, NotFound, Error, ConfigUnreadable }

/// <param name="Url">The server URL the verdict is about: the one actually used (discovered or configured).</param>
/// <param name="ConfiguredUrl">The URL in config.json.</param>
/// <param name="FoundByDiscovery">True when the configured URL did not answer and broadcast discovery found another server.</param>
internal sealed record ServerStatusResult(
    ServerState State, string Url, string ConfiguredUrl, bool FoundByDiscovery, string? UserName, bool IsAdmin, string? LoginUrl, int DiscoveryPort, LocText? Detail);

/// <summary>The launcher's config.json read the way the library screen does: opened with ReadWrite|Delete sharing so it never blocks a writer. This reads only; writes are ConfigWriter's.</summary>
internal static class ConfigFile
{
    public static AppConfig Load(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<AppConfig>(fs, ConfigStore.JsonOpts) ?? new AppConfig();
    }
}

/// <summary>
/// "Which server will PLAY talk to, and who is signed in": the same steps as the launcher's headless launch (keep the
/// configured URL when it answers, else broadcast discovery when AutoDiscoverServer is on, then a probe session with
/// presence off), run on an in-memory copy of config.json. Discovery may change that copy's ServerUrl; nothing is saved,
/// the launcher persists a discovered URL itself when it launches.
/// </summary>
internal static class ServerStatus
{
    private static readonly ServerClient Client = new();
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<ServerStatusResult> CheckAsync()
    {
        await OneAtATime.WaitAsync().ConfigureAwait(false);
        try
        {
            var initialPolicy = SignOutMarker.Snapshot();
            if (initialPolicy.SignedOut) return HeldResult();
            AppConfig cfg;
            try
            {
                var path = Path.Combine(ConfigStore.RootDir, "config.json");
                cfg = File.Exists(path) ? ConfigFile.Load(path) : new AppConfig();
            }
            catch (Exception ex)
            {
                // The library screen reports why the file cannot be read (one place); the strip only says it did not check.
                return new ServerStatusResult(ServerState.ConfigUnreadable, "", "", false, null, false, null, 0, null);
            }

            if (string.IsNullOrWhiteSpace(cfg.ServerUrl))
                return new ServerStatusResult(ServerState.Error, "", "", false, null, false, null, 0, new LocText("Client.Server.NoUrl"));
            var configured = cfg.ServerUrl;
            var url = await Client.EnsureServerAsync(cfg).ConfigureAwait(false);   // may replace cfg.ServerUrl in memory
            if (url is null)
                return new ServerStatusResult(cfg.AutoDiscoverServer ? ServerState.NotFound : ServerState.Unreachable,
                    configured, configured, false, null, false, null, cfg.DiscoveryPort, null);

            var beforeProbe = SignOutMarker.Snapshot();
            if (beforeProbe.SignedOut || beforeProbe.Epoch != initialPolicy.Epoch) return HeldResult();

            var found = !string.Equals(url.TrimEnd('/'), configured.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
            var session = await Client.ResolveSessionAsync(cfg, presence: false, discover: false).ConfigureAwait(false);
            var afterProbe = SignOutMarker.Snapshot();
            if (afterProbe.SignedOut || afterProbe.Epoch != initialPolicy.Epoch) return HeldResult();
            return session.Status switch
            {
                SessionStatus.Authenticated => new ServerStatusResult(ServerState.SignedIn, url, configured, found,
                    session.User?.DisplayName, session.User?.IsAdmin == true, null, cfg.DiscoveryPort, null),
                SessionStatus.NotLoggedIn => new ServerStatusResult(ServerState.NotLoggedIn, url, configured, found,
                    null, false, Client.LoginUrl, cfg.DiscoveryPort, null),
                _ => new ServerStatusResult(ServerState.Error, url, configured, found, null, false, null, cfg.DiscoveryPort, session.Error is { } err ? LocText.Literal(err) : null),
            };
        }
        catch (Exception ex)
        {
            return new ServerStatusResult(ServerState.Error, "", "", false, null, false, null, 0, LocText.Literal(ex.Message));
        }
        finally { OneAtATime.Release(); }
    }

    private static ServerStatusResult HeldResult() => new(ServerState.NotLoggedIn, "", "", false, null, false, null, 0, null);
}
