namespace SKYNET_server.Services.Networking;

/// <summary>Limits of the WebSocket sessions the relay serves for backend modules. The defaults are the production values; a test constructs a smaller set.</summary>
public sealed record WebSocketLimits
{
    /// <summary>Largest frame payload and largest reassembled message; the same cap as an HTTP body of the module path.</summary>
    public int MaxMessage { get; init; } = NetRelayBackendConnection.BodyCap;

    public int MaxFragments { get; init; } = 4096;

    public int MaxConnectionsPerModule { get; init; } = 256;

    /// <summary>A connection that sent no frame for this long is closed with 1001.</summary>
    public TimeSpan DefaultIdle { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>One frame write that takes longer ends the connection.</summary>
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long the relay waits for the peer's Close frame after it sent its own.</summary>
    public TimeSpan CloseWait { get; init; } = TimeSpan.FromSeconds(2);

    public int MaxSendsPerInvocation { get; init; } = 1000;
}
