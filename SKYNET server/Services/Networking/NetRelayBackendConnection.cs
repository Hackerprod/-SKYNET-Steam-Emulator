using System.Net.Sockets;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Networking;

/// <summary>The client of a claimed connection as the relay knows it.</summary>
internal sealed record NetRelayBackendClient(string Ip, int Pid, string Host);

/// <summary>
/// HTTP/1.1 loop for a connection whose TLS server name is claimed by a backend module. Requests are handled one at a time (pipelined requests wait in the reader's buffer):
/// the module decides first, then the <c>req</c> record is written, then the answer is sent (emulated) or the request is replayed to the real server (forward), then the <c>res</c> record.
/// A WebSocket upgrade the module accepts is served by <see cref="NetRelayBackendWebSocket"/> after the 101. Whatever the module path cannot handle (any other upgrade, CONNECT, HTTP/2, parse problems, a request or response over <see cref="BodyCap"/>) switches the connection,
/// with the bytes already read, to the byte-transparent pumps, which record it exactly as an unclaimed connection.
/// </summary>
internal sealed class NetRelayBackendConnection
{
    /// <summary>Largest request or response the module path buffers.</summary>
    public const int BodyCap = 8 * 1024 * 1024;

    /// <summary>Connect and TLS handshake limit for the upstream of a claimed host: an unreachable server gives the client its 502 after this long.</summary>
    public static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>A module marks a response as an idle exchange (a poll that carried nothing) with this header; the relay strips it before the client sees it.</summary>
    public const string IdleHeader = "X-Skynet-Idle";

    /// <summary>Most bytes of emulated exchanges recorded for one connection; after it only a note is written.</summary>
    private const long RecordedBytesCap = 16L * 1024 * 1024;

    private readonly NetRelayRecorder _recorder;
    private readonly IBackendRouter _router;
    private readonly ILogger _logger;
    private string _module = string.Empty;

    public NetRelayBackendConnection(NetRelayRecorder recorder, IBackendRouter router, ILogger logger)
    {
        _recorder = recorder;
        _router = router;
        _logger = logger;
    }

