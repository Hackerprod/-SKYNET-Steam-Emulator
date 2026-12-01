using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SKYNET_server.Services.Captures;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Backends;

/// <summary>Everything the WebSocket checks of <c>--verify-backends</c> need from the surrounding self-check.</summary>
internal sealed record WsCheckContext(
    string Backends, string CaptureRoot, string Session, NetRelayCa Ca, NetRelayFakeUpstream Upstream, NetRelayServer Relay, CaptureStore Store,
    BackendCatalog Catalog, BackendRuntimeCache Runtimes, BackendTraceService Trace,
    ILogger RelayLogger, ILogger<BackendWebSocketHost> HostLogger, ILogger<BackendRouter> RouterLogger);

/// <summary>
/// <c>--verify-backends</c>, WebSocket part: a module with <c>handleWs</c> (plain TypeScript on the raw host functions) served through the relay, driven by a hand-written frame client
/// and by <see cref="ClientWebSocket"/>. Covers the handshake, framing rules and close codes, the close handshake, idle timeout, connection cap, hot reload, failed rebuild and disabled
/// modules closing their sockets, forwarding of everything the module does not claim, the recorded frames and their display in the capture browser.
/// </summary>
internal sealed class BackendWebSocketSelfCheck
{
    private const string WsMain = """
        export async function handle(): Promise<boolean> {
            const r = beReq();
            if (r.path === "/hello") {
                beRespond(200, [["Content-Type", "text/plain"]], new TextEncoder().encode("hi"));
                return true;
            }
            return false;
        }

        export async function handleWs(): Promise<boolean> {
            const e = beWsEvent();
            const path = beReq().path;
            if (e.kind === "open") {
                if (path === "/ws/reject") {
                    beRespond(403, [["Content-Type", "text/plain"]], new TextEncoder().encode("denied"));
                    return true;
                }
                if (path === "/ws/open-boom") {
                    throw new Error("open-boom");
                }
                if (path === "/ws/echo" || path === "/ws/hold") {
                    beWsAccept();
                    return true;
                }
                if (path === "/ws/init") {
                    beWsAccept();
                    beWsSend("0{\"sid\":\"sid1\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000}");
                    beWsSend("40");
                    beWsSend("42[\"connection\"]");
                    return true;
                }
                return false;
            }
            if (e.kind === "close") {
                const state: string = e.clean ? "clean" : "unclean";
                beLog("info", "ws-close " + String(e.code) + " " + state + " " + path);
                return true;
            }
            if (e.binary) {
                const b: any = e.bytes;
                beWsSendBinary(b);
                return true;
            }
            const t: string = e.text ?? "";
            if (path === "/ws/init") {
                if (t === "2") {
                    beWsSend("3");
                    return true;
                }
                if (t.indexOf("\"good\"") >= 0) {
                    beWsSend("42[\"authorize\",{\"result\":true,\"reason\":\"successed w/ sid1\"}]");
                    return true;
                }
                beWsSend("42[\"authorize\",{\"result\":false,\"reason\":\"bad gamerId\"}]");
                beWsSend("41");
                beWsClose(1000, "");
                return true;
            }
            if (t === "bye") {
                beWsSend("bye");
                beWsClose(1000, "bye");
                return true;
            }
            if (t === "close1008") {
                beWsClose(1008, "policy");
                return true;
            }
            if (t === "boom") {
                beWsSend("before");
                throw new Error("message-boom");
            }
            if (t === "badclose") {
                beWsSend("before");
                beWsClose(1005, "x");
                return true;
            }
            if (t.length < 100) {
                beLog("info", "ws-msg " + t);
            }
            beWsSend(t);
            return true;
        }
        """;

    private const string NoWsMain = """
        export async function handle(): Promise<boolean> {
            return false;
        }
        """;

    private const string Host = "ws.selftest.test";

    private readonly WsCheckContext _c;
    private readonly Action<bool, string> _check;
    private readonly WebSocketLimits _limits = new()
    {
        MaxMessage = 2 * 1024 * 1024,
        MaxConnectionsPerModule = 3,
        DefaultIdle = TimeSpan.FromSeconds(3),
        CloseWait = TimeSpan.FromMilliseconds(400),
    };

    private int _port;

    public BackendWebSocketSelfCheck(WsCheckContext context, Action<bool, string> check)
    {
        _c = context;
        _check = check;
    }

