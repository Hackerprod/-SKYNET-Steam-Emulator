using System.Net.Security;
using System.Text;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// A hand-written WebSocket client over a TLS connection through the relay, for <c>--verify-backends</c>: it sends exactly the bytes a test asks for (masked or not, any fragmentation,
/// reserved bits, non-minimal lengths) and reports the frames it receives with their raw bytes, which no framework client can do.
/// </summary>
internal sealed class WsTestClient : IAsyncDisposable
{
    public const string SampleKey = "dGhlIHNhbXBsZSBub25jZQ==";
    public static readonly byte[] SampleMask = [0x37, 0xfa, 0x21, 0x3d];

    internal sealed record Rx(bool Fin, int Op, byte[] Payload, bool Masked, byte[] Raw)
    {
        public string Text => Encoding.UTF8.GetString(Payload);

        /// <summary>The code of a Close frame, 1005 when it carries none.</summary>
        public int Code => Payload.Length >= 2 ? (Payload[0] << 8) | Payload[1] : 1005;
    }

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    private readonly SslStream _ssl;
    private readonly List<byte> _pending = [];

    private WsTestClient(SslStream ssl)
    {
        _ssl = ssl;
    }

    /// <summary>The response head of the upgrade request (up to the blank line).</summary>
    public string Head { get; private set; } = string.Empty;

    public static async Task<WsTestClient> OpenAsync(int relayPort, int upstreamPort, string host, NetRelayCa ca)
    {
        return new WsTestClient(await BackendSelfCheck.OpenRawAsync(relayPort, upstreamPort, host, ca));
    }

    /// <summary>Opens, sends the upgrade request (plus <paramref name="after"/> in the same write) and reads the response head.</summary>
    public static async Task<WsTestClient> ConnectAsync(
        int relayPort, int upstreamPort, string host, NetRelayCa ca, string path, string key = SampleKey, string connection = "Upgrade", string upgrade = "websocket", string version = "13", byte[]? after = null)
    {
        var client = await OpenAsync(relayPort, upstreamPort, host, ca);
        var request = Encoding.ASCII.GetBytes(
            "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUpgrade: " + upgrade + "\r\nConnection: " + connection + "\r\nSec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: " + version + "\r\nOrigin: wss://" + host + "\r\n\r\n");
        await client.SendAsync(after == null ? request : [.. request, .. after]);
        await client.ReadHeadAsync();
        return client;
    }

    public async Task SendAsync(byte[] bytes)
    {
        await _ssl.WriteAsync(bytes);
        await _ssl.FlushAsync();
    }

    public Task SendFrameAsync(int op, byte[] payload, bool fin = true) => SendAsync(Frame(op, payload, fin));

    public Task SendTextAsync(string text) => SendFrameAsync(1, Encoding.UTF8.GetBytes(text));

    public Task SendCloseAsync(int? code, string reason = "") => SendFrameAsync(8, CloseBody(code, reason));

    public static byte[] CloseBody(int? code, string reason)
    {
        return code == null ? [] : [(byte)(code.Value >> 8), (byte)code.Value, .. Encoding.UTF8.GetBytes(reason)];
    }

    /// <summary>One client frame. <paramref name="lengthForm"/>: 0 shortest, 1 forced 16-bit, 2 forced 64-bit.</summary>
    public static byte[] Frame(int op, byte[] payload, bool fin = true, bool masked = true, int rsv = 0, int lengthForm = 0)
    {
        var bytes = new List<byte> { (byte)((fin ? 0x80 : 0) | (rsv << 4) | op) };
        var maskBit = masked ? 0x80 : 0;
        if (lengthForm == 0 && payload.Length < 126)
        {
            bytes.Add((byte)(maskBit | payload.Length));
        }
        else if (lengthForm <= 1 && payload.Length < 65536)
        {
            bytes.Add((byte)(maskBit | 126));
            bytes.Add((byte)(payload.Length >> 8));
            bytes.Add((byte)payload.Length);
        }
        else
        {
            bytes.Add((byte)(maskBit | 127));
            for (var shift = 56; shift >= 0; shift -= 8)
            {
                bytes.Add((byte)((long)payload.Length >> shift));
            }
        }

        if (masked)
        {
            bytes.AddRange(SampleMask);
            for (var i = 0; i < payload.Length; i++)
            {
                bytes.Add((byte)(payload[i] ^ SampleMask[i & 3]));
            }
        }
        else
        {
            bytes.AddRange(payload);
        }

        return bytes.ToArray();
    }

    /// <summary>A masked frame header that declares <paramref name="declared"/> payload bytes and carries none.</summary>
    public static byte[] HeaderOnly(int op, long declared)
    {
        var bytes = new List<byte> { (byte)(0x80 | op), 0xFF };
        for (var shift = 56; shift >= 0; shift -= 8)
        {
            bytes.Add((byte)(declared >> shift));
        }

        bytes.AddRange(SampleMask);
        return bytes.ToArray();
    }

    private async Task<bool> FillAsync(int count)
    {
        var buffer = new byte[16384];
        while (_pending.Count < count)
        {
            int n;
            using var timeout = new CancellationTokenSource(ReadTimeout);
            try
            {
                n = await _ssl.ReadAsync(buffer, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("no data from the relay within " + ReadTimeout.TotalSeconds + " s");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return false;
            }

            if (n == 0)
            {
                return false;
            }

            _pending.AddRange(buffer.AsSpan(0, n));
        }

        return true;
    }

    private byte[] Take(int count)
    {
        var bytes = _pending.GetRange(0, count).ToArray();
        _pending.RemoveRange(0, count);
        return bytes;
    }

    private async Task ReadHeadAsync()
    {
        var sb = new StringBuilder();
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (!await FillAsync(1))
            {
                break;
            }

            sb.Append((char)Take(1)[0]);
        }

        Head = sb.ToString();
    }

    /// <summary>Reads until <paramref name="done"/> accepts the text received so far (HTTP answers); stops at the end of the stream.</summary>
    public async Task<string> ReadTextUntilAsync(Func<string, bool> done)
    {
        var sb = new StringBuilder(Encoding.Latin1.GetString(_pending.ToArray()));
        _pending.Clear();
        while (!done(sb.ToString()))
        {
            if (!await FillAsync(1))
            {
                break;
            }

            sb.Append(Encoding.Latin1.GetString(Take(_pending.Count)));
        }

        return sb.ToString();
    }

    /// <summary>The next server frame; null when the connection ended.</summary>
    public async Task<Rx?> ReadFrameAsync()
    {
        if (!await FillAsync(2))
        {
            return null;
        }

        var raw = new List<byte>(Take(2));
        var length = (long)(raw[1] & 0x7F);
        var extra = length == 126 ? 2 : length == 127 ? 8 : 0;
        if (extra > 0)
        {
            if (!await FillAsync(extra))
            {
                return null;
            }

            var ext = Take(extra);
            raw.AddRange(ext);
            length = 0;
            foreach (var b in ext)
            {
                length = (length << 8) | b;
            }
        }

        var masked = (raw[1] & 0x80) != 0;
        if (!await FillAsync((int)length))
        {
            return null;
        }

        var payload = Take((int)length);
        raw.AddRange(payload);
        return new Rx((raw[0] & 0x80) != 0, raw[0] & 0x0F, payload, masked, raw.ToArray());
    }

    /// <summary>True when the stream ends (without data) before the timeout; a frame in between is skipped.</summary>
    public async Task<bool> ReadEofAsync()
    {
        while (true)
        {
            if (await ReadFrameAsync() == null)
            {
                return true;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _ssl.DisposeAsync();
    }
}