    public async Task RunAsync(Stream client, TcpClient clientTcp, NetRelayFlow flow, NetRelayBackendClient who, Func<CancellationToken, Task<NetRelayUpstream>> openUpstream, CancellationToken ct)
    {
        var reader = new HttpWireReader(client);
        _module = _router.ModuleOf(who.Host) ?? string.Empty;
        NetRelayUpstream? upstream = null;
        HttpWireReader? upstreamReader = null;
        long s2c = 0;
        var demoted = false;
        NetRelayWsSummary? wsSummary = null;
        // Consecutive idle answers of a module (marked with IdleHeader) are recorded once and then counted; the bytes recorded for one connection are capped.
        var idleRun = false;
        var idleCount = 0;
        DateTime idleFirst = default, idleLast = default;
        long recordedBytes = 0;
        var capped = false;
        void FlushIdle()
        {
            if (idleCount > 0)
            {
                _recorder.Meta(flow, "idle-exchanges", $"{idleCount} identical idle exchanges not recorded", new Dictionary<string, object?> { ["count"] = idleCount, ["first"] = idleFirst.ToString("O"), ["last"] = idleLast.ToString("O") });
            }

            idleCount = 0;
            idleRun = false;
        }

        try
        {
            while (true)
            {
                WireResult read;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    idle.CancelAfter(IdleTimeout);
                    read = await reader.ReadRequestAsync(BodyCap, head => ExpectContinueAsync(client, head, ct), idle.Token);
                }

                if (read.Status == WireStatus.Eof)
                {
                    return;
                }

                if (read.Status == WireStatus.Demote)
                {
                    demoted = true;
                    await DemoteAsync(client, clientTcp, flow, upstream, openUpstream, read.Unsent, [], [], null, read.Reason, ct);
                    return;
                }

                var request = read.Message!;
                var close = WantsClose(request.Headers, request.C);
                BackendDecision decision;
                if (WebSocketHandshake.TryValidate(request, out var key))
                {
                    var open = await _router.WebSockets.OpenAsync(BuildBackendRequest(request, who, flow), ct);
                    if (open.Action == BackendWsAction.Accept)
                    {
                        s2c += await ServeWebSocketAsync(client, flow, request, key, open, reader.Unconsumed(), ct, summary => wsSummary = summary);
                        return;
                    }

                    if (open.Action == BackendWsAction.Forward)
                    {
                        demoted = true;
                        await DemoteAsync(client, clientTcp, flow, upstream, openUpstream, [.. request.Raw, .. reader.Unconsumed()], [], [], null, "upgrade or CONNECT", ct);
                        return;
                    }

                    decision = new BackendDecision(BackendAction.Respond, open.ModuleId, open.Response, open.Error, open.Ms);
                }
                else if (request.A.Equals("CONNECT", StringComparison.OrdinalIgnoreCase) || NetRelayHttp.GetHeader(request.Headers, "Upgrade") != null)
                {
                    demoted = true;
                    await DemoteAsync(client, clientTcp, flow, upstream, openUpstream, [.. request.Raw, .. reader.Unconsumed()], [], [], null, "upgrade or CONNECT", ct);
                    return;
                }
                else
                {
                    decision = await _router.HandleAsync(BuildBackendRequest(request, who, flow), ct);
                }

                var mode = decision.Error != null ? "error" : decision.Action == BackendAction.Respond ? "emulated" : "forward";
                var seq = flow.NextSeq();
                var isIdle = decision.Action == BackendAction.Respond && decision.Response!.Headers.Any(h => h.Length > 0 && h[0].Equals(IdleHeader, StringComparison.OrdinalIgnoreCase));
                var record = !capped;
                if (isIdle && idleRun)
                {
                    idleCount++;
                    idleLast = DateTime.UtcNow;
                    record = false;
                }
                else
                {
                    FlushIdle();
                    if (isIdle)
                    {
                        idleRun = true;
                        idleFirst = idleLast = DateTime.UtcNow;
                    }
                }

                if (record)
                {
                    _recorder.WriteRequest(flow, seq, request.A, request.B, request.C, request.Headers, request.Body, request.Body.Length, request.Chunked, Marker(decision, mode, null));
                }

                if (decision.Action == BackendAction.Respond)
                {
                    var headers = decision.Response!.Headers.Where(h => h.Length == 0 || !h[0].Equals(IdleHeader, StringComparison.OrdinalIgnoreCase)).ToList();
                    var response = HttpWireWriter.Build(decision.Response.Status, headers, decision.Response.Body, request.A.Equals("HEAD", StringComparison.OrdinalIgnoreCase), close);
                    if (record)
                    {
                        _recorder.WriteResponse(flow, seq, decision.Response.Status, response.Reason, "HTTP/1.1", response.Headers, response.Body, response.Body.Length, false, Marker(decision, mode, null));
                        recordedBytes += request.Body.Length + response.Body.Length;
                        if (recordedBytes > RecordedBytesCap)
                        {
                            capped = true;
                            _recorder.Meta(flow, "capture-cap", $"recording of this connection stopped after {recordedBytes} bytes");
                        }
                    }

                    await client.WriteAsync(response.Head, ct);
                    await client.WriteAsync(response.Body, ct);
                    s2c += response.Head.Length + response.Body.Length;
                }
                else
                {
                    var outcome = await ForwardAsync(client, flow, request, seq, decision, openUpstream, upstream, upstreamReader, ct);
                    upstream = outcome.Upstream;
                    upstreamReader = outcome.Reader;
                    s2c += outcome.Sent;
                    if (outcome.Demote != null)
                    {
                        demoted = true;
                        await DemoteAsync(client, clientTcp, flow, upstream, openUpstream, [], outcome.Demote.Sent, outcome.Demote.Unsent, (request.A, seq), outcome.Demote.Reason, ct);
                        return;
                    }

                    if (outcome.CloseClient)
                    {
                        return;
                    }
                }

                if (close)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Net relay backend connection ended");
        }
        finally
        {
            if (!demoted)
            {
                FlushIdle();
                upstream?.Dispose();
                var fields = new Dictionary<string, object?> { ["c2sBytes"] = reader.BytesRead + (wsSummary?.BytesIn ?? 0), ["s2cBytes"] = s2c };
                if (wsSummary != null)
                {
                    fields["ws"] = new Dictionary<string, object?>
                    {
                        ["framesC2s"] = wsSummary.FramesC2s,
                        ["framesS2c"] = wsSummary.FramesS2c,
                        ["code"] = wsSummary.Code,
                        ["reason"] = wsSummary.Reason,
                        ["clean"] = wsSummary.Clean,
                    };
                }

                _recorder.Write(flow, "close", fields);
            }
        }
    }

