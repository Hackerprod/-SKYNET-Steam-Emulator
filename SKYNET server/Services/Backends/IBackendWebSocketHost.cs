using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// What the relay needs from the backend modules for WebSocket connections: the module decides on the upgrade request, then sees every message and the end of the connection.
/// None of the calls throws; a module failure is reported in the result.
/// </summary>
public interface IBackendWebSocketHost
{
    WebSocketLimits Limits { get; }

    /// <summary>Runs the module's <c>open</c> event for the upgrade request. Accepted: the relay answers 101 and serves the connection; otherwise see <see cref="BackendWsAction"/>.</summary>
    Task<BackendWsOpenResult> OpenAsync(BackendRequest upgrade, CancellationToken ct);

    /// <summary>Delivers one complete message (exactly one of <paramref name="bytes"/> and <paramref name="text"/>) and returns what the module queued.</summary>
    Task<BackendWsStep> MessageAsync(int connId, bool binary, byte[]? bytes, string? text, CancellationToken ct);

    /// <summary>The connection ended: unregisters it and delivers the <c>close</c> event unless the module was reloaded meanwhile. The relay calls it exactly once per accepted connection.</summary>
    Task ClosedAsync(int connId, int code, string reason, bool clean, string note);
}

public enum BackendWsAction
{
    /// <summary>The module accepted: 101, then frames.</summary>
    Accept,

    /// <summary>The module answered the upgrade request with an ordinary HTTP response (also the 500 of a failed <c>open</c> and the 503 of a full module).</summary>
    Respond,

    /// <summary>No module claims the host, the module has no websocket entry point, or it did not decide: the upgrade is forwarded to the real server.</summary>
    Forward,
}

public sealed record BackendWsOutput(bool Binary, byte[] Payload);

/// <summary>What one module invocation queued: frames to send in order, then optionally a close. <paramref name="Error"/> asks the relay to close with 1011 after the sends.</summary>
public sealed record BackendWsStep(IReadOnlyList<BackendWsOutput> Sends, int? CloseCode, string? CloseReason, string? Error);

/// <param name="Released">Completes with a close code when the module's runtime goes away (reload, failed rebuild, unload) while the connection is open.</param>
public sealed record BackendWsOpenResult(
    BackendWsAction Action, string ModuleId, int ConnId, BackendResponse? Response, BackendWsStep Initial, string? Error, long Ms, Task<int> Released);
