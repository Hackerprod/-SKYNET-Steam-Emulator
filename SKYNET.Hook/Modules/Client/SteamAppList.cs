using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamAppList (STEAMAPPLIST_INTERFACE_VERSION001). Follows the legacy steam_api SteamAppList (tag legacy-steam-api) for a machine where the only
/// installed app is the one the game is told it is (ISteamUtils::GetAppID): GetNumInstalledApps = 1 and GetInstalledApps writes that id (at most
/// unMaxAppIDs of them, nothing to a null buffer), GetAppInstallDir answers the game's own folder for it, and every other app, and every name, is
/// unknown: -1 with an empty buffer (the legacy read names and install folders from the Steam library manifests; that is not ported). The build id
/// stays the default 0. r[0] = this.
/// </summary>
internal static class SteamAppList
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "GetNumInstalledApps": return (o, r) => Valid(Srv.C.ReportedAppId) ? 1 : 0;
            case "GetInstalledApps": return (o, r) =>
            {
                if (!Valid(Srv.C.ReportedAppId) || (uint)r[2] == 0) return 0;
                if (r[1] != 0) Marshal.WriteInt32((IntPtr)r[1], unchecked((int)Srv.C.ReportedAppId));
                return 1;
            };
            case "GetAppName": return (o, r) => Write(r[2], (int)r[3], "", -1);
            case "GetAppInstallDir": return (o, r) =>
            {
                if (!Valid((uint)r[1]) || (uint)r[1] != Srv.C.ReportedAppId) return Write(r[2], (int)r[3], "", -1);
                var dir = GameDir();
                return Write(r[2], (int)r[3], dir, Encoding.UTF8.GetByteCount(dir));
            };
        }
        return null;
    }

    private static bool Valid(uint app) => app != 0 && app != uint.MaxValue;

    private static string GameDir()
    {
        try { return Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName) ?? ""; } catch { return ""; }
    }

    /// <summary>UTF-8 string into a caller buffer of cap bytes (truncated, always NUL-terminated); no write for a null buffer or cap &lt;= 0. Returns the given result.</summary>
    private static long Write(long dest, int cap, string s, int result)
    {
        if (dest == 0 || cap <= 0) return result;
        var b = Encoding.UTF8.GetBytes(s);
        var n = Math.Min(b.Length, cap - 1);
        Marshal.Copy(b, 0, (IntPtr)dest, n);
        Marshal.WriteByte((IntPtr)dest, n, 0);
        return result;
    }
}
