using System.Net;
using System.Net.Sockets;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Networking;

/// <summary>The relay core without ASP.NET types: a TCP listener that hands every accepted socket to a <see cref="NetRelayConnection"/>.</summary>
public sealed class NetRelayServer : IDisposable
{
    private readonly NetRelayConnection _connection;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;

    /// <param name="allowPrivateUpstream">Test seam: lets a check relay to loopback. Production never sets it.</param>
    public NetRelayServer(NetRelayCa ca, NetRelayRecorder recorder, ILogger logger, bool allowPrivateUpstream = false, IBackendRouter? backends = null)
    {
        _connection = new NetRelayConnection(ca, recorder, logger, allowPrivateUpstream, backends);
    }

    public int Port => ((IPEndPoint?)_listener?.LocalEndpoint)?.Port ?? 0;

    /// <summary>Listens on the endpoint. With an IPv6 "any" endpoint the socket is dual-mode.</summary>
    public void Start(IPEndPoint endpoint)
    {
        var listener = new TcpListener(endpoint);
        if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
        {
            listener.Server.DualMode = true;
        }

        listener.Start(256);
        _listener = listener;
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (!_stop.IsCancellationRequested)
            {
                // A failed accept (a connection reset before it was taken, a transient resource limit) must not end the listener.
                await Task.Delay(50);
                continue;
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => _connection.RunAsync(client, _stop.Token));
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Stop();
        _stop.Dispose();
    }
}
