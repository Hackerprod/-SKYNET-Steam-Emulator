namespace SKYNET_server.Services.Networking;

internal static class WebSocketOpcode
{
    public const int Continuation = 0;
    public const int Text = 1;
    public const int Binary = 2;
    public const int Close = 8;
    public const int Ping = 9;
    public const int Pong = 10;

    public static bool IsControl(int opcode) => opcode >= Close;

    public static string Name(int opcode) => opcode switch
    {
        Continuation => "continuation",
        Text => "text",
        Binary => "binary",
        Close => "close",
        Ping => "ping",
        Pong => "pong",
        _ => "op" + opcode,
    };
}

/// <summary>One frame as it was read: the payload is already unmasked; <see cref="Mask"/> is the key the peer used.</summary>
internal sealed record WebSocketFrame(bool Fin, int Opcode, byte[] Payload, byte[] Mask);

/// <summary>The wire layout of one frame of a message, kept so a recorded message can be mapped back to its frames.</summary>
internal sealed record WebSocketFrameInfo(bool Fin, int Opcode, int Length, byte[] Mask);