    private static BackendRequest BuildBackendRequest(WireMessage request, NetRelayBackendClient who, NetRelayFlow flow)
    {
        var question = request.B.IndexOf('?');
        return new BackendRequest(
            request.A, who.Host, question < 0 ? request.B : request.B[..question], question < 0 ? string.Empty : request.B[(question + 1)..],
            request.Headers, request.Body, flow.Session, who.Ip, who.Pid, true);
    }

    /// <summary>
    /// Answers an accepted upgrade with 101 and serves the connection until it ends. The request and the 101 are recorded like any exchange of the module (marker mode emulated, <c>ws</c> true, the connection id);
    /// the module's first frames follow the 101 head. Returns the bytes written to the client.
    /// </summary>
    private async Task<long> ServeWebSocketAsync(
        Stream client, NetRelayFlow flow, WireMessage request, string key, BackendWsOpenResult open, byte[] prefix, CancellationToken ct, Action<NetRelayWsSummary> done)
    {
        var (head, headers) = WebSocketHandshake.BuildResponse(key);
        var seq = flow.NextSeq();
        var marker = new Dictionary<string, object?> { ["module"] = open.ModuleId, ["mode"] = "emulated", ["ms"] = open.Ms, ["conn"] = open.ConnId };
        var extra = new Dictionary<string, object?> { ["backend"] = marker, ["ws"] = true };
        _recorder.WriteRequest(flow, seq, request.A, request.B, request.C, request.Headers, request.Body, request.Body.Length, request.Chunked, extra);
        _recorder.WriteResponse(flow, seq, 101, "Switching Protocols", "HTTP/1.1", headers, [], 0, false, extra);
        await client.WriteAsync(head, ct);
        var summary = await new NetRelayBackendWebSocket(_recorder, _router.WebSockets, _logger).RunAsync(client, flow, seq, open, prefix, ct);
        done(summary);
        return head.Length + summary.BytesOut;
    }

    private sealed record ForwardOutcome(NetRelayUpstream? Upstream, HttpWireReader? Reader, long Sent, bool CloseClient, WireResult? Demote);

    /// <summary>Replays the request to the real server (opened on first use, reused while it stays open) and relays the response to the client as it arrives.</summary>
    private async Task<ForwardOutcome> ForwardAsync(
        Stream client, NetRelayFlow flow, WireMessage request, int seq, BackendDecision decision, Func<CancellationToken, Task<NetRelayUpstream>> open,
        NetRelayUpstream? upstream, HttpWireReader? upstreamReader, CancellationToken ct)
    {
        long sent = 0;
        var clientFailed = false;
        async Task Sink(ReadOnlyMemory<byte> bytes)
        {
            try
            {
                await client.WriteAsync(bytes, ct);
                sent += bytes.Length;
            }
            catch (Exception)
            {
                clientFailed = true;
                throw;
            }
        }

        WireResult? result = null;
        Exception? failure = null;
        for (var attempt = 0; attempt < 2 && result == null; attempt++)
        {
            var reused = upstream != null;
            try
            {
                if (upstream == null)
                {
                    upstream = await open(ct);
                    upstreamReader = new HttpWireReader(upstream.Stream);
                    _recorder.Meta(flow, "upstream-open", upstream.TlsInfo);
                }

                await upstream.Stream.WriteAsync(request.Raw, ct);
                var read = await upstreamReader!.ReadResponseAsync(request.A, BodyCap, Sink, ct);
                if (read.Status == WireStatus.Eof)
                {
                    throw new EndOfStreamException("upstream closed the connection before answering");
                }

                result = read;
            }
            catch (Exception) when (clientFailed)
            {
                // The client went away while the response was relayed: the upstream is mid-response and unusable, and nothing is retried or blamed on the upstream.
                upstream?.Dispose();
                upstream = null;
                upstreamReader = null;
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // A connect or handshake timeout is an OperationCanceledException of the relay's own timer, not a shutdown: the client gets the 502.
                upstream?.Dispose();
                upstream = null;
                upstreamReader = null;
                failure = ex;
                if (!reused || sent > 0)
                {
                    break;
                }
            }
        }

        if (clientFailed)
        {
            _recorder.Meta(flow, "client-write-failed", "the client closed the connection while the response was relayed");
            return new ForwardOutcome(null, null, sent, true, null);
        }

        if (result == null)
        {
            _recorder.Meta(flow, "upstream-failed", failure?.Message);
            var error = HttpWireWriter.Build(502, [["Content-Type", "text/plain; charset=utf-8"]], System.Text.Encoding.UTF8.GetBytes("upstream unavailable"), false, true);
            _recorder.WriteResponse(flow, seq, 502, error.Reason, "HTTP/1.1", error.Headers, error.Body, error.Body.Length, false, Marker(decision, "error", failure?.Message));
            await client.WriteAsync(error.Head, ct);
            await client.WriteAsync(error.Body, ct);
            return new ForwardOutcome(null, null, error.Head.Length + error.Body.Length, true, null);
        }

        if (result.Status == WireStatus.Demote)
        {
            return new ForwardOutcome(upstream, upstreamReader, sent, true, result);
        }

        var response = result.Message!;
        _recorder.WriteResponse(flow, seq, response.Status, response.C, response.A, response.Headers, response.Body, response.Body.Length, response.Chunked, Marker(decision, "forward", response.Truncated ? "response truncated" : null));
        var closeUpstream = response.CloseDelimited || response.Truncated || WantsClose(response.Headers, response.A);
        if (closeUpstream)
        {
            upstream!.Dispose();
            upstream = null;
            upstreamReader = null;
        }

        return new ForwardOutcome(upstream, upstreamReader, sent, clientFailed || response.CloseDelimited || response.Truncated, null);
    }

