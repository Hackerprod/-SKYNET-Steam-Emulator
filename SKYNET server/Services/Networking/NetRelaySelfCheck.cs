using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// <c>--verify-netrelay</c>: CA persistence and leaf certificates, a TLS flow, a plain flow and a raw flow through the relay to in-process fake upstreams,
/// the recorded flows (full bodies, sidecars, raw chunks), refusals, and the capture ingest/info logic. Uses a temporary data folder; binds loopback only.
/// </summary>
public static class NetRelaySelfCheck
{
    internal const string Session = "selfcheck";

    public static bool Run(Action<string> log)
    {
        var failures = 0;

        void Check(bool ok, string what)
        {
            log((ok ? "PASS " : "FAIL ") + what);
            if (!ok)
            {
                failures++;
            }
        }

        var root = Path.Combine(Path.GetTempPath(), "skynet-netrelay-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            RunAsync(root, Check, log).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Check(false, "unexpected exception: " + ex);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
        }

        log(failures == 0 ? "netrelay self-check: OK" : "netrelay self-check: " + failures + " failure(s)");
        return failures == 0;
    }

    private static async Task RunAsync(string root, Action<bool, string> check, Action<string> log)
    {
        // CA: persisted once, same thumbprint on reload, 100 years, leaf chains to it only.
        var caDir = Path.Combine(root, "NetRelay");
        using var ca = new NetRelayCa(caDir);
        using var ca2 = new NetRelayCa(caDir);
        check(ca.Thumbprint == ca2.Thumbprint && ca.Thumbprint.Length == 40, "CA reloads with the same thumbprint " + ca.Thumbprint);
        check(ca.NotAfter > DateTime.Now.AddYears(99), "CA valid for about 100 years");
        check(ca.CaCertificate.Subject == NetRelayCa.Subject, "CA subject " + ca.CaCertificate.Subject);
        var leaf = ca.GetLeaf("fake.test");
        check(ChainsToCa(ca, leaf), "leaf for fake.test builds a chain to the CA only");
        check(SanText(leaf).Contains("fake.test", StringComparison.OrdinalIgnoreCase), "leaf has the DNS SAN");
        check(SanText(ca.GetLeaf("127.0.0.1")).Contains("127.0.0.1"), "leaf for an IP literal has the IP SAN");
        check(!File.Exists(Path.Combine(caDir, "ca.cer")) == false && File.Exists(Path.Combine(caDir, "ca.pfx")), "ca.pfx and ca.cer are persisted");

        // Preamble grammar.
        check(NetRelayPreamble.TryParse("SKYNETRELAY 1 1.2.3.4 443 - s1 99\n", out var pre) && pre!.Port == 443 && pre.Session == "s1" && pre.Pid == 99, "preamble parses");
        check(!NetRelayPreamble.TryParse("SKYNETRELAY 2 1.2.3.4 443 - s1 99\n", out _), "preamble version must be 1");
        check(!NetRelayPreamble.TryParse("SKYNETRELAY 1 - 443 - s1 99\n", out _), "preamble needs ip or host");
        check(!NetRelayPreamble.TryParse("SKYNETRELAY 1 1.2.3.4 0 - s1 99\n", out _), "preamble port range");
        check(NetRelayPreamble.TryParse("SKYNETRELAY 1 1.2.3.4 443 - bad/session 1\n", out var odd) && odd!.Session == null, "bad session becomes none");

        // Fake upstreams.
        using var upstreamCert = SelfSigned("upstream.test");
        using var tlsUpstream = new NetRelayFakeUpstream(upstreamCert, serveHttp: true);
        using var plainUpstream = new NetRelayFakeUpstream(null, serveHttp: true);
        using var rawUpstream = new NetRelayFakeUpstream(null, serveHttp: false);

        var store = new CaptureStore(Path.Combine(root, "Captures"));
        var recorder = new NetRelayRecorder(store);
        using var relay = new NetRelayServer(ca, recorder, new CheckLogger(log), allowPrivateUpstream: true);
        relay.Start(new IPEndPoint(IPAddress.Loopback, 0));
        using var strict = new NetRelayServer(ca, recorder, new CheckLogger(log));
        strict.Start(new IPEndPoint(IPAddress.Loopback, 0));

        // TLS flow: a client that trusts only the relay CA, several requests on one connection.
        var big = new byte[200_000];
        Array.Fill(big, (byte)'x');
        var binary = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        using (var http = Client(relay.Port, tlsUpstream.Port, ca))
        {
            var r1 = await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/hello?x=1");
            check(r1.IsSuccessStatusCode && await r1.Content.ReadAsStringAsync() == "hello", "TLS flow: GET /hello through the relay (client validated the relay CA)");
            var r2 = await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/hello?x=2");
            check(await r2.Content.ReadAsStringAsync() == "hello", "TLS flow: second request on the same connection");
            check(await (await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/chunked")).Content.ReadAsStringAsync() == "abcdefg", "TLS flow: chunked response forwarded");
            var gz = await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/gzip");
            check(gz.Content.Headers.ContentEncoding.Contains("gzip") && Gunzip(await gz.Content.ReadAsByteArrayAsync()) == "gzip text", "TLS flow: gzip response forwarded untouched");
            var login = await http.PostAsync("https://fake.test:" + tlsUpstream.Port + "/login", new StringContent("{\"user\":\"a\",\"pass\":\"b\"}", Encoding.UTF8, "application/json"));
            check(await login.Content.ReadAsStringAsync() == "{\"user\":\"a\",\"pass\":\"b\"}", "TLS flow: POST echoed");
            check((await (await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/big")).Content.ReadAsByteArrayAsync()).Length == big.Length, "TLS flow: 200000 byte body forwarded");
            check((await (await http.GetAsync("https://fake.test:" + tlsUpstream.Port + "/bin")).Content.ReadAsByteArrayAsync()).SequenceEqual(binary), "TLS flow: binary body forwarded");
        }

        // ALPN: a client offering http/1.1 gets it from the relay.
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", tlsUpstream.Port, null, Session, 5)));
            using var ssl = new SslStream(ns, false, (_, cert, _, _) => cert != null && ChainsToCa(ca, new X509Certificate2(cert)));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "alpn.test", ApplicationProtocols = [SslApplicationProtocol.Http11] });
            check(ssl.NegotiatedApplicationProtocol == SslApplicationProtocol.Http11, "TLS flow: ALPN http/1.1 negotiated with the client");
        }

        // Plain flow, including a response that ends with the connection.
        using (var http = Client(relay.Port, plainUpstream.Port, ca))
        {
            check(await http.GetStringAsync("http://fake.test:" + plainUpstream.Port + "/hello") == "hello", "plain flow: GET /hello");
            check(await http.GetStringAsync("http://fake.test:" + plainUpstream.Port + "/untilclose") == "until-close", "plain flow: response without length");
        }

        // Raw (non-HTTP) flow.
        var rawSent = new byte[] { 1, 2, 3, 4, 0xFF, 0x00, (byte)'h', (byte)'i' };
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", rawUpstream.Port, null, Session, 7)));
            await ns.WriteAsync(rawSent);
            var echoed = new byte[rawSent.Length];
            var got = 0;
            while (got < echoed.Length)
            {
                var n = await ns.ReadAsync(echoed.AsMemory(got));
                if (n == 0)
                {
                    break;
                }

                got += n;
            }

            check(echoed.SequenceEqual(rawSent), "raw flow: bytes echoed unchanged");
        }

        // The split ClientHello and split plain checks below are regression guards (the old code already passed them). The two checks that
        // discriminate old from new are the 0x16-then-non-0x03 flow and the stalled start.
        // Split starts: a ClientHello delivered in pieces must still be handled as TLS; a split plain request as plain; a stalled start is closed.
        foreach (var plan in new[] { new[] { 1 }, new[] { 1, 4 }, new[] { 2, 3, 7 } })
        {
            var name = "split" + string.Join("-", plan) + ".test";
            using var raw = new TcpClient { NoDelay = true };
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", tlsUpstream.Port, null, Session, 11)));
            using var ssl = new SslStream(new SplitWriteStream(ns, plan), false, (_, cert, _, _) => cert != null && ChainsToCa(ca, new X509Certificate2(cert)));
            var ok = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = name, ApplicationProtocols = [SslApplicationProtocol.Http11] }, cts.Token);
                ok = true;
            }
            catch (Exception ex)
            {
                log("  split handshake error: " + ex.Message);
            }

