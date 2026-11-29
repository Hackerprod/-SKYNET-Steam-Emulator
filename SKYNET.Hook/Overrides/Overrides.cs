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
        if (Regex.IsMatch(spec, @"^SteamClient\d+$"))
        {
            switch (m)
            {
                case "CreateSteamPipe": return (o, r) => 1;
                case "BReleaseSteamPipe": return (o, r) => 1;
                case "ConnectToGlobalUser": return (o, r) => 1;
                case "CreateLocalUser": return (o, r) => 1;
                case "BShutdownIfAllPipesClosed": return (o, r) => 1;
            }
            var vi = Array.IndexOf(row.ParamNames, "pchVersion");
            if (vi >= 0 && (m.StartsWith("GetISteam", StringComparison.Ordinal)))
            {
                var isGs = m.StartsWith("GetISteamGameServer", StringComparison.Ordinal);
                // A client process that hosts a local game server asks for its interfaces with the handles
                // SteamGameServer_GetHSteamUser/Pipe returned (Hooks.GsHandle): those calls get the separate GS object.
                var hIdx = new System.Collections.Generic.List<int>();
                for (int i = 0; i < row.ParamNames.Length; i++)
                    if (row.ParamNames[i].StartsWith("hSteam", StringComparison.OrdinalIgnoreCase)) hIdx.Add(1 + i);
                return (o, r) =>
                {
                    var gsHandle = false;
                    foreach (var h in hIdx) if ((int)r[h] == Hooks.GsHandle) gsHandle = true;
                    var ver = N.ReadStr(r[1 + vi]);
                    if (gsHandle && !isGs && !gs) Log.W("GS handle route: " + m + " " + ver);
                    return (long)Factory.Get(ver, isGs || gs || gsHandle);
                };
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^SteamGameServer\d+$"))
        {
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
                case "GetHSteamUser": return (o, r) => 1;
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
            return Http.Handled.Contains(m) ? (o, r) => Http.Call(m, r) : null;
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
        if (Regex.IsMatch(spec, @"^STEAMINVENTORY_INTERFACE_V\d+$")) return SteamInventory.Find(m, row);
        if (Regex.IsMatch(spec, @"^SteamNetworkingSocketsSerialized\d+$"))
        {
            if (m == "GetCertAsync") return (o, r) => NetSerialized.GetCertAsync();
            return null;
        }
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
