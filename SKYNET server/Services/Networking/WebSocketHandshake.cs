using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>The server side of the RFC 6455 opening handshake. Origin is not checked (the clients are not browsers); no subprotocol or extension is ever negotiated.</summary>
internal static class WebSocketHandshake
{
    private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    /// <summary>True for a GET with HTTP/1.1, an <c>Upgrade</c> token websocket, a <c>Connection</c> token upgrade, version 13 and a key that decodes to 16 bytes.</summary>
    public static bool TryValidate(WireMessage request, out string key)
    {
        key = string.Empty;
        if (request.A != "GET" || request.C != "HTTP/1.1" || !HasToken(request.Headers, "Upgrade", "websocket") || !HasToken(request.Headers, "Connection", "upgrade"))
        {
            return false;
        }

        var version = NetRelayHttp.GetHeader(request.Headers, "Sec-WebSocket-Version")?.Trim();
        var candidate = NetRelayHttp.GetHeader(request.Headers, "Sec-WebSocket-Key")?.Trim();
        Span<byte> decoded = stackalloc byte[16];
        if (version != "13" || candidate is not { Length: 24 } || !Convert.TryFromBase64String(candidate, decoded, out var written) || written != 16)
        {
            return false;
        }

        key = candidate;
        return true;
    }

    public static string AcceptKey(string key) => Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptGuid)));

    /// <summary>The 101 answer with the headers a real server of this kind sends: date, connection, upgrade, accept.</summary>
    public static (byte[] Head, List<string[]> Headers) BuildResponse(string key)
    {
        List<string[]> headers =
        [
            ["Date", DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)],
            ["Connection", "upgrade"],
            ["Upgrade", "websocket"],
            ["Sec-WebSocket-Accept", AcceptKey(key)],
        ];
        var text = new StringBuilder("HTTP/1.1 101 Switching Protocols\r\n");
        foreach (var header in headers)
        {
            text.Append(header[0]).Append(": ").Append(header[1]).Append("\r\n");
        }

        text.Append("\r\n");
        return (Encoding.ASCII.GetBytes(text.ToString()), headers);
    }

    private static bool HasToken(List<string[]> headers, string name, string token)
    {
        return headers.Where(h => h[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            .SelectMany(h => h[1].Split(','))
            .Any(t => t.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));
    }
}
