using System.Text.Json.Serialization;

namespace SKYNET.Client.Models;

/// <summary>
/// A game the user added to the launcher. Persisted to the library JSON.
/// Per-game settings live in <see cref="Ini"/> and are written into steam_api.ini
/// in the game's SKYNET folder when launched.
/// </summary>
public sealed class GameEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public uint AppId { get; set; }

    /// <summary>Optional AppID reported to the game via Steamworks. 0 reports AppId as-is.</summary>
    public uint CompatibilityAppId { get; set; }

    public string ExecutablePath { get; set; } = "";

    /// <summary>Working directory; defaults to the exe folder when empty.</summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>Extra command-line arguments passed to the game.</summary>
    public string LaunchArguments { get; set; } = "";

    /// <summary>
    /// Per-game setting "Backend emulation": when the server has an enabled backend module for the game, the launch redirects the hosts that module claims to the server's relay so the
    /// server answers them. Off = the game launches without that relay. Only offered in the settings when the server reports a module for the game.
    /// </summary>
    public bool BackendEmulation { get; set; } = true;

    /// <summary>PNG bytes of the extracted exe icon (base64 in JSON). Optional.</summary>
    public byte[]? IconPng { get; set; }

    public DateTimeOffset AddedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastPlayedUtc { get; set; }

    /// <summary>Per-game settings, mirrored into steam_api.ini on launch.</summary>
    public GameIniSettings Ini { get; set; } = new();

    [JsonIgnore]
    public string ExeFolder =>
        string.IsNullOrWhiteSpace(ExecutablePath) ? "" : Path.GetDirectoryName(ExecutablePath) ?? "";

    [JsonIgnore]
    public bool ExeExists => !string.IsNullOrWhiteSpace(ExecutablePath) && File.Exists(ExecutablePath);
}
