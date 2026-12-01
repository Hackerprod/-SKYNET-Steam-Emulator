namespace SKYNET_server.Services.Networking;

/// <summary>A peer violated RFC 6455; <see cref="Code"/> is the close code to answer with (1002, 1007 or 1009).</summary>
internal sealed class WebSocketProtocolException(int code, string reason) : Exception(code + " " + reason)
{
    public int Code { get; } = code;

    public string Reason { get; } = reason;
}
