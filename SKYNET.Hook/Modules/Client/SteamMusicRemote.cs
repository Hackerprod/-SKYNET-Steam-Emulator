using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamMusicRemote (STEAMMUSICREMOTE_INTERFACE_VERSION001). Follows the legacy steam_api SteamMusicRemote (tag legacy-steam-api): a state keeper
/// without callbacks. Registration is the only state that changes answers: while registered, the Enable* / Update* / *WillChange / *DidChange calls
/// return true (a few with a validity check on their arguments), and while not registered every call returns false. Activation is remembered for
/// BIsCurrentMusicRemote. Bool arguments are the low byte of the register. r[0] = this.
/// </summary>
internal static class SteamMusicRemote
{
    private static volatile bool _registered, _active;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        switch (row.Name)
        {
            case "RegisterSteamMusicRemote": return (o, r) => { if (N.ReadStr(r[1]).Trim().Length == 0) return 0; _registered = true; return 1; };
            case "DeregisterSteamMusicRemote": return (o, r) => { _registered = _active = false; return 1; };
            case "BIsCurrentMusicRemote": return (o, r) => _registered && _active ? 1 : 0;
            case "BActivationSuccess": return (o, r) => { _active = _registered && (byte)r[1] != 0; return _registered ? 1 : 0; };
            case "SetDisplayName": return (o, r) => _registered && N.ReadStr(r[1]).Trim().Length > 0 ? 1 : 0;
            case "SetPNGIcon_64x64": case "UpdateCurrentEntryCoverArt": return (o, r) => _registered && r[1] != 0 && (uint)r[2] > 0 ? 1 : 0;
            case "UpdateCurrentEntryElapsedSeconds": return (o, r) => _registered && (int)r[1] >= 0 ? 1 : 0;
            case "SetQueueEntry": case "SetPlaylistEntry": return (o, r) => _registered && (int)r[1] >= 0 && (int)r[2] >= 0 ? 1 : 0;
            case "SetCurrentQueueEntry": case "SetCurrentPlaylistEntry": return (o, r) => _registered && (int)r[1] >= 0 ? 1 : 0;
            case "EnablePlayPrevious": case "EnablePlayNext": case "EnableShuffled": case "EnableLooped": case "EnableQueue": case "EnablePlaylists":
            case "UpdatePlaybackStatus": case "UpdateShuffled": case "UpdateLooped": case "UpdateVolume":
            case "CurrentEntryWillChange": case "CurrentEntryIsAvailable": case "UpdateCurrentEntryText": case "CurrentEntryDidChange":
            case "QueueWillChange": case "ResetQueueEntries": case "QueueDidChange":
            case "PlaylistWillChange": case "ResetPlaylistEntries": case "PlaylistDidChange":
                return (o, r) => _registered ? 1 : 0;
        }
        return null;
    }
}
