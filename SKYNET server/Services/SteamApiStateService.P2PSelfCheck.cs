using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET.Protocol;
using SKYNET_server.Models;

namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    /// <summary>
    /// Self-check for the sockets relay: a frame addressed to a game server is delivered to the session that registered it (with the id it was addressed to),
    /// a session speaks as a game server only when it owns it, close/reject frames may carry an end reason, legacy P2P is unchanged. Run with `--verify-p2p`.
    /// </summary>
    public static bool RunP2PSelfCheck(Action<string>? write = null)
    {
        write ??= _ => { };
        var failures = 0;
        void Check(bool condition, string name)
        {
            write($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition)
            {
                failures++;
            }
        }

        var service = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
        void Set(string field, object value) =>
            typeof(SteamApiStateService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);
        Set("_sync", new object());
        Set("_sessions", new Dictionary<string, ApiSession>(StringComparer.Ordinal));
        Set("_events", new List<ApiQueuedEvent>());
        Set("_flushSignal", new ManualResetEventSlim(false));
        Set("_presenceTimeout", TimeSpan.FromSeconds(90));
        Set("_sessionTimeout", TimeSpan.FromMinutes(30));
        Set("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
        Set("_gameServerLeases", new Dictionary<ulong, DateTime>());
        Set("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
        Set("_logger", NullLogger<SteamApiStateService>.Instance);
        Set("_state", new ApiState());
        Set("_nextEventSequence", InitialEventSequence());

        var host = SteamIdAllocator.IndividualSteamId(1000);
        var guest = SteamIdAllocator.IndividualSteamId(1001);
        var gs = SteamIdAllocator.GameServerSteamId(4321, true);
        void Login(string token, ulong id, string instance) =>
            service._sessions[token] = new ApiSession { AccessToken = token, SteamId = id, ProcessRole = "client", ClientInstanceId = instance, LastSeenUtc = DateTime.UtcNow };
        Login("host", host, "pc");
        Login("guest", guest, "laptop");

        ApiP2PPacketSend Frame(ulong to, P2PTransportKind kind, uint source, uint target, byte[]? payload = null, ulong local = 0) => new()
        {
            RemoteSteamId = to, TransportVersion = P2PTransportProtocol.CurrentVersion, Transport = P2PTransportProtocol.ToWireValue(kind), VirtualPort = 0,
            SourceConnectionId = source, TargetConnectionId = target, LocalSteamId = local, BufferBase64 = Convert.ToBase64String(payload ?? Array.Empty<byte>()),
        };
        ApiQueuedEvent Last() => service._events[^1];
        int Count() => service._events.Count;

        // before the game server is registered, a frame to its id is addressed to nobody in particular (as before)
        service.SendP2P("guest", Frame(gs, P2PTransportKind.SocketsOpen, 7, 0));
        Check(Last().RecipientSteamId == gs && Last().Event.TargetSteamId == 0, "unregistered game server id: the event keeps its address (nobody receives it)");

        var registered = service.RegisterGameServer(new ApiGameServerState { Server = new ApiGameServer { SteamId = gs, AppId = 480, IP = 1, Port = 27015, LoggedOn = true } }, "10.0.0.1", "host");
        Check(registered.Success && registered.SteamId == gs, "the host registers its game server");

        service.SendP2P("guest", Frame(gs, P2PTransportKind.SocketsOpen, 7, 0));
        var e = Last();
        Check(e.RecipientSteamId == host && e.RecipientProcessRole == "client" && e.RecipientClientInstanceId == "pc" && e.Event.TargetSteamId == gs && e.Event.RemoteSteamId == guest && e.Event.SourceConnectionId == 7,
            "open addressed to the game server id reaches the host session, tagged with the id, from the guest");

        // the host answers as the game server
        service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsAccept, 9, 7, null, gs));
        e = Last();
        Check(e.RecipientSteamId == guest && e.Event.RemoteSteamId == gs && e.Event.TargetSteamId == 0 && e.Event.TargetConnectionId == 7, "accept as the game server reaches the guest, from the game server id");

        // nobody else may speak as it
        service.SendP2P("guest", Frame(host, P2PTransportKind.SocketsData, 7, 9, null, gs));
        Check(Last().Event.RemoteSteamId == guest, "a session that does not own the game server speaks as itself");
        service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsData, 9, 7, null, SteamIdAllocator.GameServerSteamId(999, true)));
        Check(Last().Event.RemoteSteamId == host, "an unknown game server id in LocalSteamId is ignored");
        Login("host2", host, "other-instance");
        service.SendP2P("host2", Frame(guest, P2PTransportKind.SocketsData, 9, 7, null, gs));
        Check(Last().Event.RemoteSteamId == host, "another instance of the same user does not own it either");

        // end reason on close and reject, nothing on open/accept, nothing too long
        var reason = new byte[] { 0xE8, 0x03, 0, 0, (byte)'b', (byte)'y', (byte)'e' };
        var before = Count();
        Check(service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsClose, 9, 7, reason, gs)) == ApiP2PSendResult.Success && Count() == before + 1, "close with a reason is accepted");
        Check(service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsReject, 0, 7, reason, gs)) == ApiP2PSendResult.Success, "reject with a reason is accepted");
        Check(service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsOpen, 9, 0, reason)) == ApiP2PSendResult.InvalidRequest, "open with a payload is refused");
        Check(service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsAccept, 9, 7, reason)) == ApiP2PSendResult.InvalidRequest, "accept with a payload is refused");
        Check(service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsClose, 9, 7, new byte[257])) == ApiP2PSendResult.InvalidRequest, "a close payload over 256 bytes is refused");
        Check(service.SendP2P("guest", Frame(gs, P2PTransportKind.SocketsData, 7, 9, new byte[1500])) == ApiP2PSendResult.Success, "data keeps carrying payloads");

        // legacy P2P still addresses users only
        var legacy = new ApiP2PPacketSend { RemoteSteamId = gs, TransportVersion = 0, BufferBase64 = Convert.ToBase64String(new byte[] { 1 }) };
        service.SendP2P("guest", legacy);
        Check(Last().RecipientSteamId == gs && Last().Event.TargetSteamId == 0, "legacy P2P to a game server id is not redirected");

        // the owner is dropped with the game server
        service.LogOffGameServer(gs);
        service.SendP2P("guest", Frame(gs, P2PTransportKind.SocketsOpen, 8, 0));
        Check(Last().RecipientSteamId == gs && Last().Event.TargetSteamId == 0, "after LogOff the id is not routed any more");
        service.SendP2P("host", Frame(guest, P2PTransportKind.SocketsData, 9, 7, null, gs));
        Check(Last().Event.RemoteSteamId == host, "... and cannot be spoken as");

        // a registration without a session (a game server of an older hook) records no owner
        var anon = SteamIdAllocator.GameServerSteamId(5555, true);
        service.RegisterGameServer(new ApiGameServerState { Server = new ApiGameServer { SteamId = anon, AppId = 480, IP = 1, Port = 27016, LoggedOn = true } }, "10.0.0.1");
        service.SendP2P("guest", Frame(anon, P2PTransportKind.SocketsOpen, 8, 0));
        Check(Last().RecipientSteamId == anon && Last().Event.TargetSteamId == 0, "register without a session: no owner, frames are not redirected");

        write(failures == 0 ? "p2p self-check: all checks passed" : $"p2p self-check: {failures} failed");
        return failures == 0;
    }
}
