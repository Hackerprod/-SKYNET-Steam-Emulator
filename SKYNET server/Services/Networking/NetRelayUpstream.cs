using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SKYNET_server.Services.Networking;

/// <summary>The relay's connection to the real destination: a TCP connection, TLS on top when the client used TLS (upstream certificates are not validated).</summary>
internal sealed class NetRelayUpstream : IDisposable
{
    private NetRelayUpstream(TcpClient tcp, Stream stream, SslStream? ssl)
    {
        Tcp = tcp;
        Stream = stream;
        Ssl = ssl;
    }

    public TcpClient Tcp { get; }

    public Stream Stream { get; }

    public SslStream? Ssl { get; }

    /// <summary>Negotiated TLS protocol and cipher, null for a plain connection.</summary>
    public string? TlsInfo => Ssl == null ? null : Ssl.SslProtocol + " " + Ssl.NegotiatedCipherSuite;

    /// <summary>Connects and, when <paramref name="tls"/>, handshakes; <paramref name="timeout"/> bounds the connect (per address) and the handshake.</summary>
    public static async Task<NetRelayUpstream> OpenAsync(IPAddress[] addresses, int port, bool tls, string targetHost, bool http11Only, TimeSpan timeout, CancellationToken ct)
    {
        var tcp = await ConnectAsync(addresses, port, ct, timeout);
        try
        {
            Stream stream = tcp.GetStream();
            SslStream? ssl = null;
            if (tls)
            {
                ssl = await AuthenticateAsync(stream, targetHost, http11Only, ct, timeout);
                stream = ssl;
            }

            return new NetRelayUpstream(tcp, stream, ssl);
        }
        catch (Exception)
        {
            tcp.Dispose();
            throw;
        }
    }

    public static async Task<TcpClient> ConnectAsync(IPAddress[] addresses, int port, CancellationToken ct, TimeSpan? timeout = null)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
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

    /// <summary>Client-side TLS handshake with the upstream. The stream is disposed with the returned <see cref="SslStream"/> when the handshake fails.</summary>
    public static async Task<SslStream> AuthenticateAsync(Stream stream, string targetHost, bool http11Only, CancellationToken ct, TimeSpan? timeout = null)
    {
        var ssl = new SslStream(stream, false, (_, _, _, _) => true);
        using var hs = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hs.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            ApplicationProtocols = http11Only ? [SslApplicationProtocol.Http11] : null,
            EnabledSslProtocols = SslProtocols.None,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        }, hs.Token);
        return ssl;
    }

    public void Dispose()
    {
        Ssl?.Dispose();
        Tcp.Dispose();
    }
}
