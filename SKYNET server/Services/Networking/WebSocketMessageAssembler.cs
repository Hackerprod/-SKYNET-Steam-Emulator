using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>A complete data message: one frame or the fragments joined. <see cref="Text"/> is set for a text message after the strict UTF-8 check.</summary>
internal sealed record WebSocketMessage(bool Binary, byte[] Payload, string? Text, IReadOnlyList<WebSocketFrameInfo> Frames);

/// <summary>
/// Joins data frames into messages: a continuation needs a started message, a new data frame must not interrupt one, the joined size and fragment count are capped,
/// and a text message must be valid UTF-8 as a whole (a character may be split across fragments).
/// </summary>
internal sealed class WebSocketMessageAssembler
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly WebSocketLimits _limits;
    private readonly List<WebSocketFrame> _parts = [];
    private readonly List<WebSocketFrameInfo> _infos = [];
    private long _size;
    private bool _binary;

    public WebSocketMessageAssembler(WebSocketLimits limits)
    {
        _limits = limits;
    }

    /// <summary>Takes a data or continuation frame; returns the message when this frame completed it.</summary>
    public WebSocketMessage? Add(WebSocketFrame frame)
    {
        if (frame.Opcode == WebSocketOpcode.Continuation)
        {
            if (_infos.Count == 0)
            {
                throw new WebSocketProtocolException(1002, "continuation without a started message");
            }
        }
        else
        {
            if (_infos.Count > 0)
            {
                throw new WebSocketProtocolException(1002, "new data frame inside a fragmented message");
            }

            _binary = frame.Opcode == WebSocketOpcode.Binary;
        }

        _size += frame.Payload.Length;
        if (_size > _limits.MaxMessage || _infos.Count + 1 > _limits.MaxFragments)
        {
            throw new WebSocketProtocolException(1009, "message too large");
        }

        _parts.Add(frame);
        _infos.Add(new WebSocketFrameInfo(frame.Fin, frame.Opcode, frame.Payload.Length, frame.Mask));
        if (!frame.Fin)
        {
            return null;
        }

        byte[] payload;
        if (_parts.Count == 1)
        {
            payload = _parts[0].Payload;
        }
        else
        {
            payload = new byte[_size];
            var offset = 0;
            foreach (var part in _parts)
            {
                part.Payload.CopyTo(payload, offset);
                offset += part.Payload.Length;
            }
        }

        var binary = _binary;
        var infos = _infos.ToArray();
        _parts.Clear();
        _infos.Clear();
        _size = 0;
        if (binary)
        {
            return new WebSocketMessage(true, payload, null, infos);
        }

        try
        {
            return new WebSocketMessage(false, payload, StrictUtf8.GetString(payload), infos);
        }
        catch (DecoderFallbackException)
        {
            throw new WebSocketProtocolException(1007, "text message is not valid UTF-8");
        }
    }
}
