using System.Net.Sockets;

namespace SKYNET_server.Services.Networking;

/// <summary>The byte-transparent part of a relayed flow: two pumps that copy both directions and feed the passive HTTP readers that record them.</summary>
internal static class NetRelayPumps
{
    /// <summary>Runs both directions until one side ends, closes everything, records the <c>close</c> line. <paramref name="owned"/> are disposed when the flow ends.</summary>
    public static async Task RunAsync(
        Stream clientStream,
        Stream upstreamStream,
        TcpClient upstream,
        IDisposable[] owned,
        NetRelayHttp requests,
        NetRelayHttp responses,
        NetRelayFlow flow,
        NetRelayRecorder recorder,
        CancellationToken ct)
    {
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

        foreach (var item in owned)
        {
            item.Dispose();
        }

        var up = await c2s;
        var down = await s2c;
        requests.Finish();
        responses.Finish();
        recorder.Write(flow, "close", new Dictionary<string, object?> { ["c2sBytes"] = up, ["s2cBytes"] = down });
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
}