    public async Task RunAsync()
    {
        BackendSelfCheck.Module(_c.Backends, "wsmod", "{\"id\":\"wsmod\",\"hosts\":[\"" + Host + "\"]}", WsMain);
        BackendSelfCheck.Module(_c.Backends, "wscap", "{\"id\":\"wscap\",\"hosts\":[\"wscap.selftest.test\"]}", WsMain);
        BackendSelfCheck.Module(_c.Backends, "wsoff", "{\"id\":\"wsoff\",\"hosts\":[\"wsoff.selftest.test\"]}", WsMain);
        BackendSelfCheck.Module(_c.Backends, "nows", "{\"id\":\"nows\",\"hosts\":[\"nows.selftest.test\"]}", NoWsMain);
        _c.Catalog.Rescan();
        var compiled = _c.Runtimes.Ensure(_c.Catalog.Find("wsmod")!);
        Check(compiled.Loaded, "websocket module (handleWs on the raw host functions) compiles in the VM" + (compiled.Error == null ? string.Empty : ": " + compiled.Error));

        // A second relay whose WebSocket host uses small limits (short idle and close wait, 2 MiB messages, 3 connections per module); the main relay keeps the defaults.
        var registry = new BackendWebSocketRegistry();
        var host = new BackendWebSocketHost(_c.Catalog, _c.Runtimes, registry, _c.Trace, _limits, _c.HostLogger);
        var router = new BackendRouter(_c.Catalog, _c.Runtimes, _c.Trace, host, _c.RouterLogger);
        using var relay = new NetRelayServer(_c.Ca, new NetRelayRecorder(_c.Store), _c.RelayLogger, allowPrivateUpstream: true, backends: router);
        relay.Start(new IPEndPoint(IPAddress.Loopback, 0));
        _port = relay.Port;

        await HandshakeAsync();
        await EchoAsync();
        await FragmentationAsync();
        await ProtocolErrorsAsync();
        await CloseHandshakeAsync();
        await FailuresAsync();
        await ForwardingAsync();
        await IdleAndCapAsync();
        await ReplayAsync();
        await ClientWebSocketAsync();
        await SocketsClosedByModuleAsync();
        await RecordsAsync();
        await CodecAsync();
    }

    private void Check(bool ok, string what) => _check(ok, what);

    private Task<WsTestClient> ConnectAsync(string path, string host = Host, int? port = null, string key = WsTestClient.SampleKey, string connection = "Upgrade", string upgrade = "websocket", string version = "13", byte[]? after = null)
    {
        return WsTestClient.ConnectAsync(port ?? _port, _c.Upstream.Port, host, _c.Ca, path, key, connection, upgrade, version, after);
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int milliseconds = 8000)
    {
        for (var waited = 0; waited < milliseconds; waited += 50)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }

    private bool Logged(string startsWith) => _c.Trace.GetSince(0).Any(e => e.Kind == "log:info" && e.Detail.StartsWith(startsWith, StringComparison.Ordinal));

    private bool Closed(string note) => _c.Trace.GetSince(0).Any(e => e.Kind == "ws-close" && e.Detail.Contains(note, StringComparison.Ordinal));

