using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>Method overrides bound by interface family and method name (the spec gives positions; signatures are stable across versions).</summary>
internal static class Overrides
{
    public static Func<IfaceObj, long[], long>? Find(string spec, SpecRow row, bool gs)
    {
        var m = row.Name;
        if (Regex.IsMatch(spec, @"^SteamFriends\d+$"))
        {
            switch (m)
            {
                case "GetPersonaName": return (o, r) => Social.GetPersonaName(r);
                case "GetPersonaState": return (o, r) => Social.GetPersonaState(r);
                case "GetFriendCount": return (o, r) => Social.GetFriendCount(r);
                case "GetFriendByIndex": return (o, r) => Social.GetFriendByIndex(r);
                case "GetFriendRelationship": return (o, r) => Social.GetFriendRelationship(r);
                case "GetFriendPersonaState": return (o, r) => Social.GetFriendPersonaState(r);
                case "GetFriendPersonaName": return (o, r) => Social.GetFriendPersonaName(r);
                case "HasFriend": return (o, r) => Social.HasFriend(r);
                case "GetFriendRichPresence": return (o, r) => Social.GetFriendRichPresence(r);
                case "GetFriendGamePlayed": return (o, r) => Social.GetFriendGamePlayed(r);
                case "SetRichPresence": return (o, r) => Social.SetRichPresence(r);
                case "RequestUserInformation": return (o, r) => Social.RequestUserInformation(r);
                case "IsUserInSource": return (o, r) => Social.IsUserInSource(r);
                case "GetSmallFriendAvatar": return (o, r) => Social.GetSmallFriendAvatar(r);
                case "GetMediumFriendAvatar": return (o, r) => Social.GetMediumFriendAvatar(r);
                case "GetLargeFriendAvatar": return (o, r) => Social.GetLargeFriendAvatar(r);
                case "ActivateGameOverlay": return (o, r) => Social.ActivateGameOverlay(r);
                case "ActivateGameOverlayToUser": return (o, r) => Social.ActivateGameOverlayToUser(r);
                case "ActivateGameOverlayToWebPage": return (o, r) => Social.ActivateGameOverlayToWebPage(r);
                case "ActivateGameOverlayToStore": return (o, r) => Social.ActivateGameOverlayToStore(r);
                case "ActivateGameOverlayInviteDialog": case "ActivateGameOverlayRemotePlayTogetherInviteDialog": return (o, r) => Social.ActivateGameOverlayInviteDialog(r);
                case "ActivateGameOverlayInviteDialogConnectString": return (o, r) => Social.ActivateGameOverlayInviteDialogConnectString(r);
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^SteamClient\d+$")) return SteamClient.Find(row, gs);
        if (Regex.IsMatch(spec, @"^SteamGameServer\d+$"))
        {
            if (m == "InitGameServer")
            {   // the original SteamInternal_GameServer_Init_V2 / SteamGameServer_Init ends here (011-015 only); the parameters are bound by name
                var iIp = Array.IndexOf(row.ParamNames, "unIP"); var iGp = Array.IndexOf(row.ParamNames, "usGamePort");
                var iQp = Array.IndexOf(row.ParamNames, "usQueryPort"); var iVer = Array.IndexOf(row.ParamNames, "pchVersionString");
                if (iIp < 0 || iGp < 0 || iQp < 0 || iVer < 0) Log.W("SHIM-WARN ISteamGameServer.InitGameServer of " + spec + ": parameters unIP/usGamePort/usQueryPort/pchVersionString not found by name in the spec (" + string.Join(",", row.ParamNames) + "): the server will NOT register");
                else
                    return (o, r) =>
                    {
                        var ver = N.ReadStr(r[1 + iVer]);
                        Log.W("ISteamGameServer.InitGameServer ip=" + (uint)r[1 + iIp] + " port=" + (ushort)r[1 + iGp] + " query=" + (ushort)r[1 + iQp] + " version=" + ver);
                        Gs.Init((uint)r[1 + iIp], (ushort)r[1 + iGp], (ushort)r[1 + iQp], ver);
                        return 1;
                    };
            }
            return Gs.Handled.Contains(m) ? (o, r) => Gs.Dispatch(m, r) : null;
        }
        if (Regex.IsMatch(spec, @"^SteamUser\d+$"))
        {
            switch (m)
            {
                case "GetAuthSessionTicket": return (o, r) => Auth.GetTicket((IntPtr)r[1], (int)r[2], (IntPtr)r[3], false);
                case "BeginAuthSession": return (o, r) => Auth.Begin((IntPtr)r[1], (int)r[2], (ulong)r[3], false);
                case "EndAuthSession": return (o, r) => { Auth.End((ulong)r[1], false); return 0; };
                case "CancelAuthTicket": return (o, r) => { Auth.Cancel((uint)r[1], false); return 0; };
                case "GetSteamID": return (o, r) => { Marshal.WriteInt64((IntPtr)r[1], (long)(Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId)); return r[1]; };
                case "BLoggedOn": return (o, r) => 1;
                case "GetHSteamUser": return (o, r) => o.Gs ? SteamClientShim.GsHandle : Hub.ClientUser;
                case "GetUserDataFolder": return (o, r) => RemoteStorage.GetUserDataFolder(r);
                case "StartVoiceRecording": return (o, r) => SteamUser.StartVoiceRecording();
                case "StopVoiceRecording": return (o, r) => SteamUser.StopVoiceRecording();
                case "GetAvailableVoice": return (o, r) => SteamUser.GetAvailableVoice(r);
                case "GetVoice": return (o, r) => SteamUser.GetVoice(r);
                case "DecompressVoice": return (o, r) => SteamUser.DecompressVoice(r);
                case "GetVoiceOptimalSampleRate": return (o, r) => SteamUser.GetVoiceOptimalSampleRate();
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^STEAMHTTP_INTERFACE_VERSION\d+$"))
        {
            return Http.Handled.Contains(m) ? (o, r) => Http.Call(m, r, o.Gs) : null;
        }
        if (Regex.IsMatch(spec, @"^STEAMREMOTESTORAGE_INTERFACE_VERSION\d+$"))
        {
            switch (m)
            {
                case "FileExists": return (o, r) => RemoteStorage.FileExists(r);
                case "FileForget": return (o, r) => RemoteStorage.FileForget(r);
                case "GetFileSize": return (o, r) => RemoteStorage.GetFileSize(r);
                case "GetFileTimestamp": return (o, r) => RemoteStorage.GetFileTimestamp(r);
                case "FileRead": return (o, r) => RemoteStorage.FileRead(r);
                case "FileWrite": return (o, r) => RemoteStorage.FileWrite(r);
                case "FileWriteAsync": return (o, r) => RemoteStorage.FileWriteAsync(r);
                case "FileDelete": return (o, r) => RemoteStorage.FileDelete(r);
                case "GetFileCount": return (o, r) => RemoteStorage.GetFileCount(r);
                case "GetFileNameAndSize": return (o, r) => RemoteStorage.GetFileNameAndSize(r);
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^STEAMINVENTORY_INTERFACE_V\d+$")) return gs ? null : SteamInventory.Find(m, row);   // no game-server inventory object: its call results would complete on the client queue
        if (Regex.IsMatch(spec, @"^SteamNetworkingSocketsSerialized\d+$"))
        {
            if (m == "GetCertAsync") return (o, r) => NetSerialized.GetCertAsync(o.Gs);
            return null;
        }
        if (spec == "SteamNetworkingSockets013") return SteamNetworkingSockets.Find(m);   // exact versions: Spacewar's; Dota only uses ...Serialized005 (above)
        if (spec == "SteamNetworkingUtils004") return SteamNetworkingUtils.Find(m);
        if (spec == "SteamMatchMakingServers003") return SteamMatchmakingServers.Find(m);
        if (Regex.IsMatch(spec, @"^SteamUtils\d+$"))
        {
            switch (m)
            {
                case "IsAPICallCompleted": return (o, r) => { var ok = Hub.IsCallCompleted((ulong)r[1], out var f); if (r[2] != 0) Marshal.WriteByte((IntPtr)r[2], (byte)(f ? 1 : 0)); return ok ? 1 : 0; };
                case "GetAPICallFailureReason": return (o, r) => -1;
                case "GetAPICallResult": return (o, r) => { var ok = Hub.GetCallResult((ulong)r[1], (IntPtr)r[2], (int)r[3], (int)r[4], out var f); if (r[5] != 0) Marshal.WriteByte((IntPtr)r[5], (byte)(f ? 1 : 0)); return ok ? 1 : 0; };
                case "GetServerRealTime": return (o, r) => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                case "GetAppID": return (o, r) => Srv.C.ReportedAppId;
                case "GetConnectedUniverse": return (o, r) => 1;
                case "GetSteamUILanguage": return (o, r) => (long)N.Str(Srv.C.Language);
                case "GetIPCountry": return (o, r) => (long)N.Str("US");
                case "SetOverlayNotificationPosition": return (o, r) => SteamUtils.SetOverlayNotificationPosition(r);
                case "SetOverlayNotificationInset": return (o, r) => SteamUtils.SetOverlayNotificationInset(r);
                case "IsOverlayEnabled": return (o, r) => 1;
                case "GetImageSize": return (o, r) => SteamUtils.GetImageSize(r);
                case "GetImageRGBA": return (o, r) => SteamUtils.GetImageRGBA(r);
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^STEAMUSERSTATS_INTERFACE_VERSION(00[3-9]|01\d)$")) return SteamUserStats.Find(row, gs);   // 001/002 have another layout
        if (spec == "SteamNetworking005") return SteamNetworking.Find(m);   // ISteamNetworking P2P (the UNET transport of Farm Together)
        if (spec == "SteamMatchMaking009") return Lobbies.Find(m);   // exact version: 001-008 have different CreateLobby/JoinLobby signatures
        if (Regex.IsMatch(spec, @"^STEAMAPPS_INTERFACE_VERSION\d+$")) return SteamApps.Find(m);
        if (Regex.IsMatch(spec, @"^SteamInput\d+$")) return SteamInput.Find(m);
        if (spec == "SteamGameCoordinator001")
        {
            switch (m)
            {
                case "SendMessage": return (o, r) => GcBridge.SendMessage(o, (uint)r[1], (IntPtr)r[2], (uint)r[3]);
                case "IsMessageAvailable": return (o, r) => GcBridge.IsMessageAvailable(o, (IntPtr)r[1]);
                case "RetrieveMessage": return (o, r) => GcBridge.RetrieveMessage(o, (IntPtr)r[1], (IntPtr)r[2], (uint)r[3], (IntPtr)r[4]);
            }
        }
        return null;
    }
}
