using System.Runtime.InteropServices;
using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworkingSockets (001, 002..004, 006, 008..013), bound by method name for every version; the spec row says where the shape differs:
///  - the listen/connect calls with and without the trailing options (int, SteamNetworkingConfigValue_t*) arguments, which are not read;
///  - SendMessageToConnection with and without the message number out parameter; SendMessages with and without bDeleteFailedMessages (every message is released);
///  - CreateSocketPair with and without the two peer identities; the hosted-dedicated-server calls are the P2P ones;
///  - the 001 layout (SteamID based connect, SteamNetworkingMessage001_t, SteamNetConnectionInfo001_t) is another ABI: those rows stay default slots.
/// Follows the legacy steam_api SteamNetworkingSockets and its per-version wrappers (tag legacy-steam-api) with the state machine in <see cref="Net"/>: listen,
/// connect (loopback in this process, else relayed through the server), accept, close, send/receive, poll groups, user data and name, flush, detailed status,
/// socket pairs, listen socket addresses, lanes, identity, authentication status. ConnectByIPAddress answers 0 (an IP peer has no identity to route through the
/// relay); the real-time and quick statistics structures, relay tickets, fake IPs, certificates, custom signaling signals and RunCallbacks keep their default answers.
/// Differences from legacy: handles are global (a client and a game-server object of the same process mix them), a local CloseConnection posts the
/// (state -> None) callback of the real library instead of ProblemDetectedLocally, ConnectP2P to a listener of this process never leaves the process.
/// The struct offsets are the 1.65 ones for every version (not verifiable against older headers here).
/// r[0] = this; HSteamNetConnection / HSteamListenSocket are 32 bits; bool results are the low byte.
/// </summary>
internal static class SteamNetworkingSockets
{
    private const int NoMatch = 42, NoConnection = 3, Current = 100;

    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var n = row.ParamTypes.Length;
        string P(int i) => i < n ? row.ParamTypes[i] : "";
        switch (row.Name)
        {
            case "CreateListenSocketP2P":
            case "CreateHostedDedicatedServerListenSocket": return (o, r) => Net.Listen(o.Gs, (int)r[1]);
            case "CreateListenSocketIP": return (o, r) => Net.ListenIP(o.Gs, (IntPtr)r[1]);
            case "ConnectP2P":
            case "ConnectToHostedDedicatedServer":
                return P(0).Contains("Identity") ? (Func<IfaceObj, long[], long>)((o, r) => Net.Connect(o.Gs, (IntPtr)r[1], (int)r[2])) : null;   // 001 connects by CSteamID
            case "ConnectP2PCustomSignaling":   // (signaling object, peer identity, [remote virtual port,] options): the signaling transport is the game's own, the route is the relay
                return row.ParamNames.Contains("nRemoteVirtualPort") ? (Func<IfaceObj, long[], long>)((o, r) => Net.Connect(o.Gs, (IntPtr)r[2], (int)r[3])) : (o, r) => Net.Connect(o.Gs, (IntPtr)r[2], 0);
            case "AcceptConnection": return (o, r) => Net.Accept((uint)r[1]);
            case "CloseConnection": return (o, r) => Net.Close((uint)r[1], (int)r[2], N.ReadStr(r[3])) ? 1 : 0;
            case "CloseListenSocket": return (o, r) => Net.CloseListen((uint)r[1]) ? 1 : 0;
            case "SetConnectionUserData": return (o, r) => Net.SetUserData((uint)r[1], r[2]) ? 1 : 0;
            case "GetConnectionUserData": return (o, r) => Net.GetUserData((uint)r[1]);
            case "SetConnectionName": return (o, r) => { Net.SetName((uint)r[1], N.ReadStr(r[2])); return 0; };
            case "GetConnectionName": return (o, r) => Net.GetName((uint)r[1], (IntPtr)r[2], (int)r[3]) ? 1 : 0;
            case "SendMessageToConnection":
                return n > 4 ? (Func<IfaceObj, long[], long>)((o, r) => Net.Send((uint)r[1], (IntPtr)r[2], (uint)r[3], (int)r[4], (IntPtr)r[5])) : (o, r) => Net.Send((uint)r[1], (IntPtr)r[2], (uint)r[3], (int)r[4], IntPtr.Zero);
            case "SendMessages": return (o, r) => { Net.SendMessages((int)r[1], (IntPtr)r[2], (IntPtr)r[3]); return 0; };
            case "FlushMessagesOnConnection": return (o, r) => Net.Flush((uint)r[1]);
            case "ReceiveMessagesOnConnection": return P(1).Contains("001") ? null : (Func<IfaceObj, long[], long>)((o, r) => Net.ReceiveOnConnection((uint)r[1], (IntPtr)r[2], (int)r[3]));
            case "GetConnectionInfo": return P(1).Contains("001") ? null : (Func<IfaceObj, long[], long>)((o, r) => Net.Info((uint)r[1], (IntPtr)r[2]) ? 1 : 0);
            case "GetConnectionRealTimeStatus": return (o, r) => Net.RealTimeStatus((uint)r[1]);
            case "GetDetailedConnectionStatus": return (o, r) => Net.Detailed((uint)r[1], (IntPtr)r[2], (int)r[3]);
            case "GetListenSocketAddress": return (o, r) => Net.ListenAddress((uint)r[1], (IntPtr)r[2]) ? 1 : 0;
            case "CreateSocketPair":
                return n > 4 ? (Func<IfaceObj, long[], long>)((o, r) => Net.SocketPair(o.Gs, (IntPtr)r[1], (IntPtr)r[2], (IntPtr)r[4], (IntPtr)r[5]) ? 1 : 0) : (o, r) => Net.SocketPair(o.Gs, (IntPtr)r[1], (IntPtr)r[2], IntPtr.Zero, IntPtr.Zero) ? 1 : 0;
            case "ConfigureConnectionLanes": return (o, r) => Net.ConfigureLanes((uint)r[1], (int)r[2]);
            case "GetIdentity": return (o, r) => { if (r[1] == 0) return 0; NetStructs.WriteIdentity((IntPtr)r[1], Net.IdOf(o.Gs)); return 1; };
            case "ResetIdentity": return (o, r) => { if (r[1] != 0) for (var i = 0; i < NetStructs.IdentitySize; i += 8) Marshal.WriteInt64((IntPtr)r[1], i, 0); return 0; };
            case "InitAuthentication": return (o, r) => Current;
            case "GetAuthenticationStatus": return (o, r) => { var b = NetSerialized.AuthStatus(); if (r[1] != 0) Marshal.Copy(b, 0, (IntPtr)r[1], b.Length); return Current; };
            case "CreatePollGroup": return (o, r) => Net.CreatePollGroup();
            case "DestroyPollGroup": return (o, r) => Net.DestroyPollGroup((uint)r[1]) ? 1 : 0;
            case "SetConnectionPollGroup": return (o, r) => Net.SetPollGroup((uint)r[1], (uint)r[2]) ? 1 : 0;
            case "ReceiveMessagesOnPollGroup": return (o, r) => Net.ReceiveOnPollGroup((uint)r[1], (IntPtr)r[2], (int)r[3]);
            case "GetHostedDedicatedServerAddress": return (o, r) => NoMatch;
            case "GetGameCoordinatorServerLogin": return (o, r) => NoConnection;
            case "GetRemoteFakeIPForConnection": return (o, r) => NoMatch;
        }
        return null;
    }
}
