using System.Globalization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Updates;

/// <summary>One game the server can update: the app id, its install folder and the exe that proves the folder holds the game.</summary>
public sealed record GameUpdateApp(uint AppId, string InstallRoot, string ExeRelativePath);

/// <summary>
/// Settings of the game update job (config section <c>Updates</c>). Every value is clamped: a missing, negative, huge or
/// non-numeric value falls back to the default. The steamcmd location is shared with the Workshop (<c>Workshop:SteamCmdPath</c>).
/// </summary>
public sealed class GameUpdateOptions
{
    public const double DefaultMinFreeGB = 10;
    public const double MaxMinFreeGB = 100_000;
    public const int DefaultTimeoutMinutes = 360;
    public const string DotaExe = @"game\bin\win64\dota2.exe";

    public string SteamCmdPath { get; init; } = new SteamCmdOptions().ExePath;
    /// <summary>The shared resolver (see <see cref="SteamCmdLocator"/>); when set it decides the path on every call.</summary>
    public SteamCmdLocator? Locator { get; init; }
    public string EffectivePath => Locator?.PathOrManaged ?? SteamCmdPath;
    public bool IsUsable => Locator != null ? Locator.EnsureOrKick().Found : Path.IsPathFullyQualified(SteamCmdPath) && File.Exists(SteamCmdPath);
    /// <summary>Like <see cref="IsUsable"/> but never starts preparation (status polling must not trigger a download).</summary>
    public bool IsPresent => Locator != null ? Locator.Resolve().Found : Path.IsPathFullyQualified(SteamCmdPath) && File.Exists(SteamCmdPath);
    public string MissingText => Locator?.MissingMessage() ?? "steamcmd was not found at the configured path.";
    public double MinFreeGB { get; init; } = DefaultMinFreeGB;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(DefaultTimeoutMinutes);
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan CommitGrace { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Optional explicit acf of the installed build (searched first).</summary>
    public string AcfPath { get; init; } = string.Empty;
    /// <summary>Configured apps other than the Dota default (which follows the Dota path setting).</summary>
    public IReadOnlyList<GameUpdateApp> Apps { get; init; } = Array.Empty<GameUpdateApp>();

    public long MinFreeBytes => (long)(MinFreeGB * 1024 * 1024 * 1024);

    public static double ClampMinFreeGB(string? text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || double.IsNaN(value) || value < 0 || value > MaxMinFreeGB)
        {
            return DefaultMinFreeGB;
        }

        return value;
    }

    public static GameUpdateOptions FromConfiguration(IConfiguration? configuration, SteamCmdLocator? locator = null)
    {
        var path = configuration?.GetValue<string>("Workshop:SteamCmdPath");
        var minutes = int.TryParse(configuration?["Updates:TimeoutMinutes"], NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : DefaultTimeoutMinutes;
        var apps = new List<GameUpdateApp>();
        foreach (var section in configuration?.GetSection("Updates:Apps").GetChildren() ?? Enumerable.Empty<IConfigurationSection>())
        {
            if (uint.TryParse(section["AppId"], NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId != 0
                && !string.IsNullOrWhiteSpace(section["InstallRoot"]) && (appId == 570 || !string.IsNullOrWhiteSpace(section["Exe"])))
            {
                apps.Add(new GameUpdateApp(appId, section["InstallRoot"]!.Trim(), string.IsNullOrWhiteSpace(section["Exe"]) ? DotaExe : section["Exe"]!.Trim()));
            }
        }

        return new GameUpdateOptions
        {
            Locator = locator,
            SteamCmdPath = string.IsNullOrWhiteSpace(path) ? new SteamCmdOptions().ExePath : path.Trim(),
            MinFreeGB = ClampMinFreeGB(configuration?["Updates:MinFreeGB"]),
            Timeout = TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 2880)),
            AcfPath = configuration?["Updates:AcfPath"]?.Trim() ?? string.Empty,
            Apps = apps
        };
    }
}
