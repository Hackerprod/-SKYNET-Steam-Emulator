using System.Buffers.Binary;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// Reads RFC 6455 frames sent by a client: masking is required, reserved bits and opcodes, control frame rules and minimal length encodings are enforced,
/// and the declared length is checked against the cap before the payload is allocated. Bytes that were read ahead of the first frame (behind the upgrade request) come first.
/// A read is never cancelled: the owner races <see cref="ReadAsync"/> against its timers and keeps awaiting the same task.
/// </summary>
internal sealed class WebSocketFrameReader
{
    private readonly Stream _stream;
    private readonly int _maxPayload;
    private readonly byte[] _prefix;
    private int _prefixPos;

    public WebSocketFrameReader(Stream stream, byte[] prefix, int maxPayload)
    {
        _stream = stream;
        _prefix = prefix;
        _maxPayload = maxPayload;
    }

    /// <summary>Bytes taken from the stream (the prefix is not counted).</summary>
    public long BytesRead { get; private set; }

    /// <summary>The next frame; null when the stream ended between frames. Throws <see cref="WebSocketProtocolException"/> for a violation and <see cref="EndOfStreamException"/> when the stream ended inside a frame.</summary>
    public async Task<WebSocketFrame?> ReadAsync()
    {
        var head = new byte[2];
        if (!await FillAsync(head, true))
        {
            return null;
        }

        var fin = (head[0] & 0x80) != 0;
        var opcode = head[0] & 0x0F;
        if ((head[0] & 0x70) != 0)
        {
            throw new WebSocketProtocolException(1002, "reserved bits set");
        }

        if (opcode is (> 2 and < 8) or > 10)
        {
            throw new WebSocketProtocolException(1002, "unknown opcode " + opcode);
        }

        if ((head[1] & 0x80) == 0)
        {
            throw new WebSocketProtocolException(1002, "client frame not masked");
        }

        long length = head[1] & 0x7F;
        if (length == 126)
        {
            var extended = new byte[2];
            await FillAsync(extended, false);
            length = BinaryPrimitives.ReadUInt16BigEndian(extended);
            if (length < 126)
            {
                throw new WebSocketProtocolException(1002, "length not minimal");
            }
        }
        else if (length == 127)
        {
            var extended = new byte[8];
            await FillAsync(extended, false);
            var wide = BinaryPrimitives.ReadUInt64BigEndian(extended);
            if (wide > long.MaxValue)
            {
                throw new WebSocketProtocolException(1002, "length has the high bit set");
            }

            length = (long)wide;
            if (length < 65536)
            {
                throw new WebSocketProtocolException(1002, "length not minimal");
            }
        }

        if (WebSocketOpcode.IsControl(opcode) && (!fin || length > 125))
        {
            throw new WebSocketProtocolException(1002, "invalid control frame");
        }

        if (length > _maxPayload)
        {
            throw new WebSocketProtocolException(1009, "frame too large");
        }

        var mask = new byte[4];
        await FillAsync(mask, false);
        var payload = new byte[length];
        await FillAsync(payload, false);
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] ^= mask[i & 3];
        }

        return new WebSocketFrame(fin, opcode, payload, mask);
    }

    /// <summary>Fills the buffer; false only when the stream ended before the first byte and <paramref name="eofAllowed"/> is set.</summary>
    private async Task<bool> FillAsync(byte[] buffer, bool eofAllowed)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            int n;
            if (_prefixPos < _prefix.Length)
            {
                n = Math.Min(buffer.Length - filled, _prefix.Length - _prefixPos);
                Buffer.BlockCopy(_prefix, _prefixPos, buffer, filled, n);
                _prefixPos += n;
            }
            else
            {
                n = await _stream.ReadAsync(buffer.AsMemory(filled));
                BytesRead += n;
                if (n == 0)
                {
                    if (filled == 0 && eofAllowed)
                    {
                        return false;
                    }

                    throw new EndOfStreamException("the connection ended inside a frame");
                }
            }

            filled += n;
        }

        return true;
    }
}
