using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKYNET_server.Services;

/// <summary>
/// A single snapshot of the network-facing game server settings. Immutable so a
/// live reader always sees a consistent set of values even while an admin edit
/// swaps in a new snapshot.
/// </summary>
public sealed record GameServerSettings
{
    /// <summary>Central IPv4 advertised to game clients. Empty/"auto" = derive per client subnet.</summary>
    public string AdvertisedServerIp { get; init; } = string.Empty;

    public bool DedicatedEnabled { get; init; } = true;

    /// <summary>Interface the dedicated binds. "0.0.0.0" = every interface.</summary>
    public string DedicatedBindIp { get; init; } = "0.0.0.0";

    public int DedicatedPortStart { get; init; } = 27025;
}

/// <summary>
/// Holds the game server settings in memory ("hot") so runtime consumers read the
/// current values without a restart, and mirrors every change back into
/// appsettings.json so edits survive a restart. Startup seeds the hot copy from
/// configuration; <see cref="Apply"/> is the only mutator and both updates the hot
/// copy and rewrites the file under one lock.
/// </summary>
public sealed class GameServerSettingsService
{
    private const string ServerSectionKey = "Server";
    private const string AdvertisedIpKey = "AdvertisedIp";

    private readonly object _sync = new();
    private readonly string _appSettingsPath;
    private readonly ILogger<GameServerSettingsService> _logger;
    private volatile GameServerSettings _current;

    public GameServerSettingsService(
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<GameServerSettingsService> logger)
    {
        _logger = logger;
        _appSettingsPath = Path.Combine(environment.ContentRootPath, "appsettings.json");
        _current = Normalize(new GameServerSettings
        {
            AdvertisedServerIp = configuration.GetValue<string>("Server:AdvertisedIp") ?? string.Empty,
            DedicatedEnabled = configuration.GetValue("GameCoordinator:Dota:Dedicated:Enabled", true),
            DedicatedBindIp = configuration.GetValue<string>("GameCoordinator:Dota:Dedicated:BindIp") ?? "0.0.0.0",
            DedicatedPortStart = configuration.GetValue("GameCoordinator:Dota:Dedicated:PortStart", 27025)
        });
    }

    /// <summary>The live settings. Reading is lock-free; the reference is swapped atomically on edit.</summary>
    public GameServerSettings Current => _current;

    /// <summary>
    /// Validates and applies an edit: swaps in a normalized snapshot and persists it
    /// to appsettings.json. Returns the normalized settings on success, or an error
    /// message when a value is invalid (nothing is applied in that case).
    /// </summary>
    public (bool Success, string Message, GameServerSettings Settings) Apply(GameServerSettings incoming)
    {
        var advertised = (incoming.AdvertisedServerIp ?? string.Empty).Trim();
        // A value already stored (even a legacy invalid one) can be kept as it is while other settings change.
        if (!string.Equals(advertised, _current.AdvertisedServerIp, StringComparison.Ordinal) && !TryCanonicalAdvertisedIp(advertised, out advertised))
        {
            return (false, $"'{incoming.AdvertisedServerIp?.Trim()}' is not a valid IP address.", _current);
        }

        var bind = (incoming.DedicatedBindIp ?? string.Empty).Trim();
        if (bind.Length == 0)
        {
            bind = "0.0.0.0";
        }
        else if (!IsIPv4(bind))
        {
            return (false, $"Bind IP '{bind}' is not a valid IPv4 address.", _current);
        }

        var normalized = Normalize(incoming with
        {
            AdvertisedServerIp = advertised,
            DedicatedBindIp = bind
        });

        lock (_sync)
        {
            _current = normalized;
            Persist(normalized);
        }

        return (true, "Game server settings saved.", normalized);
    }

    /// <summary>
    /// Same as <see cref="Apply"/> but the file is written FIRST and a write failure is reported (nothing is applied then), instead of
    /// being swallowed. Used by the first-run wizard, which must not report success for a setting that would be lost on restart.
    /// </summary>
    public (bool Success, string Message, GameServerSettings Settings) ApplyStrict(GameServerSettings incoming)
    {
        var advertised = (incoming.AdvertisedServerIp ?? string.Empty).Trim();
        // A value already stored (even a legacy invalid one) can be kept as it is while other settings change.
        if (!string.Equals(advertised, _current.AdvertisedServerIp, StringComparison.Ordinal) && !TryCanonicalAdvertisedIp(advertised, out advertised))
        {
            return (false, $"'{incoming.AdvertisedServerIp?.Trim()}' is not a valid IP address.", _current);
        }

        var bind = (incoming.DedicatedBindIp ?? string.Empty).Trim();
        if (bind.Length == 0)
        {
            bind = "0.0.0.0";
        }
        else if (!IsIPv4(bind))
        {
            return (false, $"Bind IP '{bind}' is not a valid IPv4 address.", _current);
        }

        var normalized = Normalize(incoming with { AdvertisedServerIp = advertised, DedicatedBindIp = bind });
        lock (_sync)
        {
            try
            {
                PersistCore(normalized);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not persist game server settings to {Path}", _appSettingsPath);
                return (false, "Could not write appsettings.json. Check the folder permissions and try again.", _current);
            }

            _current = normalized;
        }

        return (true, "Game server settings saved.", normalized);
    }

