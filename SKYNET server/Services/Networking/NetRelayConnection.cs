using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// One relayed connection: preamble, optional TLS termination with a per-host certificate, a new connection to the real destination
/// (TLS again when the client used TLS; upstream certificates are not validated) and two byte-transparent pumps that feed the HTTP readers.
/// A TLS connection whose SNI is claimed by a backend module is handed to <see cref="NetRelayBackendConnection"/> before any upstream connection is made.
/// </summary>
internal sealed class NetRelayConnection
{
    private readonly NetRelayCa _ca;
    private readonly NetRelayRecorder _recorder;
    private readonly ILogger _logger;
    private readonly bool _allowPrivateUpstream;
    private readonly IBackendRouter? _backends;

    /// <summary>How long a flow that started with 0x16 may take to deliver the 5-byte TLS record header before it is closed.</summary>
    internal static TimeSpan SniffTimeout = TimeSpan.FromSeconds(5);

    public NetRelayConnection(NetRelayCa ca, NetRelayRecorder recorder, ILogger logger, bool allowPrivateUpstream, IBackendRouter? backends = null)
    {
        _ca = ca;
        _recorder = recorder;
        _logger = logger;
        _allowPrivateUpstream = allowPrivateUpstream;
        _backends = backends;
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

        // Sniff the first bytes: a TLS record starts 0x16 0x03. A server-speaks-first protocol sends nothing, so after one second the flow is plain.
        // A first byte of 0x16 alone cannot decide (a ClientHello can arrive split across segments): wait for the 5-byte record header, bounded by SniffTimeout.
        var first = new byte[16];
        var firstRead = net.ReadAsync(first, 0, first.Length, ct);
        var tls = false;
        var got = 0;
        if (await Task.WhenAny(firstRead, Task.Delay(1000, ct)) == firstRead)
        {
            got = await firstRead;
            if (got == 0)
            {
                Note(flow, "close", "client closed before sending data", extra);
                return;
            }

            if (first[0] == 0x16)
            {
                using var sniffCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sniffCts.CancelAfter(SniffTimeout);
                try
                {
                    while (got < 5)
                    {
                        var more = await net.ReadAsync(first.AsMemory(got), sniffCts.Token);
                        if (more == 0)
                        {
                            break;
                        }

                        got += more;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Note(flow, "sniff-timeout", "incomplete TLS record header after " + got + " byte(s)", extra);
                    return;
                }

                tls = first[0] == 0x16 && (got < 2 || first[1] == 0x03);
            }
        }

        firstRead = got > 0 ? Task.FromResult(got) : firstRead;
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

        // A claimed server name is answered by a module: no upstream connection is made until a request has to be forwarded.
        // A client that sends no SNI (Mono's TLS does not) is claimed by the host the hook's preamble names, the same name its certificate was made for.
        var claimName = string.IsNullOrEmpty(sni) ? pre.Host : sni;
        if (clientSsl != null && claimName != null && _backends != null && IsName(claimName) && !IPAddress.TryParse(claimName, out _) && _backends.Claims(claimName))
        {
            var claimed = claimName;
            extra["sni"] = claimed;
            extra["tls"] = true;
            extra["alpn"] = alpn;
            extra["backend"] = true;
            _recorder.Write(flow, "open", extra);
            var who = new NetRelayBackendClient(UnmapIp(client.Client.RemoteEndPoint), pre.Pid, claimed);
            var http11Only = alpn == "http/1.1";
            try
            {
                await new NetRelayBackendConnection(_recorder, _backends, _logger).RunAsync(
                    clientStream, client, flow, who, token => NetRelayUpstream.OpenAsync(addresses, pre.Port, true, claimed, http11Only, NetRelayBackendConnection.UpstreamTimeout, token), ct);
            }
            finally
            {
                clientSsl.Dispose();
            }

            return;
        }

        TcpClient? upstream = null;
        SslStream? upstreamSsl = null;
        try
        {
            try
            {
                upstream = await NetRelayUpstream.ConnectAsync(addresses, pre.Port, ct);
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
                var target = sni != null && IsName(sni) ? sni : pre.Host ?? pre.Ip!.ToString();
                try
                {
                    upstreamSsl = await NetRelayUpstream.AuthenticateAsync(upstreamStream, target, alpn == "http/1.1", ct);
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
            IDisposable[] owned = [.. new IDisposable?[] { upstreamSsl, upstream, clientSsl, client }.OfType<IDisposable>()];
            await NetRelayPumps.RunAsync(clientStream, upstreamStream, upstream, owned, requests, responses, flow, _recorder, ct);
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

    /// <summary>The client address as text, with an IPv4-mapped IPv6 address shown as IPv4.</summary>
    private static string UnmapIp(EndPoint? endpoint)
    {
        var address = (endpoint as IPEndPoint)?.Address;
        return address == null ? "?" : address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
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
