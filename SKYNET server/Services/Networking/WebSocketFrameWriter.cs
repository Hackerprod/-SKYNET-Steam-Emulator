using System.Buffers.Binary;
using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>Encodes the frames the relay sends: final, unmasked, the shortest length encoding.</summary>
internal static class WebSocketFrameWriter
{
    public static byte[] Encode(int opcode, ReadOnlySpan<byte> payload)
    {
        var headLength = payload.Length < 126 ? 2 : payload.Length < 65536 ? 4 : 10;
        var frame = new byte[headLength + payload.Length];
        frame[0] = (byte)(0x80 | opcode);
        if (payload.Length < 126)
        {
            frame[1] = (byte)payload.Length;
        }
        else if (payload.Length < 65536)
        {
            frame[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)payload.Length);
        }
        else
        {
            frame[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2), (ulong)payload.Length);
        }

        payload.CopyTo(frame.AsSpan(headLength));
        return frame;
    }

    /// <summary>Close payload: the code (big endian) and the reason; no code gives an empty payload. The reason is cut to the 123 bytes a control frame leaves, on a character boundary.</summary>
    public static byte[] ClosePayload(int? code, string reason)
    {
        if (code == null)
        {
            return [];
        }

        var text = Encoding.UTF8.GetBytes(reason);
        var length = Math.Min(text.Length, 123);
        while (length > 0 && length < text.Length && (text[length] & 0xC0) == 0x80)
        {
            length--;
        }

        var payload = new byte[2 + length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, (ushort)code.Value);
        text.AsSpan(0, length).CopyTo(payload.AsSpan(2));
        return payload;
    }

    /// <summary>Codes that may appear on the wire (RFC 6455 7.4): 1000-1003, 1007-1014 and the registered and private ranges 3000-4999.</summary>
    public static bool IsValidCloseCode(int code) => code is >= 1000 and <= 1003 or >= 1007 and <= 1014 or >= 3000 and <= 4999;
}
