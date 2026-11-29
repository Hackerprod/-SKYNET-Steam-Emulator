using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworkingUtils004: only CheckPingDataUpToDate, which is what the game's InitRelayNetworkAccess() calls (the SDK inline wrapper maps it to slot 7).
/// The legacy answered true and queued status callbacks; the legacy posted these callbacks to nobody that registered for them, so this answers true and posts nothing
/// (the SDR path through SteamNetworkingSocketsSerialized005 is not touched). Everything else of the interface stays a default slot.
/// </summary>
internal static class SteamNetworkingUtils
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var method = row.Name;
        if (method == "CheckPingDataUpToDate") return (o, r) => 1;
        return null;
    }
}