    private async Task HandshakeAsync()
    {
        var before = _c.Upstream.RequestCount;
        await using var c = await WsTestClient.ConnectAsync(_c.Relay.Port, _c.Upstream.Port, Host, _c.Ca, "/ws/echo?x=1");
        var lines = c.Head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Check(lines[0] == "HTTP/1.1 101 Switching Protocols" && c.Head.Contains("\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n") && c.Head.Contains("\r\nConnection: upgrade\r\n")
            && c.Head.Contains("\r\nUpgrade: websocket\r\n") && lines.Length == 5 && lines[1].StartsWith("Date: ", StringComparison.Ordinal),
            "websocket handshake: 101 with Date, lowercase 'Connection: upgrade', Upgrade and the RFC 6455 accept value for the sample key, no other header");
        Check(_c.Upstream.RequestCount == before, "websocket handshake: nothing reached the real server");
        await c.SendTextAsync("hello");
        var echo = await c.ReadFrameAsync();
        Check(echo is { Fin: true, Op: 1, Masked: false } && echo.Text == "hello" && echo.Raw.SequenceEqual(new byte[] { 0x81, 5, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' }), "websocket: text echoed unmasked, final, shortest length");
        await c.SendFrameAsync(9, "hi"u8.ToArray());
        var pong = await c.ReadFrameAsync();
        Check(pong is { Op: 10 } && pong.Text == "hi", "websocket: ping answered with a pong carrying the same payload");
        await c.SendCloseAsync(1000, "done");
        var close = await c.ReadFrameAsync();
        Check(close is { Op: 8 } && close.Code == 1000 && close.Payload.Length == 6 && await c.ReadEofAsync(), "websocket: close 1000 echoed with the same payload, then the connection ends");
        Check(await WaitAsync(() => Logged("ws-close 1000 clean /ws/echo")), "websocket: the module's close event ran (code 1000, clean)");
        Check(_c.Trace.GetSince(0).Any(e => e.Kind == "ws-open" && e.Path == "/ws/echo" && e.Status == 101) && _c.Trace.Counters("wsmod").WsOpened >= 1, "websocket: trace has ws-open and the module counts it");
    }

    private async Task EchoAsync()
    {
        await using var c = await ConnectAsync("/ws/echo?sizes=1");
        var ok = true;
        foreach (var size in new[] { 0, 125, 126, 65535, 65536, 1024 * 1024 })
        {
            var text = new string('a', size);
            await c.SendTextAsync(text);
            var t = await c.ReadFrameAsync();
            var bytes = new byte[size];
            new Random(size).NextBytes(bytes);
            await c.SendFrameAsync(2, bytes);
            var b = await c.ReadFrameAsync();
            var good = t is { Op: 1, Fin: true, Masked: false } && t.Text == text && b is { Op: 2, Fin: true, Masked: false } && b.Payload.SequenceEqual(bytes);
            if (!good)
            {
                Check(false, "websocket echo of " + size + " bytes (text and binary)");
                ok = false;
            }
        }

        Check(ok, "websocket: text and binary echoed for 0, 125, 126, 65535, 65536 bytes and 1 MiB, server frames unmasked");
    }

    private async Task FragmentationAsync()
    {
        await using var c = await ConnectAsync("/ws/echo?frag=1");
        var text = "Hello wörld";
        var all = Encoding.UTF8.GetBytes(text);
        await c.SendAsync([.. WsTestClient.Frame(1, all[..3], false), .. WsTestClient.Frame(9, "p"u8.ToArray()), .. WsTestClient.Frame(0, all[3..6], false), .. WsTestClient.Frame(0, all[6..])]);
        var first = await c.ReadFrameAsync();
        var second = await c.ReadFrameAsync();
        Check(first is { Op: 10 } && first.Text == "p" && second is { Op: 1 } && second.Text == text, "fragmentation: a ping between fragments is answered at once, the message is delivered once, joined");
        var split = Encoding.UTF8.GetBytes("é");
        await c.SendAsync([.. WsTestClient.Frame(1, split[..1], false), .. WsTestClient.Frame(0, split[1..])]);
        var joined = await c.ReadFrameAsync();
        Check(joined is { Op: 1 } && joined.Text == "é", "fragmentation: a character split across fragments is valid UTF-8");
    }

    private async Task ExpectCloseAsync(string name, byte[] bytes, int code, string prefix = "protocol")
    {
        await using var c = await ConnectAsync("/ws/echo?bad=1");
        await c.SendAsync(bytes);
        var frame = await c.ReadFrameAsync();
        var ended = frame is { Op: 8 } && await c.ReadEofAsync();
        Check(frame is { Op: 8 } && frame.Code == code && ended, prefix + ": " + name + " -> close " + code + " and the connection ends" + (frame == null ? " (no frame)" : frame.Op != 8 ? " (got frame " + frame.Op + ")" : frame.Code != code ? " (got " + frame.Code + ")" : string.Empty));
    }

    private async Task ProtocolErrorsAsync()
    {
        var ping126 = WsTestClient.Frame(9, new byte[126]);
        await ExpectCloseAsync("unmasked client frame", WsTestClient.Frame(1, "a"u8.ToArray(), masked: false), 1002);
        await ExpectCloseAsync("continuation without a started message", WsTestClient.Frame(0, "a"u8.ToArray()), 1002);
        await ExpectCloseAsync("new data frame inside a fragmented message", [.. WsTestClient.Frame(1, "a"u8.ToArray(), false), .. WsTestClient.Frame(1, "b"u8.ToArray())], 1002);
        await ExpectCloseAsync("RSV1 set", WsTestClient.Frame(1, "a"u8.ToArray(), rsv: 4), 1002);
        await ExpectCloseAsync("reserved opcode 3", WsTestClient.Frame(3, []), 1002);
        await ExpectCloseAsync("control frame with 126 bytes", ping126, 1002);
        await ExpectCloseAsync("fragmented control frame", WsTestClient.Frame(9, [], false), 1002);
        await ExpectCloseAsync("16-bit length used for 3 bytes", WsTestClient.Frame(1, "abc"u8.ToArray(), lengthForm: 1), 1002);
        await ExpectCloseAsync("64-bit length used for 3 bytes", WsTestClient.Frame(1, "abc"u8.ToArray(), lengthForm: 2), 1002);
        await ExpectCloseAsync("invalid UTF-8 in a text frame", WsTestClient.Frame(1, [0xFF]), 1007);
        await ExpectCloseAsync("invalid UTF-8 across fragments", [.. WsTestClient.Frame(1, [0xC3], false), .. WsTestClient.Frame(0, [0x28])], 1007);
        await ExpectCloseAsync("close payload of one byte", WsTestClient.Frame(8, [0x03]), 1002, "close");
        await ExpectCloseAsync("close code 1005 on the wire", WsTestClient.Frame(8, [0x03, 0xED]), 1002, "close");
        await ExpectCloseAsync("close reason that is not UTF-8", WsTestClient.Frame(8, [0x03, 0xE8, 0xFF]), 1007, "close");
        await ExpectCloseAsync("frame header declaring 20 MiB (nothing sent)", WsTestClient.HeaderOnly(2, 20 * 1024 * 1024), 1009, "limits");
        var half = new byte[(int)(1.5 * 1024 * 1024)];
        await ExpectCloseAsync("message joined from fragments over the cap", [.. WsTestClient.Frame(2, half, false), .. WsTestClient.Frame(0, half)], 1009, "limits");
        Check(_c.Trace.GetSince(0).Count(e => e.Kind == "ws-close" && e.Detail.Contains("protocol error", StringComparison.Ordinal)) >= 12, "protocol errors: every one ended its connection and was traced as ws-close");
    }

    private async Task CloseHandshakeAsync()
    {
        await using (var c = await ConnectAsync("/ws/echo?close=empty"))
        {
            await c.SendCloseAsync(null);
            var echo = await c.ReadFrameAsync();
            Check(echo is { Op: 8 } && echo.Payload.Length == 0 && await c.ReadEofAsync() && await WaitAsync(() => Logged("ws-close 1005 clean /ws/echo")), "close: an empty Close is echoed empty, the module sees code 1005");
        }

        await using (var c = await ConnectAsync("/ws/echo?close=module"))
        {
            await c.SendTextAsync("close1008");
            var close = await c.ReadFrameAsync();
            await c.SendCloseAsync(1008);
            Check(close is { Op: 8 } && close.Code == 1008 && close.Text.EndsWith("policy", StringComparison.Ordinal) && await c.ReadEofAsync() && await WaitAsync(() => Logged("ws-close 1008 clean /ws/echo")),
                "close: the module's close(1008) reaches the client with its reason, the client's echo completes the handshake, then EOF");
        }

        await using (var c = await ConnectAsync("/ws/echo?close=discard"))
        {
            await c.SendTextAsync("bye");
            var text = await c.ReadFrameAsync();
            var close = await c.ReadFrameAsync();
            await c.SendTextAsync("late-frame-after-close");
            await c.SendCloseAsync(1000, "bye");
            Check(text is { Op: 1 } && text.Text == "bye" && close is { Op: 8 } && close.Code == 1000 && await c.ReadEofAsync(), "close: queued frames go out before the module's Close, then EOF after the echo");
            Check(!Logged("ws-msg late-frame-after-close"), "close: a data frame the client sends after the server's Close is discarded, never delivered to the module");
        }

        await using (var c = await ConnectAsync("/ws/echo?close=drop"))
        {
            await c.SendTextAsync("alive");
            await c.ReadFrameAsync();
        }

        Check(await WaitAsync(() => Logged("ws-close 1006 unclean /ws/echo")), "close: a dropped TCP connection gives the module close code 1006, not clean");
    }

    private async Task FailuresAsync()
    {
        await using (var c = await ConnectAsync("/ws/echo?fail=message"))
        {
            await c.SendTextAsync("boom");
            var before = await c.ReadFrameAsync();
            var close = await c.ReadFrameAsync();
            Check(before is { Op: 1 } && before.Text == "before" && close is { Op: 8 } && close.Code == 1011 && _c.Trace.GetSince(0).Any(e => e.Kind == "error" && e.Detail.Contains("message-boom", StringComparison.Ordinal)),
                "failure: an exception in message sends what was queued, then Close 1011, and is traced as an error");
        }

        await using (var c = await ConnectAsync("/ws/echo?fail=host"))
        {
            await c.SendTextAsync("badclose");
            var before = await c.ReadFrameAsync();
            var close = await c.ReadFrameAsync();
            Check(before is { Op: 1 } && close is { Op: 8 } && close.Code == 1011, "failure: an invalid close code is a host fault, handled like an exception (queued frames, then 1011)");
        }

        await using (var c = await ConnectAsync("/ws/open-boom"))
        {
            Check(c.Head.StartsWith("HTTP/1.1 500", StringComparison.Ordinal), "failure: an exception in open answers 500, not 101");
        }

        await using (var c = await ConnectAsync("/ws/reject"))
        {
            Check(c.Head.StartsWith("HTTP/1.1 403", StringComparison.Ordinal), "reject: beRespond in open answers that response");
            await c.SendAsync(Encoding.ASCII.GetBytes("GET /hello HTTP/1.1\r\nHost: " + Host + "\r\n\r\n"));
            var text = await c.ReadTextUntilAsync(t => t.Contains("\r\n\r\n") && t.EndsWith("hi", StringComparison.Ordinal));
            Check(text.Contains("200") && text.EndsWith("hi", StringComparison.Ordinal), "reject: the connection stays an HTTP connection and answers the next request");
        }
    }

    private async Task ForwardingAsync()
    {
        var before = _c.Upstream.RequestCount;
        await using (var c = await ConnectAsync("/ws"))
        {
            Check(c.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && _c.Upstream.RequestCount == before + 1, "forward: an upgrade on a path the module does not handle reaches the real server");
        }

        await using (var c = await ConnectAsync("/ws", version: "8"))
        {
            Check(c.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && _c.Upstream.RequestCount == before + 2, "forward: Sec-WebSocket-Version 8 is not served by the relay, the real server decides");
        }

        await using (var c = await ConnectAsync("/ws", key: "short"))
        {
            Check(c.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && _c.Upstream.RequestCount == before + 3, "forward: a key that is not 16 bytes of base64 is not served by the relay");
        }

        for (var i = 0; i < 2; i++)
        {
            await using var c = await ConnectAsync("/ws", host: "nows.selftest.test");
            Check(c.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && _c.Upstream.RequestCount == before + 4 + i, "forward: a module without handleWs forwards the upgrade (attempt " + (i + 1) + ")");
        }

        await using (var c = await ConnectAsync("/ws/echo?oneshot=1", connection: "keep-alive, Upgrade", upgrade: "WebSocket", after: WsTestClient.Frame(1, "first"u8.ToArray())))
        {
            var echo = await c.ReadFrameAsync();
            Check(c.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal) && echo is { Op: 1 } && echo.Text == "first", "websocket: 'Connection: keep-alive, Upgrade' and 'Upgrade: WebSocket' accepted; a first frame in the same write as the upgrade is served");
        }
    }

    private async Task IdleAndCapAsync()
    {
        await using (var c = await ConnectAsync("/ws/hold?idle=1"))
        {
            var started = Environment.TickCount64;
            var close = await c.ReadFrameAsync();
            var seconds = (Environment.TickCount64 - started) / 1000.0;
            await c.SendCloseAsync(1001);
            Check(close is { Op: 8 } && close.Code == 1001 && close.Text.EndsWith("idle timeout", StringComparison.Ordinal) && seconds >= 2.5 && seconds < 8 && await c.ReadEofAsync(), "idle: no frame for " + _limits.DefaultIdle.TotalSeconds + " s closes with 1001 (after " + seconds.ToString("0.0") + " s)");
            Check(await WaitAsync(() => Logged("ws-close 1006 unclean /ws/hold")), "idle: the module's close event reports 1006, not clean");
        }

        var held = new List<WsTestClient>();
        for (var i = 0; i < _limits.MaxConnectionsPerModule; i++)
        {
            held.Add(await ConnectAsync("/ws/hold?cap=" + i, host: "wscap.selftest.test"));
        }

        await using (var extra = await ConnectAsync("/ws/hold?cap=extra", host: "wscap.selftest.test"))
        {
            Check(held.All(h => h.Head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)) && extra.Head.StartsWith("HTTP/1.1 503", StringComparison.Ordinal), "cap: the connection over the per-module limit of " + _limits.MaxConnectionsPerModule + " is answered 503");
        }

        foreach (var h in held)
        {
            await h.DisposeAsync();
        }
    }

    private async Task ReplayAsync()
    {
        await using (var c = await ConnectAsync("/ws/init?EIO=3&transport=websocket"))
        {
            var open = await c.ReadFrameAsync();
            var four = await c.ReadFrameAsync();
            var connection = await c.ReadFrameAsync();
            Check(open?.Text == "0{\"sid\":\"sid1\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000}" && four?.Text == "40" && connection?.Text == "42[\"connection\"]", "replay: the module's three opening frames arrive in order with the exact bytes");
            await c.SendTextAsync("42[\r\n  \"authorize\",\r\n  {\r\n    \"clientAppId\": \"app\",\r\n    \"accessToken\": \"good\",\r\n    \"authVersion\": \"any\"\r\n  }\r\n]");
            var reply = await c.ReadFrameAsync();
            await c.SendTextAsync("2");
            var pong = await c.ReadFrameAsync();
            Check(reply?.Text == "42[\"authorize\",{\"result\":true,\"reason\":\"successed w/ sid1\"}]" && pong != null && pong.Raw.SequenceEqual(new byte[] { 0x81, 0x01, 0x33 }), "replay: the pretty-printed authorize is answered with the exact reply, '2' with the wire bytes 81 01 33");
        }

        await using (var c = await ConnectAsync("/ws/init?EIO=3&transport=websocket"))
        {
            await c.ReadFrameAsync();
            await c.ReadFrameAsync();
            await c.ReadFrameAsync();
            await c.SendTextAsync("42[\"authorize\",{\"accessToken\":\"bad\"}]");
            var denied = await c.ReadFrameAsync();
            var disconnect = await c.ReadFrameAsync();
            var close = await c.ReadFrameAsync();
            await c.SendCloseAsync(1000);
            Check(denied?.Text == "42[\"authorize\",{\"result\":false,\"reason\":\"bad gamerId\"}]" && disconnect?.Text == "41" && close is { Op: 8 } && close.Payload.Length == 2 && close.Code == 1000 && await c.ReadEofAsync(),
                "replay: a denied authorize is answered, then '41', then Close 1000 (the observed sequence), then EOF");
        }
    }

    private async Task ClientWebSocketAsync()
    {
        using var http = NetRelaySelfCheck.Client(_c.Relay.Port, _c.Upstream.Port, _c.Ca);
        using var ws = new ClientWebSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await ws.ConnectAsync(new Uri("wss://" + Host + ":" + _c.Upstream.Port + "/ws/echo?clientws=1"), http, cts.Token);
            await ws.SendAsync("via ClientWebSocket"u8.ToArray(), WebSocketMessageType.Text, true, cts.Token);
            var buffer = new byte[1024];
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
            await ws.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, cts.Token);
            result = await ws.ReceiveAsync(buffer, cts.Token);
            var binary = result.MessageType == WebSocketMessageType.Binary && result.Count == 3 && buffer[2] == 3;
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            Check(text == "via ClientWebSocket" && binary && ws.State == WebSocketState.Closed && ws.CloseStatus == WebSocketCloseStatus.NormalClosure, "ClientWebSocket through the relay: handshake, text and binary echo, close handshake");
        }
        catch (Exception ex)
        {
            Check(false, "ClientWebSocket through the relay failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>A reload, a failed rebuild and a disabled module each close the module's open sockets with 1012 (service restart), without a close event for the replaced runtime.</summary>
    private async Task SocketsClosedByModuleAsync()
    {
        var main = Path.Combine(_c.Backends, "wsmod", "main.ts");
        using var http = NetRelaySelfCheck.Client(_c.Relay.Port, _c.Upstream.Port, _c.Ca);
        await using (var c = await ConnectAsync("/ws/hold?reload=1"))
        {
            await File.WriteAllTextAsync(main, WsMain + "\n// edited\n");
            File.SetLastWriteTimeUtc(main, DateTime.UtcNow.AddSeconds(10));
            await http.GetStringAsync("https://" + Host + ":" + _c.Upstream.Port + "/hello");
            var close = await c.ReadFrameAsync();
            await c.SendCloseAsync(1012);
            Check(close is { Op: 8 } && close.Code == 1012 && close.Text.EndsWith("service restart", StringComparison.Ordinal) && await c.ReadEofAsync(), "hot reload: an open socket is closed with 1012 'service restart' when the module is rebuilt");
            Check(await WaitAsync(() => Closed("reload") ), "hot reload: traced as ws-close with the reason 'reload'");
        }

        await using (var c = await ConnectAsync("/ws/echo?after=reload"))
        {
            await c.SendTextAsync("again");
            Check((await c.ReadFrameAsync())?.Text == "again", "hot reload: a new connection is served by the rebuilt module");
        }

        await using (var c = await ConnectAsync("/ws/hold?rebuild=fail"))
        {
            await File.WriteAllTextAsync(main, "export async function handle(: {");
            File.SetLastWriteTimeUtc(main, DateTime.UtcNow.AddSeconds(20));
            var response = await http.GetAsync("https://" + Host + ":" + _c.Upstream.Port + "/hello");
            var close = await c.ReadFrameAsync();
            Check(response.StatusCode == HttpStatusCode.InternalServerError && close is { Op: 8 } && close.Code == 1012, "failed rebuild: the module answers 500 and its open socket is closed with 1012");
        }

        await File.WriteAllTextAsync(main, WsMain);
        File.SetLastWriteTimeUtc(main, DateTime.UtcNow.AddSeconds(30));

        var off = Path.Combine(_c.Backends, "wsoff", "backend.json");
        await using (var c = await ConnectAsync("/ws/hold?disable=1", host: "wsoff.selftest.test"))
        {
            await File.WriteAllTextAsync(off, "{\"id\":\"wsoff\",\"enabled\":false,\"hosts\":[\"wsoff.selftest.test\"]}");
            _c.Catalog.Rescan();
            _c.Runtimes.Sweep();
            var close = await c.ReadFrameAsync();
            Check(close is { Op: 8 } && close.Code == 1012 && !_c.Runtimes.Holds("wsoff"), "disabled module: its runtime is unloaded and its open socket closed with 1012");
        }
    }

    private async Task RecordsAsync()
    {
        var flows = Path.Combine(_c.CaptureRoot, _c.Session, "flows.jsonl");
        List<JsonElement> records = [];
        for (var i = 0; i < 100; i++)
        {
            records = NetRelaySelfCheck.ReadRecords(flows);
            if (records.Count(r => NetRelaySelfCheck.Str(r, "kind") == "close" && r.TryGetProperty("ws", out _)) >= 20)
            {
                break;
            }

            await Task.Delay(100);
        }

        JsonElement Req(string url) => records.First(r => NetRelaySelfCheck.Str(r, "kind") == "req" && NetRelaySelfCheck.Str(r, "url") == url);
        List<JsonElement> Ws(JsonElement req) => records.Where(r => NetRelaySelfCheck.Str(r, "kind") == "ws" && NetRelaySelfCheck.Str(r, "flow") == NetRelaySelfCheck.Str(req, "flow")).ToList();

        var open = Req("/ws/echo?x=1");
        var res = records.First(r => NetRelaySelfCheck.Str(r, "kind") == "res" && NetRelaySelfCheck.Str(r, "flow") == NetRelaySelfCheck.Str(open, "flow") && r.GetProperty("reqSeq").GetInt32() == open.GetProperty("seq").GetInt32());
        Check(open.GetProperty("ws").GetBoolean() && res.GetProperty("ws").GetBoolean() && res.GetProperty("status").GetInt32() == 101 && open.GetProperty("backend").GetProperty("mode").GetString() == "emulated"
            && open.GetProperty("backend").GetProperty("conn").GetInt32() > 0 && res.GetProperty("backend").GetProperty("module").GetString() == "wsmod", "records: the handshake is a req and a 101 res with ws:true and the module's marker with the connection id");
        var frames = Ws(open);
        var text = frames.FirstOrDefault(r => NetRelaySelfCheck.Str(r, "dir") == "c2s" && NetRelaySelfCheck.Str(r, "op") == "text");
        var reply = frames.FirstOrDefault(r => NetRelaySelfCheck.Str(r, "dir") == "s2c" && NetRelaySelfCheck.Str(r, "op") == "text");
        Check(text.ValueKind == JsonValueKind.Object && NetRelaySelfCheck.Str(text, "text") == "hello" && NetRelaySelfCheck.Str(text, "mask") == "37fa213d" && NetRelaySelfCheck.Str(text, "src") == "client"
            && reply.ValueKind == JsonValueKind.Object && NetRelaySelfCheck.Str(reply, "text") == "hello" && NetRelaySelfCheck.Str(reply, "src") == "module" && !reply.TryGetProperty("mask", out _), "records: text frames carry text, size, direction, source and (client) the mask key");
        var closeOut = frames.Last(r => NetRelaySelfCheck.Str(r, "dir") == "s2c");
        Check(NetRelaySelfCheck.Str(closeOut, "op") == "close" && NetRelaySelfCheck.Str(closeOut, "src") == "relay" && closeOut.GetProperty("code").GetInt32() == 1000 && frames.Any(r => NetRelaySelfCheck.Str(r, "op") == "ping") && frames.Any(r => NetRelaySelfCheck.Str(r, "op") == "pong" && NetRelaySelfCheck.Str(r, "src") == "relay"),
            "records: ping, the relay's pong and the Close echo (source relay, code 1000) are recorded");
        var flowClose = records.First(r => NetRelaySelfCheck.Str(r, "kind") == "close" && NetRelaySelfCheck.Str(r, "flow") == NetRelaySelfCheck.Str(open, "flow"));
        Check(flowClose.TryGetProperty("ws", out var summary) && summary.GetProperty("framesC2s").GetInt64() == 3 && summary.GetProperty("framesS2c").GetInt64() == 3 && summary.GetProperty("code").GetInt32() == 1000 && summary.GetProperty("clean").GetBoolean(),
            "records: the flow's close record carries the frame counts, close code and cleanliness");

        var fragmented = Ws(Req("/ws/echo?frag=1")).First(r => NetRelaySelfCheck.Str(r, "dir") == "c2s" && NetRelaySelfCheck.Str(r, "op") == "text");
        var layout = fragmented.GetProperty("frames").EnumerateArray().ToList();
        Check(fragmented.GetProperty("fragments").GetInt32() == 3 && layout.Count == 3 && !layout[0].GetProperty("fin").GetBoolean() && layout[2].GetProperty("fin").GetBoolean() && layout.All(f => NetRelaySelfCheck.Str(f, "mask") == "37fa213d") && layout.Sum(f => f.GetProperty("len").GetInt32()) == fragmented.GetProperty("size").GetInt32(),
            "records: a fragmented message lists its frames (fin, opcode, length, mask) so the wire bytes can be rebuilt");

        var big = Ws(Req("/ws/echo?sizes=1")).First(r => NetRelaySelfCheck.Str(r, "dir") == "c2s" && r.GetProperty("size").GetInt32() == 1024 * 1024 && NetRelaySelfCheck.Str(r, "op") == "text");
        var sidecar = Path.Combine(_c.CaptureRoot, _c.Session, NetRelaySelfCheck.Str(big, "bodyFile")!.Replace('/', Path.DirectorySeparatorChar));
        Check(big.GetProperty("truncated").GetBoolean() && File.Exists(sidecar) && new FileInfo(sidecar).Length == 1024 * 1024 && NetRelaySelfCheck.Str(big, "text")!.Length == NetRelayRecorder.BodyCap, "records: a 1 MiB message shows its first 64 KiB and keeps the full payload in a sidecar");
        Check(records.Any(r => NetRelaySelfCheck.Str(r, "note") == "ws-protocol-error"), "records: a protocol violation is noted as ws-protocol-error");

        var indexes = new CaptureIndexes(_c.Store);
        var index = new FlowCallIndex();
        index.Update(indexes.Get(_c.Session, "flows.jsonl"));
        var call = index.Calls.FirstOrDefault(x => x.Url == "/ws/echo?x=1");
        Check(call != null && call.Http && call.Ws && call.WsFrames >= 6 && call.Status == 101 && call.Backend == "wsmod:emulated", "capture browser: FlowCallIndex shows the websocket exchange with its frame count");
        var source = new FlowCaptureSource(indexes);
        var view = new CaptureViewOptions(0, 0);
        var page = source.GetPage(_c.Session, CaptureFilter.None, 0, 2000, view);
        var row = page.Rows.FirstOrDefault(r => r.Cells[2].Contains("/ws/echo?x=1", StringComparison.Ordinal));
        Check(row != null && row.Cells[6].StartsWith("websocket, ", StringComparison.Ordinal) && row.Cells[6].Contains("frames", StringComparison.Ordinal) && row.Cells[3] == "101", "capture browser: the row type reads 'websocket, N frames'");
        var detail = row == null ? null : source.GetDetail(_c.Session, row.Id, view);
        var section = detail?.Sections.FirstOrDefault(s => s.Title == "WebSocket frames");
        Check(section != null && section.Text.Contains("hello", StringComparison.Ordinal) && section.Text.Contains("close", StringComparison.Ordinal) && section.Text.Contains("ping", StringComparison.Ordinal), "capture browser: the detail has a 'WebSocket frames' section listing every frame");
        Check(_c.Trace.GetSince(0).Any(e => e.Kind == "ws-close" && e.Module == "wsmod" && e.Detail.Contains("in 3 frames", StringComparison.Ordinal)) && _c.Trace.Counters("wsmod").WsFrames > 0, "trace: ws-close lines carry the frame and byte counts; the module's websocket frame counter moved");
    }

    /// <summary>Frames of every length form are decoded the same from a stream that returns one byte per read, from a stream with a prefix, and from a whole buffer.</summary>
    private async Task CodecAsync()
    {
        var cases = new List<(string Name, byte[] Wire, int Op, byte[] Payload)>();
        foreach (var size in new[] { 0, 1, 125, 126, 127, 65535, 65536, 70000 })
        {
            var payload = new byte[size];
            new Random(size + 7).NextBytes(payload);
            cases.Add(("length " + size, WsTestClient.Frame(2, payload), 2, payload));
        }

        var ok = true;
        foreach (var (name, wire, op, payload) in cases)
        {
            foreach (var mode in new[] { "whole", "one byte", "prefix" })
            {
                Stream stream = mode == "prefix" ? new MemoryStream(wire[Math.Min(5, wire.Length)..]) : mode == "one byte" ? new OneByteStream(wire) : new MemoryStream(wire);
                var prefix = mode == "prefix" ? wire[..Math.Min(5, wire.Length)] : [];
                var reader = new WebSocketFrameReader(stream, prefix, 1 << 20);
                var frame = await reader.ReadAsync();
                var end = await reader.ReadAsync();
                var good = frame != null && frame.Opcode == op && frame.Fin && frame.Payload.SequenceEqual(payload) && frame.Mask.SequenceEqual(WsTestClient.SampleMask) && end == null;
                if (!good)
                {
                    Check(false, "codec: " + name + " read " + mode);
                    ok = false;
                }
            }
        }

        var encoded = WebSocketFrameWriter.Encode(2, new byte[70000]);
        var decodable = encoded[0] == 0x82 && encoded[1] == 127 && encoded.Length == 10 + 70000 && WebSocketFrameWriter.Encode(1, new byte[125])[1] == 125 && WebSocketFrameWriter.Encode(1, new byte[126])[1] == 126;
        Check(ok && decodable, "codec: client frames of 0..70000 bytes decode identically whole, one byte per read and with a prefix; the writer uses the shortest length form");
        Check(WebSocketHandshake.AcceptKey(WsTestClient.SampleKey) == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=" && WebSocketFrameWriter.IsValidCloseCode(1000) && !WebSocketFrameWriter.IsValidCloseCode(1005) && !WebSocketFrameWriter.IsValidCloseCode(1006) && WebSocketFrameWriter.IsValidCloseCode(4999) && !WebSocketFrameWriter.IsValidCloseCode(5000),
            "codec: the accept value of the RFC sample key and the close-code table");
    }

    private sealed class OneByteStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[_position++];
            return 1;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[0] = data[_position++];
            return ValueTask.FromResult(1);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
