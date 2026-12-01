namespace SKYNET_server.Services.Backends;

/// <summary>What the relay needs from the backend modules: which hosts are claimed, and an answer per request. It never throws.</summary>
public interface IBackendRouter
{
    /// <summary>True when an enabled module owns this TLS server name (lock-free snapshot read).</summary>
    bool Claims(string host);

    /// <summary>The id of the module that owns this TLS server name, null when none does.</summary>
    string? ModuleOf(string host);

    /// <summary>Runs the module of the request's host under that module's lock. A build error, exception or limit gives a 500 response with <see cref="BackendDecision.Error"/> set.</summary>
    Task<BackendDecision> HandleAsync(BackendRequest request, CancellationToken ct);

    /// <summary>WebSocket upgrades of claimed hosts: the module's <c>open</c>, its messages and the end of the connection.</summary>
    IBackendWebSocketHost WebSockets { get; }
}

/// <param name="Host">The claimed TLS server name (lower case, no port); the Host header stays in <paramref name="Headers"/>.</param>
/// <param name="Body">De-chunked, still content-encoded as sent.</param>
public sealed record BackendRequest(
    string Method,
    string Host,
    string Path,
    string Query,
    List<string[]> Headers,
    byte[] Body,
    string Session,
    string ClientIp,
    int Pid,
    bool Tls);

public enum BackendAction
{
    Respond,
    Forward,
}

/// <param name="Error">Set only together with a 500 <see cref="BackendAction.Respond"/>.</param>
public sealed record BackendDecision(BackendAction Action, string ModuleId, BackendResponse? Response, string? Error, long Ms);

public sealed record BackendResponse(int Status, List<string[]> Headers, byte[] Body);
