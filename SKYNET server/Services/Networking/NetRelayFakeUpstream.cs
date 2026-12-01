using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>A loopback upstream: HTTP/1.1 with keep-alive (optionally TLS with its own certificate) or a raw echo.</summary>
internal sealed class NetRelayFakeUpstream : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2? _cert;
    private readonly bool _http;

    public NetRelayFakeUpstream(X509Certificate2? cert, bool serveHttp)
    {
        _cert = cert;
        _http = serveHttp;
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>HTTP requests received so far (all connections).</summary>
    public int RequestCount => Volatile.Read(ref _requests);

    private int _requests;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                Stream stream = client.GetStream();
                if (_cert != null)
                {
                    var ssl = new SslStream(stream);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _cert, ApplicationProtocols = [SslApplicationProtocol.Http11] });
                    stream = ssl;
                }

                if (_http)
                {
                    await ServeHttpAsync(stream);
                }
                else
                {
                    var buffer = new byte[4096];
                    int n;
                    while ((n = await stream.ReadAsync(buffer)) > 0)
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, n));
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task ServeHttpAsync(Stream stream)
    {
        while (true)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0)
                {
                    return;
                }

                head.Append((char)one[0]);
            }

            var lines = head.ToString().Split("\r\n");
            var request = lines[0].Split(' ');
            Interlocked.Increment(ref _requests);
            var length = 0;
            var expectContinue = lines.Any(l => l.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase) && l.Contains("100-continue", StringComparison.OrdinalIgnoreCase));
            foreach (var l in lines.Skip(1))
            {
                if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    length = int.Parse(l[15..].Trim());
                }
            }

            if (expectContinue && length > 0)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
            }

            var body = new byte[length];
            var got = 0;
            while (got < length)
            {
                var n = await stream.ReadAsync(body.AsMemory(got));
                if (n == 0)
                {
                    return;
                }

                got += n;
            }

            var path = request[1];
            if (path == "/ws")
            {
                // The first frame follows the 101 head in the same write; afterwards every byte is echoed.
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\nWS1"));
                var echo = new byte[4096];
                int received;
                while ((received = await stream.ReadAsync(echo)) > 0)
                {
                    await stream.WriteAsync(echo.AsMemory(0, received));
                }

                return;
            }

            if (path == "/huge")
            {
                var huge = new byte[NetRelayBackendConnection.BodyCap + 1000];
                Array.Fill(huge, (byte)'h');
                await Send(stream, "200 OK", string.Empty, huge);
            }
            else if (path.StartsWith("/hello", StringComparison.Ordinal))
            {
                await Send(stream, "200 OK", "X-Test: one\r\n", Encoding.ASCII.GetBytes("hello"));
            }
            else if (path == "/chunked")
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n4\r\ndefg\r\n0\r\n\r\n"));
            }
            else if (path == "/gzip")
            {
                using var ms = new MemoryStream();
                using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
                {
                    gz.Write(Encoding.UTF8.GetBytes("gzip text"));
                }

                await Send(stream, "200 OK", "Content-Encoding: gzip\r\n", ms.ToArray());
            }
            else if (path == "/login")
            {
                await Send(stream, "200 OK", "Content-Type: application/json\r\n", body);
            }
            else if (path == "/big")
            {
                var big = new byte[200_000];
                Array.Fill(big, (byte)'x');
                await Send(stream, "200 OK", string.Empty, big);
            }
            else if (path == "/bin")
            {
                await Send(stream, "200 OK", "Content-Type: application/octet-stream\r\n", Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
            }
            else if (path == "/untilclose")
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nuntil-close"));
                return;
            }
            else
            {
                await Send(stream, "404 Not Found", string.Empty, []);
            }
        }
    }

    private static async Task Send(Stream stream, string status, string extraHeaders, byte[] body)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + extraHeaders + "Content-Length: " + body.Length + "\r\n\r\n"));
        await stream.WriteAsync(body);
    }

    public void Dispose()
    {
        _listener.Stop();
        _cert?.Dispose();
    }
}
