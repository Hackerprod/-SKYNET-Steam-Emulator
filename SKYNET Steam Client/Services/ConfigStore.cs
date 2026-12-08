using System.Text.Json;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services;

/// <summary>Loads and saves <see cref="AppConfig"/> to %AppData%\SKYNET\client\config.json.</summary>
public sealed class ConfigStore
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Environment variable that replaces the data folder (config.json, launcher.log, ...). Absolute paths only: a relative value is ignored.</summary>
    public const string ClientDirVariable = "SKYNET_CLIENT_DIR";

    /// <summary>Set when SKYNET_CLIENT_DIR was present but unusable (not absolute); the start-up code logs it once.</summary>
    public static string? RootDirNote { get; private set; }

    public static string RootDir { get; } = ResolveRootDir();

    private static string ResolveRootDir()
    {
        var value = Environment.GetEnvironmentVariable(ClientDirVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            // Drive-qualified (C:\x) or UNC only: "\x" and "C:x" are rooted but depend on the working directory.
            try
            {
                if (Path.IsPathRooted(value) && (value.StartsWith(@"\\", StringComparison.Ordinal) || (value.Length > 2 && value[1] == ':' && (value[2] == '\\' || value[2] == '/'))))
                    return Path.GetFullPath(value);
            }
            catch (Exception) { /* "\\", "\\server", invalid characters: unusable, same as a relative value */ }
            RootDirNote = $"{ClientDirVariable}='{value}' ignored: it must be a valid absolute path (drive or UNC); using the default folder"; // i18n-ignore: launcher.log line, English by design
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SKYNET", "client");
    }

    private static string ConfigPath => Path.Combine(RootDir, "config.json");

    public AppConfig Config { get; private set; } = new();

    /// <summary>True when config.json existed but could not be read (defaults are in use); start-up housekeeping must not overwrite the unreadable file.</summary>
    public bool LoadFailed { get; private set; }

    public void Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                Config = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
            }
            else
            {
                Config = new AppConfig();
                Save();
            }
        }
        catch
        {
            LoadFailed = true;
            Config = new AppConfig();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(RootDir);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Config, JsonOpts));
            if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
            else File.Move(tmp, ConfigPath);
        }
        catch { /* best-effort persistence */ }
    }
}
