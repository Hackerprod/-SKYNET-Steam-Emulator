using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SKYNET.Hook;

/// <summary>
/// Finds game\bin\win64 (the folder with dota2.exe) without --dota. Sources, in order:
///  1. the SKYNET launcher library (%APPDATA%\SKYNET\client\config.json, the game entry with appId 570): this is what the client
///     launcher itself starts and where it writes SKYNET\steam_api.ini, so it is the client-side source of truth;
///  2. the same Steam detection the server uses for its single Dota path setting (server DotaInstallDetector): the Steam App 570
///     uninstall registry entry, then Steam's registry roots and the libraryfolders.vdf libraries with appmanifest_570.acf installdir.
/// (The server's saved Dota folder lives in its database and is only used by the server; it passes --dota to this tool itself.)
/// The old DeveloperTools\SkynetGc DotaLocator only looked in Steam's library list and found nothing when Steam's registry root
/// does not hold the library (this PC: Steam at d:\steam, Dota in D:\SteamLibrary).
/// </summary>
internal static class DotaPath
{
    private const string AppId = "570";

    public static string? Win64Dir(out string source)
    {
        source = "";
        foreach (var exe in LauncherLibraryExecutables())
        {
            var dir = Path.GetDirectoryName(exe);
            if (dir != null && File.Exists(Path.Combine(dir, "dota2.exe"))) { source = "launcher library " + LauncherConfig; return Path.GetFullPath(dir); }
        }
        var root = SteamInstall();
        if (root != null) { source = "Steam install detection"; return Path.Combine(root, "game", "bin", "win64"); }
        return null;
    }

    private static string LauncherConfig => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SKYNET", "client", "config.json");

    private static IEnumerable<string> LauncherLibraryExecutables()
    {
        var result = new List<string>();
        try
        {
            if (!File.Exists(LauncherConfig)) return result;
            // Same tiny tolerant scan the hook uses for server JSON; keys are camelCase (ConfigStore).
            var o = J.Parse(File.ReadAllText(LauncherConfig));
            foreach (var g in J.L(o, "games"))
                if (J.U64(g, "appId") == 570 && J.S(g, "executablePath") is { Length: > 0 } p && p.EndsWith("dota2.exe", StringComparison.OrdinalIgnoreCase))
                    result.Add(p);
        }
        catch { }
        return result;
    }

    private static bool HasGameExecutable(string folder) =>
        !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, "game", "bin", "win64", "dota2.exe"));

    private static string? SteamInstall()
    {
        const string uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall\Steam App " + AppId;
        foreach (var registered in new[]
        {
            Reg(Registry.LocalMachine, @"SOFTWARE\" + uninstall, "InstallLocation"),
            Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + uninstall, "InstallLocation"),
            Reg(Registry.CurrentUser, @"Software\" + uninstall, "InstallLocation"),
        })
            if (HasGameExecutable(registered)) return Path.GetFullPath(registered);

        var roots = new[]
        {
            Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
            Environment.GetEnvironmentVariable("SteamPath") ?? "",
        };
        foreach (var steamRoot in roots.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).Select(p => Path.GetFullPath(p.Replace('/', Path.DirectorySeparatorChar))).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var library in Libraries(steamRoot))
            {
                var candidate = Path.Combine(library, "steamapps", "common", InstallDir(library) ?? "dota 2 beta");
                if (HasGameExecutable(candidate)) return Path.GetFullPath(candidate);
            }
        return null;
    }

    private static string Reg(RegistryKey hive, string subKey, string name)
    {
        try { using (var key = hive.OpenSubKey(subKey)) return key?.GetValue(name) as string ?? ""; }
        catch { return ""; }
    }

    private static IEnumerable<string> Libraries(string steamRoot)
    {
        var list = new List<string> { steamRoot };
        try
        {
            var file = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(file))
                foreach (Match m in Regex.Matches(File.ReadAllText(file), @"""path""\s+""(?<p>[^""]+)"""))
                {
                    var path = m.Groups["p"].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(path)) list.Add(path);
                }
        }
        catch { }
        return list;
    }

    private static string? InstallDir(string library)
    {
        try
        {
            var manifest = Path.Combine(library, "steamapps", "appmanifest_" + AppId + ".acf");
            if (!File.Exists(manifest)) return null;
            var m = Regex.Match(File.ReadAllText(manifest), @"""installdir""\s+""(?<d>[^""]+)""");
            return m.Success ? m.Groups["d"].Value : null;
        }
        catch { return null; }
    }
}