    /// <summary>Empty, "auto", a dotted IPv4 address or an IPv6 address (see <see cref="TryCanonicalAdvertisedIp"/>).</summary>
    public static bool IsValidAdvertisedIp(string? value) => TryCanonicalAdvertisedIp(value, out _);

    /// <summary>
    /// Empty and "auto" stay as they are; IPv4 needs four decimal octets 0-255 without leading zeros (so "1", "1.2.3" and "010.001.001.001"
    /// are refused); IPv6 must parse and is stored in its canonical text form.
    /// </summary>
    public static bool TryCanonicalAdvertisedIp(string? value, out string canonical)
    {
        canonical = (value ?? string.Empty).Trim();
        if (canonical.Length == 0)
        {
            return true;
        }

        if (string.Equals(canonical, "auto", StringComparison.OrdinalIgnoreCase))
        {
            canonical = "auto";
            return true;
        }

        if (IsStrictIPv4(canonical))
        {
            return true;
        }

        // ASCII only (digits of other scripts are not addresses); "::" and IPv4-mapped forms name nothing a client can use.
        if (canonical.All(c => c < 128) && canonical.Contains(':') && !canonical.Contains('%') && IPAddress.TryParse(canonical, out var v6)
            && v6.AddressFamily == AddressFamily.InterNetworkV6 && !v6.Equals(IPAddress.IPv6Any) && !v6.IsIPv4MappedToIPv6)
        {
            canonical = v6.ToString();
            return true;
        }

        return false;
    }

    private static bool IsStrictIPv4(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value, @"^(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])(\.(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])){3}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The settings file as it is on disk, taken before a write, so a rollback can put back the exact bytes.</summary>
    public readonly record struct FileSnapshot(bool Existed, byte[]? Bytes);

    public FileSnapshot CaptureFile()
    {
        try
        {
            return File.Exists(_appSettingsPath) ? new FileSnapshot(true, File.ReadAllBytes(_appSettingsPath)) : new FileSnapshot(false, null);
        }
        catch (IOException)
        {
            return new FileSnapshot(false, null);
        }
    }

    /// <summary>Puts the previous values back in memory and the previous file bytes (or no file) on disk. Best effort.</summary>
    public void RestoreFile(GameServerSettings previous, FileSnapshot snapshot)
    {
        lock (_sync)
        {
            _current = previous;
            try
            {
                if (snapshot.Existed && snapshot.Bytes != null)
                {
                    File.WriteAllBytes(_appSettingsPath, snapshot.Bytes);
                }
                else if (File.Exists(_appSettingsPath))
                {
                    File.Delete(_appSettingsPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not restore {Path}", _appSettingsPath);
            }
        }
    }

    private static GameServerSettings Normalize(GameServerSettings settings) => settings with
    {
        AdvertisedServerIp = (settings.AdvertisedServerIp ?? string.Empty).Trim(),
        DedicatedBindIp = string.IsNullOrWhiteSpace(settings.DedicatedBindIp) ? "0.0.0.0" : settings.DedicatedBindIp.Trim(),
        DedicatedPortStart = Math.Clamp(settings.DedicatedPortStart, 1024, 65534)
    };

    private void Persist(GameServerSettings settings)
    {
        try
        {
            PersistCore(settings);
        }
        catch (Exception ex)
        {
            // The hot copy is already updated, so the running server honors the edit;
            // only persistence across a restart is lost. Surface it, don't crash.
            _logger.LogWarning(ex, "Could not persist game server settings to {Path}", _appSettingsPath);
        }
    }

    private void PersistCore(GameServerSettings settings)
    {
        {
            JsonObject root = File.Exists(_appSettingsPath)
                ? JsonNode.Parse(File.ReadAllText(_appSettingsPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();

            var server = EnsureObject(root, ServerSectionKey);
            server[AdvertisedIpKey] = settings.AdvertisedServerIp;

            var dota = EnsureObject(EnsureObject(root, "GameCoordinator"), "Dota");
            var dedicated = EnsureObject(dota, "Dedicated");
            dedicated["Enabled"] = settings.DedicatedEnabled;
            dedicated["BindIp"] = settings.DedicatedBindIp;
            dedicated["PortStart"] = settings.DedicatedPortStart;

            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var tempPath = _appSettingsPath + ".tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                // Atomic replace so a concurrent config reload never reads a half-written file.
                File.Move(tempPath, _appSettingsPath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); } catch (Exception) { /* nothing more to do */ }
                throw;
            }
        }
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static bool IsIPv4(string value) => IsStrictIPv4(value);

    /// <summary>
    /// Usable IPv4 addresses of the host's up interfaces (skips loopback/APIPA), so
    /// the admin UI can offer the real candidates (WiFi, virtual adapters, etc.) to advertise.
    /// </summary>
    public static IReadOnlyList<string> GetHostIPv4Addresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                    {
                        continue;
                    }

                    var text = address.ToString();
                    // Skip APIPA (169.254.x) — never routable to a peer.
                    if (text.StartsWith("169.254.", StringComparison.Ordinal) || result.Contains(text))
                    {
                        continue;
                    }

                    result.Add(text);
                }
            }
        }
        catch
        {
            // Best-effort enumeration; an empty list just means the admin types the IP.
        }

        return result;
    }
}
