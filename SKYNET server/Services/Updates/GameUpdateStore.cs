using System.Text.Json;

namespace SKYNET_server.Services.Updates;

/// <summary>What the update feature remembers per game between runs (Data\updates\&lt;appid&gt;.json). No paths, no secrets.</summary>
public sealed class GameUpdateState
{
    public uint AppId { get; set; }
    public DateTime? LastCheckUtc { get; set; }
    public ulong LatestBuildId { get; set; }
    public ulong LatestTimeUpdated { get; set; }
    public ulong InstalledBuildId { get; set; }
    public string InstalledSource { get; set; } = string.Empty;
    public string LastResultKind { get; set; } = string.Empty;
    public string LastResultMessage { get; set; } = string.Empty;
    /// <summary>What the update did about the cosmetic catalog: empty (nothing), refreshed, failed or manual (the admin must press Update items).</summary>
    public string LastResultCatalog { get; set; } = string.Empty;
    public DateTime? LastResultAtUtc { get; set; }
    public DateTime? LastUpdateUtc { get; set; }
}

public sealed class GameUpdateStore
{
    private const long MaxBytes = 64 * 1024;
    private readonly string _directory;
    private readonly object _lock = new();

    public GameUpdateStore(string dataRoot) => _directory = Path.Combine(dataRoot, "updates");

    public GameUpdateState Load(uint appId)
    {
        lock (_lock)
        {
            try
            {
                var path = FileFor(appId);
                var info = new FileInfo(path);
                if (info.Exists && info.Length <= MaxBytes)
                {
                    var state = JsonSerializer.Deserialize<GameUpdateState>(File.ReadAllText(path));
                    if (state != null)
                    {
                        state.AppId = appId;
                        return state;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // an unreadable file is the same as none
            }

            return new GameUpdateState { AppId = appId };
        }
    }

    public void Save(GameUpdateState state)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var path = FileFor(state.AppId);
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // losing the remembered state is not worth failing the job
            }
        }
    }

    private string FileFor(uint appId) => Path.Combine(_directory, appId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
}
