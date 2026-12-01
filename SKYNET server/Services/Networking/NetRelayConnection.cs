using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// One relayed connection: preamble, optional TLS termination with a per-host certificate, a new connection to the real destination
/// (TLS again when the client used TLS; upstream certificates are not validated) and two byte-transparent pumps that feed the HTTP readers.
/// </summary>
internal sealed class NetRelayConnection
{
    private readonly NetRelayCa _ca;
    private readonly NetRelayRecorder _recorder;
    private readonly ILogger _logger;
    private readonly bool _allowPrivateUpstream;

    public NetRelayConnection(NetRelayCa ca, NetRelayRecorder recorder, ILogger logger, bool allowPrivateUpstream)
    {
        _ca = ca;
        _recorder = recorder;
        _logger = logger;
        _allowPrivateUpstream = allowPrivateUpstream;
    }

    public async Task RunAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                await HandleAsync(client, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Net relay connection ended with an error");
            }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var net = client.GetStream();

        NetRelayPreamble? pre;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            pre = await NetRelayPreamble.ReadAsync(net, cts.Token);
        }

        if (pre == null)
        {
            _recorder.Meta(_recorder.BeginFlow(null), "no-preamble", "client " + remote);
            _logger.LogInformation("Net relay: flow from {Client} rejected: no preamble", remote);
            return;
        }

        var flow = _recorder.BeginFlow(pre.Session);
        var extra = new Dictionary<string, object?> { ["client"] = remote, ["pid"] = pre.Pid, ["dest"] = (pre.Ip?.ToString() ?? "-") + ":" + pre.Port, ["host"] = pre.Host };

        IPAddress[] addresses;
        try
        {
            addresses = pre.Ip != null ? [pre.Ip] : await Dns.GetHostAddressesAsync(pre.Host!, ct);
        }
        catch (Exception ex)
        {
            Note(flow, "upstream-connect-failed", "resolve: " + ex.Message, extra);
            return;
        }

        if (!_allowPrivateUpstream && (addresses.Length == 0 || addresses.Any(a => !NetRelayAddress.IsPublic(a))))
        {
            Note(flow, "private-upstream-refused", string.Join(",", addresses.Select(a => a.ToString())), extra);
            return;
        }

        // Sniff the first bytes: 0x16 0x03 is a TLS record. A server-speaks-first protocol sends nothing, so after one second the flow is plain.
        var first = new byte[16];
        var firstRead = net.ReadAsync(first, 0, first.Length, ct);
        var tls = false;
        if (await Task.WhenAny(firstRead, Task.Delay(1000, ct)) == firstRead)
        {
            var n = await firstRead;
            if (n == 0)
            {
                Note(flow, "close", "client closed before sending data", extra);
                return;
            }

            tls = first[0] == 0x16 && (n < 2 || first[1] == 0x03);
        }

        Stream clientStream = new NetRelayPrefixedStream(net, first, firstRead);
        SslStream? clientSsl = null;
        string? sni = null;
        var alpn = string.Empty;
        if (tls)
        {
            clientSsl = new SslStream(clientStream, false);
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, name) =>
                {
                    sni = name;
                    return _ca.GetLeaf(CertName(name, pre));
                },
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                EnabledSslProtocols = SslProtocols.None,
                ClientCertificateRequired = false,
            };
            try
            {
                using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hs.CancelAfter(TimeSpan.FromSeconds(15));
                await clientSsl.AuthenticateAsServerAsync(options, hs.Token);
            }
            catch (Exception ex)
            {
                Note(flow, "tls-handshake-failed", ex.Message, new Dictionary<string, object?>(extra) { ["side"] = "client", ["sni"] = sni });
                clientSsl.Dispose();
                return;
            }

            clientStream = clientSsl;
            alpn = clientSsl.NegotiatedApplicationProtocol == default ? string.Empty : clientSsl.NegotiatedApplicationProtocol.ToString();
        }

        TcpClient? upstream = null;
        SslStream? upstreamSsl = null;
        try
        {
            try
            {
                upstream = await ConnectAsync(addresses, pre.Port, ct);
            }
            catch (Exception ex)
            {
                Note(flow, "upstream-connect-failed", ex.Message, extra);
                return;
            }

            Stream upstreamStream = upstream.GetStream();
            string? upstreamTls = null;
            if (tls)
            {
                upstreamSsl = new SslStream(upstreamStream, false, (_, _, _, _) => true);
                var target = sni != null && IsName(sni) ? sni : pre.Host ?? pre.Ip!.ToString();
                try
                {
                    using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    hs.CancelAfter(TimeSpan.FromSeconds(15));
                    await upstreamSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = target,
                        ApplicationProtocols = alpn == "http/1.1" ? [SslApplicationProtocol.Http11] : null,
                        EnabledSslProtocols = SslProtocols.None,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    }, hs.Token);
                }
                catch (Exception ex)
                {
                    Note(flow, "tls-handshake-failed", ex.Message, new Dictionary<string, object?>(extra) { ["side"] = "upstream", ["sni"] = sni, ["negotiatedAlpn"] = alpn });
                    return;
                }

                upstreamStream = upstreamSsl;
                upstreamTls = upstreamSsl.SslProtocol + " " + upstreamSsl.NegotiatedCipherSuite;
            }

            extra["sni"] = sni;
            extra["tls"] = tls;
            extra["alpn"] = alpn;
            extra["upstreamTls"] = upstreamTls;
            _recorder.Write(flow, "open", extra);

            var requests = new NetRelayHttp(_recorder, flow, true);
            var responses = new NetRelayHttp(_recorder, flow, false);
            var c2s = PumpAsync(clientStream, upstreamStream, requests, ct);
            var s2c = PumpAsync(upstreamStream, clientStream, responses, ct);

            if (await Task.WhenAny(c2s, s2c) == c2s)
            {
                // The client finished sending: let the response complete, then close.
                try
                {
                    upstream.Client.Shutdown(SocketShutdown.Send);
                }
                catch (Exception)
                {
                }

                await Task.WhenAny(s2c, Task.Delay(2000, ct));
            }

            upstreamSsl?.Dispose();
            upstream.Dispose();
            clientSsl?.Dispose();
            client.Dispose();
            var up = await c2s;
            var down = await s2c;
            requests.Finish();
            responses.Finish();
            _recorder.Write(flow, "close", new Dictionary<string, object?> { ["c2sBytes"] = up, ["s2cBytes"] = down });
        }
        finally
        {
            upstreamSsl?.Dispose();
            upstream?.Dispose();
            clientSsl?.Dispose();
        }
    }

    private void Note(NetRelayFlow flow, string note, string? detail, Dictionary<string, object?> extra)
    {
        _recorder.Meta(flow, note, detail, extra);
        _logger.LogInformation("Net relay flow {Flow}: {Note} {Detail}", flow.Id, note, detail);
    }

    private static async Task<long> PumpAsync(Stream source, Stream destination, NetRelayHttp tap, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            while (true)
            {
                var n = await source.ReadAsync(buffer, ct);
                if (n == 0)
                {
                    break;
                }

                // Recorded before it is forwarded: the record exists when the other side sees the bytes.
                tap.Feed(buffer.AsSpan(0, n));
                await destination.WriteAsync(buffer.AsMemory(0, n), ct);
                total += n;
            }
        }
        catch (Exception)
        {
        }

        return total;
    }

    private static async Task<TcpClient> ConnectAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                await tcp.ConnectAsync(address, port, cts.Token);
                return tcp;
            }
            catch (Exception ex)
            {
                tcp.Dispose();
                last = ex;
            }
        }

        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static bool IsName(string value) => CaptureStore.IsName(value, 255) || IPAddress.TryParse(value, out _);

    /// <summary>Name for the leaf certificate: the client's SNI when it is a plain name, else the preamble host, else the destination IP.</summary>
    private static string CertName(string? sni, NetRelayPreamble pre)
    {
        if (sni != null && IsName(sni))
        {
            return sni;
        }

        return pre.Host ?? pre.Ip!.ToString();
    }
}