    /// <summary>Hands the connection to the transparent pumps. The replayed bytes are fed to the recorders before they are forwarded, like any other traffic.</summary>
    private async Task DemoteAsync(
        Stream client, TcpClient clientTcp, NetRelayFlow flow, NetRelayUpstream? upstream, Func<CancellationToken, Task<NetRelayUpstream>> open,
        byte[] toUpstream, byte[] sentToClient, byte[] unsentToClient, (string Method, int Seq)? pending, string reason, CancellationToken ct)
    {
        _recorder.Meta(flow, "backend-demoted", reason);
        flow.DemotedMarker = new Dictionary<string, object?> { ["backend"] = new Dictionary<string, object?> { ["module"] = _module, ["mode"] = "demoted", ["reason"] = reason } };
        try
        {
            upstream ??= await open(ct);
        }
        catch (Exception ex)
        {
            _recorder.Meta(flow, "upstream-connect-failed", ex.Message);
            _recorder.Write(flow, "close", new Dictionary<string, object?> { ["c2sBytes"] = 0L, ["s2cBytes"] = 0L });
            return;
        }

        var requests = new NetRelayHttp(_recorder, flow, true);
        var responses = new NetRelayHttp(_recorder, flow, false);
        if (pending is { } p)
        {
            flow.Pending.Enqueue(p);
        }

        if (sentToClient.Length > 0)
        {
            responses.Feed(sentToClient);
        }

        if (toUpstream.Length > 0)
        {
            requests.Feed(toUpstream);
            await upstream.Stream.WriteAsync(toUpstream, ct);
        }

        if (unsentToClient.Length > 0)
        {
            responses.Feed(unsentToClient);
            await client.WriteAsync(unsentToClient, ct);
        }

        await NetRelayPumps.RunAsync(client, upstream.Stream, upstream.Tcp, [upstream, clientTcp], requests, responses, flow, _recorder, ct);
    }

    private static Dictionary<string, object?> Marker(BackendDecision decision, string mode, string? error)
    {
        var marker = new Dictionary<string, object?> { ["module"] = decision.ModuleId, ["mode"] = mode, ["ms"] = decision.Ms };
        var text = error ?? decision.Error;
        if (text != null)
        {
            marker["error"] = text;
        }

        return new Dictionary<string, object?> { ["backend"] = marker };
    }

    private static async Task ExpectContinueAsync(Stream client, WireMessage request, CancellationToken ct)
    {
        var expect = NetRelayHttp.GetHeader(request.Headers, "Expect");
        var hasBody = NetRelayHttp.GetHeader(request.Headers, "Transfer-Encoding") != null
            || (long.TryParse(NetRelayHttp.GetHeader(request.Headers, "Content-Length"), out var length) && length > 0);
        if (expect != null && expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase) && hasBody)
        {
            await client.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
        }
    }

    private static bool WantsClose(List<string[]> headers, string version)
    {
        var connection = NetRelayHttp.GetHeader(headers, "Connection") ?? string.Empty;
        if (connection.Contains("close", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return version.StartsWith("HTTP/1.0", StringComparison.Ordinal) && !connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);
    }
}
