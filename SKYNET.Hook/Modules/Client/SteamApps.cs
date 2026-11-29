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
///  - GetCurrentGameLanguage = the ini language.
/// 0 and 0xFFFFFFFF (k_uAppIdInvalid) are never owned. Everything else of the interface stays a default slot (legacy returned
/// stubs, or needs data nobody feeds: empty DLC catalog => GetDLCCount 0 / BGetDLCDataByIndex false, which equals the default).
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
            case "GetCurrentGameLanguage": return (o, r) => (long)N.Str(Srv.C.Language);
        }
        return null;
    }

    /// <summary>Legacy unlock-all rule: any valid AppId is owned and installed.</summary>
    public static bool Owned(uint appId) => appId != 0 && appId != uint.MaxValue;
}
