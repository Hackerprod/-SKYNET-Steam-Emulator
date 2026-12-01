namespace SKYNET_server.Services.Backends;

/// <summary>One WebSocket event of a module (<c>open</c>, <c>message</c> or <c>close</c>) and what the module did during it. Exists only while the module lock is held.</summary>
internal sealed class BackendWsExchange
{
    public BackendWsExchange(string kind, int connId)
    {
        Kind = kind;
        ConnId = connId;
    }

    public string Kind { get; }

    public int ConnId { get; }

    public bool Binary { get; init; }

    public string? Text { get; init; }

    public byte[]? Bytes { get; init; }

    public int Code { get; init; }

    public string Reason { get; init; } = string.Empty;

    public bool Clean { get; init; }

    /// <summary>Most frames one invocation may queue.</summary>
    public int MaxSends { get; init; }

    /// <summary>Set by <c>beWsAccept</c> and cleared by a later <c>beRespond</c> or <c>beFallthrough</c>: the last decision wins.</summary>
    public bool Accepted { get; set; }

    public List<BackendWsOutput> Sends { get; } = [];

    public int? CloseCode { get; set; }

    public string CloseReason { get; set; } = string.Empty;

    public BackendWsStep ToStep(string? error) => new(Sends.ToArray(), CloseCode, CloseCode == null ? null : CloseReason, error);
}
