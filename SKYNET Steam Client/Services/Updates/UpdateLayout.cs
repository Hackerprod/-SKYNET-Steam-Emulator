using System.Globalization;

namespace SKYNET.Client.Services.Updates;

/// <summary>
/// Where the game's content lives, derived from the one thing the launcher stores (the exe path): the update root is the nearest
/// folder above the exe that holds game\dota\steam.inf. Pure file-system reads, nothing is written.
/// </summary>
internal static class UpdateLayout
{
    public const int MaxLevelsUp = 6;

    /// <summary>Game updates from the SKYNET server exist only for these games; every other game has no UPDATES section at all.</summary>
    public static readonly uint[] UpdatableAppIds = { 570 };

    public static bool IsUpdatable(uint appId) => Array.IndexOf(UpdatableAppIds, appId) >= 0;

    public static string? FindRoot(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        string? dir;
        try { dir = Path.GetDirectoryName(Path.GetFullPath(exePath)); }
        catch (Exception) { return null; }

        for (var i = 0; i <= MaxLevelsUp && !string.IsNullOrEmpty(dir); i++)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "game", "dota", "steam.inf"))) return dir;
            }
            catch (Exception) { }
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>True when a Steam library owns this install: steamapps\appmanifest_&lt;appId&gt;.acf sits in the root or any folder above it.</summary>
    public static bool IsSteamManaged(string root, uint appId)
    {
        var name = "appmanifest_" + appId.ToString(CultureInfo.InvariantCulture) + ".acf";
        string? dir = root;
        for (var i = 0; i <= MaxLevelsUp + 2 && !string.IsNullOrEmpty(dir); i++)
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name)) || File.Exists(Path.Combine(dir, "steamapps", name))) return true;
            }
            catch (Exception) { }
            dir = Path.GetDirectoryName(dir);
        }
        return false;
    }

    /// <summary>
    /// The state file SKYNET may record an update in: only a Steam library install, <c>&lt;library&gt;\steamapps\common\&lt;installdir&gt;</c> with
    /// <c>&lt;library&gt;\steamapps\appmanifest_&lt;appId&gt;.acf</c> beside <c>common</c> whose <c>installdir</c> is this folder's name. Null for any other layout
    /// (steamcmd's inner file, a renamed folder): those stay check-only.
    /// </summary>
    public static string? FindSteamAcf(string root, uint appId)
    {
        try
        {
            var full = Path.GetFullPath(root).TrimEnd('\\', '/');
            var folder = Path.GetFileName(full);
            var common = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(common) || !string.Equals(Path.GetFileName(common), "common", StringComparison.OrdinalIgnoreCase)) return null;
            var steamapps = Path.GetDirectoryName(common);
            if (string.IsNullOrEmpty(steamapps) || !string.Equals(Path.GetFileName(steamapps), "steamapps", StringComparison.OrdinalIgnoreCase)) return null;
            var acf = Path.Combine(steamapps, "appmanifest_" + appId.ToString(CultureInfo.InvariantCulture) + ".acf");
            var info = new FileInfo(acf);
            if (!info.Exists || info.Length > SteamAcfWriter.MaxBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return AcfText.InstallDirIs(acf, folder) ? acf : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>ClientVersion from game\dota\steam.inf; 0 when it is missing or unreadable.</summary>
    public static uint ReadClientVersion(string root)
    {
        try
        {
            var path = Path.Combine(root, "game", "dota", "steam.inf");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? line;
            var seen = 0;
            while ((line = reader.ReadLine()) != null && seen++ < 200)
            {
                var entry = line.Trim();
                var eq = entry.IndexOf('=');
                if (eq <= 0 || !string.Equals(entry.Substring(0, eq).Trim(), "ClientVersion", StringComparison.OrdinalIgnoreCase)) continue;
                if (uint.TryParse(entry.Substring(eq + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return v;
            }
        }
        catch (Exception) { }
        return 0;
    }
}
