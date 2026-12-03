using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// Family routing: the spec name selects the module, the module binds by method name (the spec gives the positions; signatures are stable across
/// versions) and looks at the row only where the shape really varies between versions. Every module exposes Find(SpecRow row, bool gs).
/// </summary>
internal static class Overrides
{
    public static Func<IfaceObj, long[], long>? Find(string spec, SpecRow row, bool gs)
    {
        if (Regex.IsMatch(spec, @"^SteamFriends\d+$")) return Social.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamClient\d+$")) return SteamClient.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamGameServer\d+$")) return Gs.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamUser\d+$")) return SteamUser.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMHTTP_INTERFACE_VERSION\d+$")) return Http.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMREMOTESTORAGE_INTERFACE_VERSION\d+$")) return RemoteStorage.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMINVENTORY_INTERFACE_V\d+$")) return SteamInventory.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamNetworkingSocketsSerialized\d+$")) return NetSerialized.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamNetworkingSockets\d+$")) return SteamNetworkingSockets.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamNetworkingUtils\d+$")) return SteamNetworkingUtils.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamNetworkingMessages\d+$")) return SteamNetworkingMessages.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamMatchMakingServers\d+$")) return SteamMatchmakingServers.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamMatchGameSearch\d+$")) return SteamGameSearch.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamParties\d+$")) return SteamParties.Find(row, gs);
        // SteamMasterServerUpdater: every call of the legacy implementation returns false/0, which is what the default slots do: no override
        if (Regex.IsMatch(spec, @"^SteamUtils\d+$")) return SteamUtils.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMUSERSTATS_INTERFACE_VERSION(00[3-9]|01\d)$")) return SteamUserStats.Find(row, gs);   // 001/002 have another layout
        if (Regex.IsMatch(spec, @"^SteamNetworking\d+$")) return SteamNetworking.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamMatchMaking\d+$")) return Lobbies.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMAPPS_INTERFACE_VERSION\d+$")) return SteamApps.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamInput\d+$")) return SteamInput.Find(row, gs);
        if (Regex.IsMatch(spec, @"^(SteamController\d+|STEAMCONTROLLER_INTERFACE_VERSION)$")) return SteamController.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMTIMELINE_INTERFACE_V\d+$")) return SteamTimeline.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMSCREENSHOTS_INTERFACE_VERSION\d+$")) return SteamScreenshots.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMHTMLSURFACE_INTERFACE_VERSION_\d+$")) return SteamHTMLSurface.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMMUSIC_INTERFACE_VERSION\d+$")) return SteamMusic.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMMUSICREMOTE_INTERFACE_VERSION\d+$")) return SteamMusicRemote.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMVIDEO_INTERFACE_V\d+$")) return SteamVideo.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMREMOTEPLAY_INTERFACE_VERSION\d+$")) return SteamRemotePlay.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMAPPLIST_INTERFACE_VERSION\d+$")) return SteamAppList.Find(row, gs);
        if (spec == "SteamGameCoordinator001") return GcBridge.Find(row, gs);
        if (Regex.IsMatch(spec, @"^STEAMUGC_INTERFACE_VERSION\d+$")) { if (!gs) SteamUGC.WarmUp(); return SteamUGC.Find(row, gs); }
        if (Regex.IsMatch(spec, @"^SteamGameServerStats\d+$")) return SteamGameServerStats.Find(row, gs);
        return null;
    }
}
