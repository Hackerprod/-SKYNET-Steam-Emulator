using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamGameSearch (SteamMatchGameSearch001): there is no game search service, so every call that returns an EGameSearchErrorCode_t answers
/// Failed_Offline (7), like the legacy steam_api (tag legacy-steam-api). No state, no callbacks; RetrieveConnectionDetails leaves the buffer untouched. Client side only.
/// </summary>
internal static class SteamGameSearch
{
    private const int FailedOffline = 7;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        if (gs) return null;
        return row.Ret == "EGameSearchErrorCode_t" ? (o, r) => FailedOffline : (Func<IfaceObj, long[], long>?)null;
    }
}
