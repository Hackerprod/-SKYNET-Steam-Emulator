using System.Diagnostics;
using System.Text;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Networking;

/// <summary>What a WebSocket session did, merged into the flow's close record. Byte counts are wire bytes (frame headers included, the 101 answer and the upgrade request are not).</summary>
internal sealed record NetRelayWsSummary(long FramesC2s, long FramesS2c, long BytesIn, long BytesOut, int Code, string Reason, bool Clean);

/// <summary>
/// One accepted WebSocket connection of a claimed host, after the 101 answer: RFC 6455 framing, the close handshake, ping and pong, an idle timeout and the module's messages.
/// The loop is sequential: wait for a frame (or the idle timer, the module's release or the server stopping), handle it, send what the module queued, wait again; a slow peer
/// therefore stalls only its own connection. The pending read of the stream is never cancelled (it would leave the TLS stream unusable): one read task is raced against the timers
/// and awaited again after a Close was sent. The stream is the caller's: it is never disposed here.
/// </summary>
internal sealed class NetRelayBackendWebSocket
{
    private sealed record End(int Code, string Reason, bool Clean, string Ending);

    private readonly NetRelayRecorder _recorder;
    private readonly IBackendWebSocketHost _host;
    private readonly ILogger _logger;

    private Stream _client = null!;
    private NetRelayFlow _flow = null!;
    private int _reqSeq;
    private BackendWsOpenResult _open = null!;
    private WebSocketLimits _limits = null!;
    private WebSocketFrameReader _reader = null!;
    private CancellationToken _ct;
    private Task<WebSocketFrame?>? _read;
    private long _framesIn;
    private long _framesOut;
    private long _bytesOut;

    public NetRelayBackendWebSocket(NetRelayRecorder recorder, IBackendWebSocketHost host, ILogger logger)
    {
        _recorder = recorder;
        _host = host;
        _logger = logger;
    }

    /// <param name="prefix">Bytes the HTTP reader had already taken from the stream behind the upgrade request (a first frame sent in the same write).</param>
    public async Task<NetRelayWsSummary> RunAsync(Stream client, NetRelayFlow flow, int reqSeq, BackendWsOpenResult open, byte[] prefix, CancellationToken ct)
    {
        _client = client;
        _flow = flow;
        _reqSeq = reqSeq;
        _open = open;
        _limits = _host.Limits;
        _ct = ct;
        _reader = new WebSocketFrameReader(client, prefix, _limits.MaxMessage);
        var clock = Stopwatch.StartNew();
        End end;
        try
        {
            end = await ApplyAsync(open.Initial) ?? await LoopAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            end = new End(1006, string.Empty, false, "server stopping");
        }
        catch (OperationCanceledException)
        {
            _recorder.Meta(flow, "ws-write-timeout", "a frame write took longer than " + _limits.WriteTimeout.TotalSeconds + " s");
            end = new End(1006, string.Empty, false, "write timeout");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Net relay websocket connection ended");
            end = new End(1006, string.Empty, false, "abnormal");
        }

        _ = _read?.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        var summary = new NetRelayWsSummary(_framesIn, _framesOut, _reader.BytesRead, _bytesOut, end.Code, end.Reason, end.Clean);
        var note = $"in {_framesIn} frames/{_reader.BytesRead} B, out {_framesOut} frames/{_bytesOut} B, code {end.Code}, {end.Ending}, {clock.Elapsed.TotalSeconds:0.#}s";
        try
        {
            await _host.ClosedAsync(open.ConnId, end.Code, end.Reason, end.Clean, note);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Net relay websocket close event failed");
        }

        return summary;
    }

    private async Task<End> LoopAsync()
    {
        var assembler = new WebSocketMessageAssembler(_limits);
        var shutdown = Task.Delay(Timeout.Infinite, _ct);
        while (true)
        {
            var read = _read ??= _reader.ReadAsync();
            using var idleTimer = new CancellationTokenSource();
            var idle = Task.Delay(_limits.DefaultIdle, idleTimer.Token);
            var winner = await Task.WhenAny(read, _open.Released, idle, shutdown);
            idleTimer.Cancel();
            if (winner == shutdown)
            {
                return new End(1006, string.Empty, false, "server stopping");
            }

            if (winner == _open.Released)
            {
                return await CloseAsync(await _open.Released, "service restart", "reload");
            }

            if (winner == idle)
            {
                var closed = await CloseAsync(1001, "idle timeout", "idle");
                return closed with { Code = 1006, Reason = string.Empty, Clean = false };
            }

            _read = null;
            WebSocketFrame? frame;
            try
            {
                frame = await read;
            }
            catch (WebSocketProtocolException ex)
            {
                return await ProtocolErrorAsync(ex);
            }

            if (frame == null)
            {
                return new End(1006, string.Empty, false, "abnormal");
            }

            _framesIn++;
            try
            {
                var end = await HandleFrameAsync(frame, assembler);
                if (end != null)
                {
                    return end;
                }
            }
            catch (WebSocketProtocolException ex)
            {
                return await ProtocolErrorAsync(ex);
            }
        }
    }

