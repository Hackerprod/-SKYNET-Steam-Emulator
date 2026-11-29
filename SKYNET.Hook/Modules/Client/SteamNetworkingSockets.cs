using SKYNET.Iface;
namespace SKYNET.Hook;

/// <summary>
/// ISteamNetworkingSockets013, the twelve calls of the legacy implementation (listen, connect, accept, close, send, receive, connection info, poll groups), bound by exact
/// version so SteamNetworkingSocketsSerialized005 and the other versions stay untouched. Follows the legacy steam_api SteamNetworkingSockets
/// (tag legacy-steam-api) with the state machine in <see cref="Net"/>; every other slot (messages API, user data, real-time status, fake IPs, hosted servers...)
/// stays a default slot: the legacy did not implement them.
/// Differences from legacy: handles are global (a client and a game-server object of the same process mix them), a local CloseConnection posts the
/// (state -> None) callback of the real library instead of ProblemDetectedLocally, ConnectP2P to a listener of this process never leaves the process.
/// r[0] = this; HSteamNetConnection / HSteamListenSocket are 32 bits; bool results are the low byte.
/// </summary>
internal static class SteamNetworkingSockets
{
    public static Func<IfaceObj, long[], long>? Find(SpecRow row, bool gs)
    {
        var method = row.Name;
        switch (method)
        {
            case "CreateListenSocketP2P": return (o, r) => Net.Listen(o.Gs, (int)r[1]);
            case "ConnectP2P": return (o, r) => Net.Connect(o.Gs, (IntPtr)r[1], (int)r[2]);
            case "AcceptConnection": return (o, r) => Net.Accept((uint)r[1]);
            case "CloseConnection": return (o, r) => Net.Close((uint)r[1], (int)r[2], N.ReadStr(r[3])) ? 1 : 0;
            case "CloseListenSocket": return (o, r) => Net.CloseListen((uint)r[1]) ? 1 : 0;
            case "SendMessageToConnection": return (o, r) => Net.Send((uint)r[1], (IntPtr)r[2], (uint)r[3], (int)r[4], (IntPtr)r[5]);
            case "ReceiveMessagesOnConnection": return (o, r) => Net.ReceiveOnConnection((uint)r[1], (IntPtr)r[2], (int)r[3]);
            case "GetConnectionInfo": return (o, r) => Net.Info((uint)r[1], (IntPtr)r[2]) ? 1 : 0;
            case "CreatePollGroup": return (o, r) => Net.CreatePollGroup();
            case "DestroyPollGroup": return (o, r) => Net.DestroyPollGroup((uint)r[1]) ? 1 : 0;
            case "SetConnectionPollGroup": return (o, r) => Net.SetPollGroup((uint)r[1], (uint)r[2]) ? 1 : 0;
            case "ReceiveMessagesOnPollGroup": return (o, r) => Net.ReceiveOnPollGroup((uint)r[1], (IntPtr)r[2], (int)r[3]);
        }
        return null;
    }
}