            check(ok, "split ClientHello (" + string.Join("+", plan) + (plan.Length == 1 ? " byte at a time" : " byte segments, then the rest") + ") handshakes as TLS");
            if (ok)
            {
                await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET /hello HTTP/1.1\r\nHost: " + name + "\r\nConnection: close\r\n\r\n"));
                var text = await ReadAllTextAsync(ssl);
                check(text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && text.EndsWith("hello", StringComparison.Ordinal), "split ClientHello (" + string.Join("+", plan) + "): request served through the TLS flow");
            }
        }

        using (var raw = new TcpClient { NoDelay = true })
        {
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", plainUpstream.Port, null, Session, 12)));
            foreach (var part in new[] { "G", "ET /hel", "lo HTTP/1.1\r\nHost: split.plain\r\n", "Connection: close\r\n\r\n" })
            {
                await ns.WriteAsync(Encoding.ASCII.GetBytes(part));
                await ns.FlushAsync();
                await Task.Delay(150);
            }

            var text = await ReadAllTextAsync(ns);
            check(text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && text.EndsWith("hello", StringComparison.Ordinal), "split plain HTTP request is handled as plain");
        }

        // 0x16 arrives alone, then a non-0x03 byte: not a TLS record, so the flow is plain/raw and echoed (the old code took the lone 0x16 for TLS and closed).
        using (var raw = new TcpClient { NoDelay = true })
        {
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", rawUpstream.Port, null, "selfcheck-split", 14)));
            await ns.WriteAsync(new byte[] { 0x16 });
            await Task.Delay(300);
            var tail = new byte[] { 0x41, 0x42, 0x43, 0x44, 0x45 };
            await ns.WriteAsync(tail);
            var echoed = new byte[6];
            var have = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                while (have < echoed.Length)
                {
                    var n = await ns.ReadAsync(echoed.AsMemory(have), cts.Token);
                    if (n == 0)
                    {
                        break;
                    }

                    have += n;
                }
            }
            catch (Exception)
            {
            }

            check(have == 6 && echoed[0] == 0x16 && echoed.Skip(1).SequenceEqual(tail), "0x16 then a non-0x03 byte in a later segment is a plain/raw flow (echoed unchanged)");
        }

        var savedTimeout = NetRelayConnection.SniffTimeout;
        NetRelayConnection.SniffTimeout = TimeSpan.FromSeconds(1.5);
        try
        {
            using var raw = new TcpClient { NoDelay = true };
            await raw.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = raw.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", tlsUpstream.Port, null, Session, 13)));
            await ns.WriteAsync(new byte[] { 0x16, 0x03 });
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var closed = await ReadsEofAsync(ns);
            check(closed && watch.Elapsed < TimeSpan.FromSeconds(7), "stalled TLS start (2 bytes, then nothing) is closed at the sniff timeout (" + (int)watch.ElapsedMilliseconds + " ms)");
        }
        finally
        {
            NetRelayConnection.SniffTimeout = savedTimeout;
        }

        // Refusals.
        using (var bad = new TcpClient())
        {
            await bad.ConnectAsync(IPAddress.Loopback, relay.Port);
            var ns = bad.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes("GARBAGE\n"));
            check(await ReadsEofAsync(ns), "no preamble: connection closed");
        }

        using (var refused = new TcpClient())
        {
            await refused.ConnectAsync(IPAddress.Loopback, strict.Port);
            var ns = refused.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", plainUpstream.Port, null, Session, 7)));
            check(await ReadsEofAsync(ns), "loopback upstream refused when private upstreams are not allowed");
        }

        // Records.
        var flowsPath = Path.Combine(root, "Captures", Session, "flows.jsonl");
        List<JsonElement> records = new();
        for (var i = 0; i < 100; i++)
        {
            records = ReadRecords(flowsPath);
            if (records.Count(r => Str(r, "kind") == "close") >= 3 && records.Any(r => Str(r, "note") == "private-upstream-refused"))
            {
                break;
            }

            await Task.Delay(100);
        }

        var open = records.FirstOrDefault(r => Str(r, "kind") == "open" && r.TryGetProperty("tls", out var t) && t.GetBoolean());
        check(open.ValueKind == JsonValueKind.Object && Str(open, "sni") == "fake.test" && Str(open, "upstreamTls") != null, "record: TLS open with sni fake.test and the upstream TLS version");
        check(records.Any(r => Str(r, "kind") == "open" && Str(r, "sni") == "alpn.test" && Str(r, "alpn") == "http/1.1"), "record: open with the negotiated alpn");
        var hello = records.FirstOrDefault(r => Str(r, "kind") == "req" && Str(r, "url") == "/hello?x=1");
        check(hello.ValueKind == JsonValueKind.Object && Str(hello, "method") == "GET" && Str(hello, "host") == "fake.test:" + tlsUpstream.Port && HeaderCount(hello) >= 1, "record: request method, url, Host");
        var helloRes = records.FirstOrDefault(r => Str(r, "kind") == "res" && r.TryGetProperty("reqSeq", out var q) && hello.ValueKind == JsonValueKind.Object && q.GetInt32() == hello.GetProperty("seq").GetInt32());
        check(helloRes.ValueKind == JsonValueKind.Object && helloRes.GetProperty("status").GetInt32() == 200 && Str(helloRes, "body") == "hello" && HeaderValue(helloRes, "X-Test") == "one", "record: response matched to its request, status, body, header");
        check(records.Any(r => Str(r, "kind") == "req" && Str(r, "url") == "/hello?x=2"), "record: second request of the same connection");
        check(records.Any(r => Str(r, "kind") == "res" && Str(r, "body") == "abcdefg" && Str(r, "bodyEnc") == "chunked"), "record: chunked body decoded");
        check(records.Any(r => Str(r, "kind") == "res" && Str(r, "body") == "gzip text" && Str(r, "bodyEnc") == "gzip"), "record: gzip body decoded for display");
        check(records.Any(r => Str(r, "kind") == "req" && Str(r, "method") == "POST" && Str(r, "body") == "{\"user\":\"a\",\"pass\":\"b\"}"), "record: POST body");
        var bigRes = records.FirstOrDefault(r => Str(r, "kind") == "res" && r.TryGetProperty("bodyLen", out var l) && l.GetInt64() == big.Length);
        var bigFile = bigRes.ValueKind == JsonValueKind.Object && bigRes.TryGetProperty("bodyFile", out var bf) ? Path.Combine(root, "Captures", Session, bf.GetString()!.Replace('/', Path.DirectorySeparatorChar)) : null;
        check(bigFile != null && File.Exists(bigFile) && new FileInfo(bigFile).Length == big.Length, "record: 200000 byte body stored in full in the sidecar");
        var binRes = records.FirstOrDefault(r => Str(r, "kind") == "res" && r.TryGetProperty("bodyB64", out var b) && Convert.FromBase64String(b.GetString()!).SequenceEqual(binary));
        check(binRes.ValueKind == JsonValueKind.Object && binRes.TryGetProperty("bodyFile", out _), "record: binary body as base64 plus sidecar");
        check(records.Any(r => Str(r, "kind") == "res" && Str(r, "body") == "until-close"), "record: response ended by close");
        check(records.Any(r => Str(r, "kind") == "open" && r.TryGetProperty("tls", out var t) && !t.GetBoolean()), "record: plain open");
        var rawOut = records.Where(r => Str(r, "kind") == "raw" && Str(r, "dir") == "c2s").SelectMany(r => Convert.FromBase64String(Str(r, "b64")!)).ToArray();
        var rawIn = records.Where(r => Str(r, "kind") == "raw" && Str(r, "dir") == "s2c").SelectMany(r => Convert.FromBase64String(Str(r, "b64")!)).ToArray();
        check(rawOut.SequenceEqual(rawSent) && rawIn.SequenceEqual(rawSent), "record: raw flow kept byte for byte in both directions");
        check(new[] { "127.0.0.1", "10.1.1.1", "::1", "::127.0.0.1", "::ffff:192.168.0.1", "64:ff9b::7f00:1", "2002:c0a8:101::1", "fd00::1", "fe80::1" }.All(a => !NetRelayAddress.IsPublic(System.Net.IPAddress.Parse(a)))
            && new[] { "8.8.8.8", "2606:4700::1111", "64:ff9b::808:808" }.All(a => NetRelayAddress.IsPublic(System.Net.IPAddress.Parse(a))), "address policy: loopback, private, mapped and embedded IPv4 refused, public allowed");
        check(new[] { "con", "NUL.txt", "com1", "abc.", ".", "..", "a/b" }.All(n => !CaptureStore.IsValidSession(n)) && new[] { "gc-2026", "relay-20261201", "a.b_c" }.All(CaptureStore.IsValidSession), "session names: device names, trailing dots and dot-only names refused");
        check(records.Any(r => Str(r, "note") == "private-upstream-refused"), "record: private-upstream-refused");
        var dated = Path.Combine(root, "Captures", "relay-" + DateTime.UtcNow.ToString("yyyyMMdd"), "flows.jsonl");
        check(File.Exists(dated) && ReadRecords(dated).Any(r => Str(r, "note") == "no-preamble"), "record: no-preamble under the dated folder");

        // Ingest and info.
        var line1 = Encoding.UTF8.GetBytes("{\"a\":1}\n");
        var line2 = Encoding.UTF8.GetBytes("{\"a\":2}\n{\"a\":3}");
        check(store.Ingest("ing", "gc", line1) == 204, "ingest: 204");
        check(store.Ingest("ing", "gc", line2) == 204, "ingest: second request appends (missing final newline added)");
        check(store.Ingest("ing", "net", line1) == 204, "ingest: net file");
        check(File.ReadAllText(Path.Combine(root, "Captures", "ing", "gc.jsonl")) == "{\"a\":1}\n{\"a\":2}\n{\"a\":3}\n", "ingest: file content is the appended lines");
        check(store.Ingest("../x", "gc", line1) == 400 && store.Ingest("..", "gc", line1) == 400 && store.Ingest("a b", "gc", line1) == 400, "ingest: bad session names rejected");
        check(store.Ingest("ing", "flows", line1) == 404 && store.Ingest("ing", "other", line1) == 404, "ingest: only gc and net accepted");
        check(store.Ingest("ing", "gc", ReadOnlySpan<byte>.Empty) == 400, "ingest: empty body rejected");
        check(store.Ingest("ing", "gc", new byte[CaptureStore.MaxIngestBytes + 1]) == 413 && CaptureStore.MaxIngestBytes == 64 * 1024 * 1024, "ingest: 64 MiB cap");
        check(store.Ingest("ing", "gc", new byte[5 * 1024 * 1024].Select(_ => (byte)'a').Append((byte)'\n').ToArray()) == 204, "ingest: a 5 MiB record is accepted");
        var info = store.Info("ing");
        var files = (Dictionary<string, object?>)info["files"]!;
        var gcInfo = (Dictionary<string, object?>)files["gc"]!;
        check((long)gcInfo["records"]! == 4 && (long)((Dictionary<string, object?>)files["net"]!)["records"]! == 1 && (long)((Dictionary<string, object?>)files["flows"]!)["records"]! == 0, "info: record counts gc=4 net=1 flows=0");
        var fresh = new CaptureStore(Path.Combine(root, "Captures"));
        check((long)((Dictionary<string, object?>)((Dictionary<string, object?>)fresh.Info("ing")["files"]!)["gc"]!)["records"]! == 4, "info: counts recomputed from disk by a new store");
        check(store.List().Any(s => (string?)s["session"] == "ing") && store.List().Any(s => (string?)s["session"] == Session), "list: sessions listed");
        log("TLS upstream certificate used by the fake upstream: " + upstreamCert.Subject + " (not trusted by the relay clients, not validated by the relay)");
    }

    /// <summary>Writes the first write call in pieces of the planned sizes (then the rest of that call as one piece), flushing and pausing between pieces.</summary>
    private sealed class SplitWriteStream(Stream inner, int[] plan) : Stream
    {
        private bool _done;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_done)
            {
                await inner.WriteAsync(buffer, cancellationToken);
                return;
            }

            _done = true;
            var pos = 0;
            while (pos < buffer.Length)
            {
                // A single-entry plan means one byte at a time for the whole write.
                var take = plan.Length == 1 ? 1 : NextSize(pos, buffer.Length);
                await inner.WriteAsync(buffer.Slice(pos, take), cancellationToken);
                await inner.FlushAsync(cancellationToken);
                if (pos < 12)
{await Task.Delay(30, cancellationToken);}

                pos += take;
            }
        }

        private int _step;

        private int NextSize(int pos, int length)
            => _step < plan.Length ? plan[_step++] : length - pos;

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Flush() => inner.Flush();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static async Task<string> ReadAllTextAsync(Stream stream)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ms = new MemoryStream();
        var buf = new byte[4096];
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token)) > 0)
            {
                ms.Write(buf, 0, n);
            }
        }
        catch (Exception)
        {
        }

        return Encoding.ASCII.GetString(ms.ToArray());
    }

    /// <summary>Relay log lines (including handled connection errors) are shown in the check output.</summary>
    private sealed class CheckLogger(Action<string> log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => log("  relay " + logLevel + ": " + formatter(state, exception) + (exception == null ? string.Empty : " | " + exception));
    }

    internal static HttpClient Client(int relayPort, int upstreamPort, NetRelayCa ca)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(IPAddress.Loopback, relayPort, ct);
                var stream = new NetworkStream(socket, true);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", upstreamPort, null, Session, Environment.ProcessId)), ct);
                return stream;
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [SslApplicationProtocol.Http11],
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None && ChainsToCa(ca, new X509Certificate2(cert)),
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    internal static bool ChainsToCa(NetRelayCa ca, X509Certificate2 cert)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca.CaCertificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(cert);
    }

    private static string SanText(X509Certificate2 cert)
    {
        var ext = cert.Extensions["2.5.29.17"];
        return ext == null ? string.Empty : ext.Format(true);
    }

    internal static X509Certificate2 SelfSigned(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return new X509Certificate2(cert.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    internal static string Gunzip(byte[] data)
    {
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static async Task<bool> ReadsEofAsync(NetworkStream ns)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            return await ns.ReadAsync(new byte[1], cts.Token) == 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    internal static List<JsonElement> ReadRecords(string path)
    {
        var result = new List<JsonElement>();
        if (!File.Exists(path))
        {
            return result;
        }

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length > 0)
            {
                result.Add(JsonDocument.Parse(line).RootElement.Clone());
            }
        }

        return result;
    }

    internal static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int HeaderCount(JsonElement e) => e.TryGetProperty("headers", out var h) ? h.GetArrayLength() : 0;

    internal static string? HeaderValue(JsonElement e, string name)
    {
        if (!e.TryGetProperty("headers", out var h))
        {
            return null;
        }

        foreach (var pair in h.EnumerateArray())
        {
            if (string.Equals(pair[0].GetString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return pair[1].GetString();
            }
        }

        return null;
    }
}