    private async Task<End?> HandleFrameAsync(WebSocketFrame frame, WebSocketMessageAssembler assembler)
    {
        switch (frame.Opcode)
        {
            case WebSocketOpcode.Ping:
                Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, null, null);
                await WriteAsync(WebSocketOpcode.Pong, frame.Payload, "relay");
                return null;
            case WebSocketOpcode.Pong:
                Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, null, null);
                return null;
            case WebSocketOpcode.Close:
                return await HandleCloseAsync(frame);
        }

        var message = assembler.Add(frame);
        if (message == null)
        {
            return null;
        }

        Record("c2s", message.Binary ? WebSocketOpcode.Binary : WebSocketOpcode.Text, message.Payload, "client", message.Frames.Count == 1 ? message.Frames[0].Mask : null, null, null, message.Frames);
        var step = await _host.MessageAsync(_open.ConnId, message.Binary, message.Binary ? message.Payload : null, message.Text, _ct);
        return await ApplyAsync(step);
    }

    /// <summary>The peer's Close: validate the payload (an empty one is allowed), echo the same code and finish.</summary>
    private async Task<End> HandleCloseAsync(WebSocketFrame frame)
    {
        var code = 1005;
        var reason = string.Empty;
        string? text = null;
        if (frame.Payload.Length == 1)
        {
            Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, null, null);
            throw new WebSocketProtocolException(1002, "close payload of one byte");
        }

        if (frame.Payload.Length >= 2)
        {
            code = (frame.Payload[0] << 8) | frame.Payload[1];
            if (!WebSocketFrameWriter.IsValidCloseCode(code))
            {
                Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, null, null);
                throw new WebSocketProtocolException(1002, "invalid close code " + code);
            }

            try
            {
                reason = new UTF8Encoding(false, true).GetString(frame.Payload, 2, frame.Payload.Length - 2);
            }
            catch (DecoderFallbackException)
            {
                Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, null, null);
                throw new WebSocketProtocolException(1007, "close reason is not valid UTF-8");
            }

            text = reason;
        }

        Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, frame.Payload.Length >= 2 ? code : null, text);
        await WriteAsync(WebSocketOpcode.Close, frame.Payload.Length >= 2 ? WebSocketFrameWriter.ClosePayload(code, reason) : [], "relay", frame.Payload.Length >= 2 ? code : null, text);
        return new End(code, reason, true, "clean");
    }

    /// <summary>Sends what the module queued; a close it asked for, or a failure (1011), ends the connection after the close handshake. Null: keep going.</summary>
    private async Task<End?> ApplyAsync(BackendWsStep step)
    {
        foreach (var output in step.Sends)
        {
            await WriteAsync(output.Binary ? WebSocketOpcode.Binary : WebSocketOpcode.Text, output.Payload, "module");
        }

        if (step.Error != null)
        {
            return await CloseAsync(_open.Released.IsCompleted ? _open.Released.Result : 1011, _open.Released.IsCompleted ? "service restart" : "module error", _open.Released.IsCompleted ? "reload" : "module error");
        }

        if (step.CloseCode is { } code)
        {
            return await CloseAsync(code, step.CloseReason ?? string.Empty, code == 1012 ? "reload" : "closed by module", "module");
        }

        return null;
    }

    /// <summary>Sends our Close, then waits up to the close wait for the peer's Close, discarding data frames; the peer's answer decides whether the handshake was clean.</summary>
    private async Task<End> CloseAsync(int code, string reason, string ending, string src = "relay")
    {
        await WriteAsync(WebSocketOpcode.Close, WebSocketFrameWriter.ClosePayload(code, reason), src, code, reason);
        var deadline = Task.Delay(_limits.CloseWait);
        while (true)
        {
            var read = _read ??= _reader.ReadAsync();
            if (await Task.WhenAny(read, deadline) != read)
            {
                return new End(code, reason, false, ending);
            }

            _read = null;
            WebSocketFrame? frame;
            try
            {
                frame = await read;
            }
            catch (Exception)
            {
                return new End(code, reason, false, ending);
            }

            if (frame == null)
            {
                return new End(code, reason, false, ending);
            }

            _framesIn++;
            if (frame.Opcode == WebSocketOpcode.Close)
            {
                Record("c2s", frame.Opcode, frame.Payload, "client", frame.Mask, frame.Payload.Length >= 2 ? (frame.Payload[0] << 8) | frame.Payload[1] : null, null);
                return new End(code, reason, true, ending);
            }
        }
    }

    /// <summary>A protocol violation: note it, answer with the close code and drain the peer for the close wait so the answer is not lost to a reset.</summary>
    private async Task<End> ProtocolErrorAsync(WebSocketProtocolException error)
    {
        _recorder.Meta(_flow, "ws-protocol-error", error.Message);
        await WriteAsync(WebSocketOpcode.Close, WebSocketFrameWriter.ClosePayload(error.Code, error.Reason), "relay", error.Code, error.Reason);
        var deadline = Task.Delay(_limits.CloseWait);
        var buffer = new byte[4096];
        while (true)
        {
            var read = _client.ReadAsync(buffer).AsTask();
            if (await Task.WhenAny(read, deadline) != read)
            {
                _ = read.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                break;
            }

            try
            {
                if (await read == 0)
                {
                    break;
                }
            }
            catch (Exception)
            {
                break;
            }
        }

        return new End(error.Code, error.Reason, false, "protocol error");
    }

    /// <summary>Records the frame, then writes it. A write that takes longer than the limit is cancelled and ends the connection.</summary>
    private async Task WriteAsync(int opcode, byte[] payload, string src, int? code = null, string? reason = null)
    {
        Record("s2c", opcode, payload, src, null, code, reason);
        var bytes = WebSocketFrameWriter.Encode(opcode, payload);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(_limits.WriteTimeout);
        await _client.WriteAsync(bytes, limit.Token);
        _framesOut++;
        _bytesOut += bytes.Length;
    }

    private void Record(string dir, int opcode, byte[] payload, string src, byte[]? mask, int? code, string? reason, IReadOnlyList<WebSocketFrameInfo>? frames = null)
    {
        _recorder.WriteWs(_flow, _reqSeq, new NetRelayWsRecord(dir, opcode, payload, src, _open.ConnId, _open.ModuleId, mask, code, reason, frames));
    }
}
