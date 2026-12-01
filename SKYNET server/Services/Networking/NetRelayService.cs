using System.Net;
using System.Net.Sockets;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Networking;

/// <summary>Hosts the net relay listener (<c>NetRelay:Port</c>, default 27082); the relay is part of the server and always runs. A bind failure is logged, not fatal.</summary>
public sealed class NetRelayService : BackgroundService
{
    private readonly NetRelayCa _ca;
    private readonly NetRelayRecorder _recorder;
    private readonly ILogger<NetRelayService> _logger;
    private readonly IBackendRouter? _backends;

    public NetRelayService(IConfiguration configuration, NetRelayCa ca, NetRelayRecorder recorder, ILogger<NetRelayService> logger, IBackendRouter? backends = null)
    {
        _backends = backends;
        _ca = ca;
        _recorder = recorder;
        _logger = logger;
        Port = int.TryParse(configuration["NetRelay:Port"], out var port) ? port : 27082;
    }

    public int Port { get; }

    public bool Listening { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var server = new NetRelayServer(_ca, _recorder, _logger, backends: _backends);
        try
        {
            try
            {
                server.Start(new IPEndPoint(IPAddress.IPv6Any, Port));
            }
            catch (SocketException)
            {
                server.Start(new IPEndPoint(IPAddress.Any, Port));
            }
        }
        catch (SocketException ex)
        {
            _logger.LogError(ex, "Net relay failed to bind TCP port {Port}", Port);
            return;
        }

        Listening = true;
        _logger.LogInformation("Net relay listening on TCP port {Port}", Port);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }

        Listening = false;
    }
}
