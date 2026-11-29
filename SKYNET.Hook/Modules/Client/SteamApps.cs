using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamApps (STEAMAPPS_INTERFACE_VERSION001..009), every override of the interface in one place. Follows the legacy steam_api
/// SteamApps + DLCManager + AppEntitlementManager + AppContentManager (tag legacy-steam-api) with its DEFAULT configuration:
/// legacy [Game Settings] UnlockAllDLC defaulted to true and the launcher never wrote a [DLC] section or DLC.txt, so
/// DLCManager.IsOwned/IsInstalled answered true for every non-zero AppId. That is the rule here, without any config key:
///  - BIsDlcInstalled(app)  = DLCManager.HasDLC = owned and installed = app != 0.
///  - BIsSubscribedApp(app) = AppEntitlementManager.HasLicense = the reported app id, or an owned DLC = app != 0.
///  - BIsAppInstalled(app)  = AppContentManager.IsAppInstalled = the reported app id, or an installed DLC = app != 0.
///  - BIsSubscribed         = true (legacy constant; the same ownership state the two calls above report).
///  - GetCurrentGameLanguage / GetAvailableGameLanguages = the ini language.
/// 0 and 0xFFFFFFFF (k_uAppIdInvalid) are never owned. Also answered, as the legacy did: GetEarliestPurchaseUnixTime (1), InstallDLC (posts DlcInstalled_t 1005 for
/// an owned app), MarkContentCorrupt (true), GetAppInstallDir (the app manifest's folder when steamapps\appmanifest_&lt;app&gt;.acf is found walking up from the game folder,
/// else the game folder), GetAppOwner (the local user), GetDlcDownloadProgress (owned: true, 0 of 0 bytes), GetAppBuildId (the manifest's buildid, else 0),
/// GetLaunchCommandLine (the process command line without the executable), SetDlcContext, GetNumBetas (1) / GetBetaInfo (index 0 = the "public" branch) / SetActiveBeta.
/// The rest stays a default slot (the legacy returned stubs, or needs data nobody feeds: an empty DLC catalog gives GetDLCCount 0 / BGetDLCDataByIndex false, which equals the default).
/// r[0] = this; AppId_t = low 32 bits of the register; bool results go out as 0/1.
/// </summary>
internal static class SteamApps
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var method = row.Name;
        switch (method)
        {
            case "BIsSubscribed": return (o, r) => 1;
            case "BIsSubscribedApp": return (o, r) => Owned((uint)r[1]) ? 1 : 0;
            case "BIsDlcInstalled": return (o, r) => Owned((uint)r[1]) ? 1 : 0;
            case "BIsAppInstalled": return (o, r) => Owned((uint)r[1]) ? 1 : 0;
            case "GetCurrentGameLanguage": case "GetAvailableGameLanguages": return (o, r) => (long)N.Str(Srv.C.Language);
            case "GetEarliestPurchaseUnixTime": return (o, r) => 1;
            case "InstallDLC": return (o, r) => { if (Owned((uint)r[1])) Hub.Post(1005, BitConverter.GetBytes((uint)r[1]), o.Gs); return 0; };   // DlcInstalled_t
            case "MarkContentCorrupt": return (o, r) => 1;
            case "GetAppInstallDir": return (o, r) => Utf8((IntPtr)r[2], (int)Math.Min((uint)r[3], int.MaxValue), InstallDir((uint)r[1]));
            case "GetAppOwner": return (o, r) => { Marshal.WriteInt64((IntPtr)r[1], (long)(Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId)); return r[1]; };
            case "GetDlcDownloadProgress": return (o, r) => DlcProgress((uint)r[1], (IntPtr)r[2], (IntPtr)r[3]);
            case "GetAppBuildId": return (o, r) => BuildId();
            case "GetLaunchCommandLine": return (o, r) => Utf8((IntPtr)r[1], (int)r[2], CommandLineArguments());
            case "SetDlcContext": return (o, r) => (uint)r[1] == 0 || Owned((uint)r[1]) ? 1 : 0;
            case "GetNumBetas": return (o, r) => { U32((IntPtr)r[1], 1); U32((IntPtr)r[2], 0); return 1; };
            case "GetBetaInfo": { var last = row.ParamNames.Length > 7; return (o, r) => BetaInfo((int)r[1], r, last); }   // v008 has 7 parameters, v009 adds punLastUpdated
            case "SetActiveBeta": return (o, r) => { var n = N.ReadStr(r[1]).Trim(); return n.Length == 0 || n.Equals("public", StringComparison.OrdinalIgnoreCase) ? 1 : 0; };
        }
        return null;
    }

    /// <summary>Legacy unlock-all rule: any valid AppId is owned and installed.</summary>
    public static bool Owned(uint appId) => appId != 0 && appId != uint.MaxValue;

    /// <summary>The folder of the game process (where content, workshop and manifest folders are looked up); a self-test replaces it.</summary>
    internal static string GameDir
    {
        get
        {
            if (_gameDir.Length == 0) { try { _gameDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName) ?? ""; } catch { } }
            return _gameDir;
        }
        set { _gameDir = value; }
    }
    private static string _gameDir = "";

    private static void U32(IntPtr p, uint v) { if (p != IntPtr.Zero) Marshal.WriteInt32(p, unchecked((int)v)); }

    /// <summary>UTF-8 copy into a caller buffer, truncated, always NUL terminated; returns the bytes copied (without the NUL).</summary>
    private static long Utf8(IntPtr dest, int size, string value)
    {
        if (dest == IntPtr.Zero || size <= 0) return 0;
        var b = Encoding.UTF8.GetBytes(value ?? "");
        var n = Math.Min(b.Length, size - 1);
        if (n > 0) Marshal.Copy(b, 0, dest, n);
        Marshal.WriteByte(dest, n, 0);
        return n;
    }

    /// <summary>steamapps\appmanifest_&lt;app&gt;.acf of the library the game folder lives in (walking up to a folder named steamapps): the "installdir" folder and the "buildid".</summary>
    private static bool Manifest(uint app, out string installDir, out int buildId)
    {
        installDir = ""; buildId = 0;
        try
        {
            for (var d = new DirectoryInfo(GameDir); d != null; d = d.Parent)
            {
                if (!string.Equals(d.Name, "steamapps", StringComparison.OrdinalIgnoreCase)) continue;
                var f = Path.Combine(d.FullName, "appmanifest_" + app + ".acf");
                if (!File.Exists(f)) return false;
                foreach (var line in File.ReadAllLines(f))
                {
                    var parts = line.Split(new[] { '"' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                    if (parts.Length < 2) continue;
                    if (parts[0] == "installdir") installDir = Path.Combine(d.FullName, "common", parts[1]);
                    else if (parts[0] == "buildid") int.TryParse(parts[1], out buildId);
                }
                return true;
            }
        }
        catch (Exception ex) { Log.W("SteamApps manifest: " + ex.Message); }
        return false;
    }

    private static string InstallDir(uint app) => Manifest(app, out var dir, out _) && dir.Length > 0 ? dir : GameDir;

    private static long BuildId() { Manifest(Srv.C.ReportedAppId, out _, out var b); return b; }

    private static long DlcProgress(uint app, IntPtr downloaded, IntPtr total)
    {
        if (!Owned(app)) return 0;
        if (downloaded != IntPtr.Zero) Marshal.WriteInt64(downloaded, 0);
        if (total != IntPtr.Zero) Marshal.WriteInt64(total, 0);
        return 1;
    }

    /// <summary>bool GetBetaInfo(index, uint32* flags, uint32* buildId, char* name, int cchName, char* description, int cchDescription[, uint32* lastUpdated]): index 0 is the default branch.</summary>
    private static long BetaInfo(int index, long[] r, bool last)
    {
        if (index != 0) return 0;
        U32((IntPtr)r[2], 0); U32((IntPtr)r[3], (uint)BuildId());
        Utf8((IntPtr)r[4], (int)r[5], "public"); Utf8((IntPtr)r[6], (int)r[7], "Default branch");
        if (last) U32((IntPtr)r[8], 0);
        return 1;
    }

    /// <summary>The process command line without the executable (quoted or not), as GetLaunchCommandLine returns it.</summary>
    private static string CommandLineArguments()
    {
        var c = Environment.CommandLine ?? "";
        var i = 0;
        while (i < c.Length && char.IsWhiteSpace(c[i])) i++;
        if (i >= c.Length) return "";
        if (c[i] == '"') { i++; while (i < c.Length && c[i] != '"') i++; if (i < c.Length) i++; }
        else while (i < c.Length && !char.IsWhiteSpace(c[i])) i++;
        while (i < c.Length && char.IsWhiteSpace(c[i])) i++;
        return i < c.Length ? c.Substring(i) : "";
    }
}
