using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.OrigSpike;

/// <summary>Method overrides bound by interface family and method name (the spec gives positions; signatures are stable across versions).</summary>
internal static class Overrides
{
    public static Func<IfaceObj, long[], long>? Find(string spec, SpecRow row, bool gs)
    {
        var m = row.Name;
        if (Factory.Stage >= 2 && Regex.IsMatch(spec, @"^SteamFriends\d+$"))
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
                return (o, r) => (long)Factory.Get(N.ReadStr(r[1 + vi]), isGs || gs);
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^SteamUser\d+$"))
        {
            switch (m)
            {
                case "GetSteamID": return (o, r) => { Marshal.WriteInt64((IntPtr)r[1], (long)(Srv.SelfId != 0 ? Srv.SelfId : 76561197960265728UL + Srv.C.AccountId)); return r[1]; };
                case "BLoggedOn": return (o, r) => 1;
                case "GetHSteamUser": return (o, r) => 1;
            }
            return null;
        }
        if (Regex.IsMatch(spec, @"^SteamUtils\d+$"))
        {
            switch (m)
            {
                case "GetServerRealTime": return (o, r) => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                case "GetAppID": return (o, r) => Srv.C.AppId;
                case "GetConnectedUniverse": return (o, r) => 1;
                case "GetSteamUILanguage": return (o, r) => (long)N.Str("english");
                case "GetIPCountry": return (o, r) => (long)N.Str("US");
            }
            return null;
        }
        if (spec.StartsWith("STEAMAPPS_INTERFACE_VERSION") && m == "GetCurrentGameLanguage") return (o, r) => (long)N.Str("english");
        if (Factory.Stage >= 4 && spec == "SteamGameCoordinator001")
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
