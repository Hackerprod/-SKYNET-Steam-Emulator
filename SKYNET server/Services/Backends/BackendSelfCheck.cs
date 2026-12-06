using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Captures;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// <c>--verify-backends</c>: host patterns, the catalog, the host functions, and a sample module (plain TypeScript on the raw host functions) answering
/// through the relay in-process against a fake HTTPS upstream: emulated, forwarded and failing requests, hot reload, storage, upgrades, large bodies and the recorded markers.
/// Temporary data folder, loopback only.
/// </summary>
public static partial class BackendSelfCheck
{
    private const string SampleMain = """
        let calls = 0;

        function header(name: string): string {
            const r = beReq();
            let i = 0;
            while (i < r.headers.length) {
                const h = r.headers[i];
                if (h[0].toLowerCase() === name) {
                    return h[1];
                }
                i = i + 1;
            }
            return "";
        }

        function json(status: number, value: any): void {
            beRespond(status, [["Content-Type", "application/json"]], new TextEncoder().encode(JSON.stringify(value)));
        }

        function badJson(): boolean {
            try {
                JSON.parse("{bad");
                return false;
            } catch (e) {
                return true;
            }
        }

        export async function handle(): Promise<boolean> {
            calls = calls + 1;
            const r = beReq();
            const p = r.path;
            if (p === "/idle") {
                beRespond(200, [["Content-Type", "application/json"], ["X-Skynet-Idle", "1"]], new TextEncoder().encode("{}"));
                return true;
            }
            if (p === "/hello") {
                json(200, { hello: "one", session: r.session, ip: r.clientIp, pid: r.pid, host: r.host, query: r.query, tls: r.tls });
                return true;
            }
            if (p === "/echo") {
                const body = JSON.parse(beReqText());
                json(200, { n: body.n, isOne: body.n === 1, x: header("x-test"), len: beReqBody().length, method: r.method });
                return true;
            }
            if (p === "/count") {
                const doc = beDbGet("c", "n");
                let n = 1;
                if (doc != null) {
                    n = doc.v + 1;
                }
                beDbPut("c", "n", { v: n });
                json(200, { n: n, calls: calls });
                return true;
            }
            if (p === "/list") {
                beDbPut("l", "a1", { x: 1 });
                beDbPut("l", "a2", { x: 2 });
                beDbPut("l", "b1", { x: 3 });
                const rows = beDbList("l", "a", 10);
                json(200, { count: rows.length, first: rows[0].id, x: rows[0].value.x, deleted: beDbDelete("l", "b1"), missing: beDbGet("l", "b1") == null });
                return true;
            }
            if (p === "/boom") {
                throw new Error("boom");
            }
            if (p === "/hostboom") {
                beFixtureBytes("missing.bin");
                beLog("info", "after-failure");
                json(200, { reached: true });
                return true;
            }
            if (p === "/hostcatch") {
                try {
                    beFixtureBytes("missing.bin");
                    json(200, { caught: false });
                } catch (e) {
                    const err: any = e;
                    json(200, { caught: true, name: err.name, message: err.message });
                }
                return true;
            }
            if (p === "/badinput") {
                const rsa = beRsaEncrypt("not a pem", new TextEncoder().encode("x"), "pkcs1");
                json(200, {
                    json: badJson(),
                    b64: beBase64Decode("!!!") == null,
                    hex: beHexDecode("zz") == null,
                    utf8: beUtf8Decode(beHexDecode("c328")) == null,
                    rsa: rsa == null,
                    text: beReqText() == null,
                    reached: true
                });
                return true;
            }
            if (p === "/bomb") {
                const t = beReqText();
                json(200, { text: t == null, len: t == null ? 0 : t.length, reached: true });
                return true;
            }
            if (p === "/wrongtype") {
                const n: any = 5;
                beUtf8Decode(n);
                beLog("info", "after-wrongtype");
                json(200, { reached: true });
                return true;
            }
            if (p === "/pass") {
                beFallthrough();
                return true;
            }
            if (p === "/nocontent") {
                beRespond(204, [], null);
                return true;
            }
            if (p === "/headbody") {
                beRespond(200, [["Content-Type", "text/plain"]], new TextEncoder().encode("headbody"));
                return true;
            }
            if (p === "/crypto") {
                const key = new TextEncoder().encode("Jefe");
                const data = new TextEncoder().encode("what do ya want for nothing?");
                json(200, {
                    sha: beHexEncode(beSha256(new TextEncoder().encode("abc"))),
                    hmac: beHexEncode(beHmacSha256(key, data)),
                    b64u: beBase64Encode(beHexDecode("fbff"), true),
                    b64: beBase64Encode(beHexDecode("fbff"), false),
                    back: beHexEncode(beBase64Decode("-_8")),
                    rnd: beRandomBytes(16).length,
                    text: beUtf8Decode(new TextEncoder().encode("héllo"))
                });
                return true;
            }
            if (p === "/rsa") {
                const b = JSON.parse(beReqText());
                json(200, { ct: beBase64Encode(beRsaEncrypt(b.pem, new TextEncoder().encode("secret"), b.padding), false) });
                return true;
            }
            if (p === "/fixture") {
                if (beFixtureExists("hello.txt")) {
                    beRespond(200, [["Content-Type", "text/plain"]], beFixtureBytes("hello.txt"));
                }
                return true;
            }
            if (p === "/escape") {
                beRespond(200, [], beFixtureBytes("../backend.json"));
                return true;
            }
            if (p === "/ints") {
                const o = JSON.parse("{\"a\":1101,\"c\":1.5}");
                json(200, { a: o.a === 1101, c: o.c === 1.5 });
                return true;
            }
            return false;
        }
        """;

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

        var root = Path.Combine(Path.GetTempPath(), "skynet-backends-check-" + Guid.NewGuid().ToString("N"));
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

        log(failures == 0 ? "backends self-check: OK" : "backends self-check: " + failures + " failure(s)");
        return failures == 0;
    }

    private sealed class Factory(string path) : IDbContextFactory<BackendsDbContext>
    {
        public BackendsDbContext CreateDbContext() => new(new DbContextOptionsBuilder<BackendsDbContext>().UseSqlite("Data Source=" + path).Options);
    }

    internal static void Module(string backends, string id, string manifest, string main)
    {
        var folder = Path.Combine(backends, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "backend.json"), manifest);
        File.WriteAllText(Path.Combine(folder, "main.ts"), main);
    }

    private static async Task RunAsync(string root, Action<bool, string> check, Action<string> log)
    {
        // Host patterns.
        check(BackendHostPattern.Matches("api.x.test", "API.x.test") && !BackendHostPattern.Matches("api.x.test", "api.x.test.evil"), "pattern: exact name, case-insensitive");
        check(BackendHostPattern.Matches("*.x.test", "a.x.test") && BackendHostPattern.Matches("*.x.test", "a.b.x.test") && !BackendHostPattern.Matches("*.x.test", "x.test") && !BackendHostPattern.Matches("*.x.test", "ax.test"), "pattern: *.suffix needs at least one more label");
        check(BackendHostPattern.IsValid("*.x.test") && !BackendHostPattern.IsValid("x.test:443") && !BackendHostPattern.IsValid("*.") && !BackendHostPattern.IsValid("a b"), "pattern: grammar rejects ports and spaces");

        // Catalog: sample module, a broken one, a disabled one, a duplicate host, a bad manifest and an ignored folder.
        var backends = Path.Combine(root, "Backends");
        Module(backends, "sample", "{\"id\":\"sample\",\"name\":\"Sample\",\"enabled\":true,\"appIds\":[4242],\"hosts\":[\"api.selftest.test\",\"*.wild.selftest.test\"]}", SampleMain);
        Directory.CreateDirectory(Path.Combine(backends, "sample", "fixtures"));
        File.WriteAllText(Path.Combine(backends, "sample", "fixtures", "hello.txt"), "fixture text");
        Module(backends, "broken", "{\"id\":\"broken\",\"name\":\"Broken\",\"hosts\":[\"broken2.selftest.test\"]}", "export async function handle(: {");
        Module(backends, "off", "{\"id\":\"off\",\"enabled\":false,\"hosts\":[\"off.selftest.test\"]}", SampleMain);
        Module(backends, "zdup", "{\"id\":\"zdup\",\"hosts\":[\"api.selftest.test\"]}", SampleMain);
        Module(backends, "badjson", "{ not json", SampleMain);
        Module(backends, "_hidden", "{\"id\":\"_hidden\",\"hosts\":[\"hidden.selftest.test\"]}", SampleMain);

        var catalog = new BackendCatalog(backends);
        check(catalog.List().Select(d => d.Id).SequenceEqual(["badjson", "broken", "off", "sample", "zdup"]), "catalog: folders with backend.json listed, _folders ignored");
        check(catalog.FindByHost("api.selftest.test")?.Id == "sample" && catalog.FindByHost("x.wild.selftest.test")?.Id == "sample" && catalog.FindByHost("wild.selftest.test") == null, "catalog: exact and wildcard lookup");
        check(catalog.FindByHost("off.selftest.test") == null && catalog.Find("off")!.Enabled == false, "catalog: a disabled module claims nothing");
        check(catalog.Find("zdup")!.Conflicts.Count == 1 && catalog.FindByHost("api.selftest.test")!.Id == "sample", "catalog: a host owned twice stays with the smaller id, the other module shows a conflict");
        check(catalog.Find("badjson")!.Error != null && catalog.ForApp(4242).Select(d => d.Id).SequenceEqual(["sample"]), "catalog: a bad manifest is an error entry; for-app lists claiming modules only");

        // Steam encrypted app ticket identity: decoder, key provisioning, manifest flag, host functions.
        TicketChecks(root, check);

        // Host functions are the declared ones.
        var declared = Path.Combine(BackendCatalog.ResolveRoot(AppContext.BaseDirectory), "runtime-globals.d.ts");
        if (File.Exists(declared))
        {
            var names = Regex.Matches(File.ReadAllText(declared), @"function (be\w+)\(").Select(m => m.Groups[1].Value).OrderBy(n => n, StringComparer.Ordinal).ToList();
            check(names.SequenceEqual(BackendHostFunctions.Names.OrderBy(n => n, StringComparer.Ordinal)), "host functions: runtime-globals.d.ts declares exactly the " + BackendHostFunctions.Names.Count + " registered functions");
        }
        else
        {
            log("SKIP host functions: no runtime-globals.d.ts next to the server");
        }

        // Runtime, store and router.
        var dbPath = Path.Combine(root, "backends.db");
        var factory = new Factory(dbPath);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureBackendsCurrent(db);
        }

        var logger = new CheckLogger(log);
        var trace = new BackendTraceService();
        var docs = new BackendDocumentStore(factory);
        var runtimes = new BackendRuntimeCache(catalog, docs, trace, new CheckLogger<BackendRuntimeCache>(log));
        var registry = new BackendWebSocketRegistry();
        var webSockets = new BackendWebSocketHost(catalog, runtimes, registry, trace, new WebSocketLimits(), new CheckLogger<BackendWebSocketHost>(log));
        var router = new BackendRouter(catalog, runtimes, trace, webSockets, new CheckLogger<BackendRouter>(log));

        // Real modules of the repository (and the framework's own self-test module) must compile in the VM.
        var realRoot = BackendCatalog.ResolveRoot(AppContext.BaseDirectory);
        var realCatalog = new BackendCatalog(realRoot);
        var compiled = 0;
        foreach (var definition in realCatalog.List().Where(d => d.Claims))
        {
            var state = runtimes.Ensure(definition);
            check(state.Loaded, "module '" + definition.Id + "' compiles in the VM" + (state.Error == null ? string.Empty : ": " + state.Error));
            compiled++;
        }

        // A disabled module of the repository claims no host, and its sources still compile (it is switched on by its manifest only).
        foreach (var definition in realCatalog.List().Where(d => !d.Enabled && d.Error == null && File.Exists(d.MainScriptPath)))
        {
            check(definition.Hosts.All(h => realCatalog.FindByHost(h)?.Id != definition.Id), "module '" + definition.Id + "' is disabled and claims no host");
            var state = runtimes.Ensure(definition with { Enabled = true });
            check(state.Loaded, "disabled module '" + definition.Id + "' compiles in the VM" + (state.Error == null ? string.Empty : ": " + state.Error));
            compiled++;
        }

        var selftestFolder = Path.Combine(realRoot, "_selftest");
        if (File.Exists(Path.Combine(selftestFolder, "main.ts")))
        {
            var state = runtimes.Ensure(new BackendDefinition("_selftest", "_selftest", true, [], ["api.selftest.test"], selftestFolder, null, []));
            check(state.Loaded, "module '_selftest' compiles in the VM" + (state.Error == null ? string.Empty : ": " + state.Error));
            compiled++;
        }

        if (compiled == 0)
        {
            log("SKIP no module of the repository to compile");
        }

        // A module whose top-level code throws leaves an unusable runtime: the call fails with the original error, the runtime is discarded, and edited sources run again.
        {
            var failFolder = Path.Combine(root, "initfail", "failing");
            Directory.CreateDirectory(failFolder);
            var failMain = Path.Combine(failFolder, "main.ts");
            File.WriteAllText(failMain, "const config: any = null;\nconfig.name;\nexport function handle(): number {\n    return 1;\n}\n");
            File.SetLastWriteTimeUtc(failMain, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));
            var failing = new BackendDefinition("failing", "failing", true, [], ["api.failing.test"], failFolder, null, []);
            var failRequest = new BackendRequest("GET", "api.failing.test", "/", "", new List<string[]>(), Array.Empty<byte>(), "s", "127.0.0.1", 1, true);
            Exception? firstFailure = null;
            try { runtimes.Invoke(failing, failRequest); } catch (Exception ex) { firstFailure = ex; }
            check(firstFailure != null && firstFailure is not TypeSharp.VM.Interpreter.TypeSharpModuleInitializationException && !runtimes.Holds("failing"),
                "init failure: the first call fails with the original script error and the runtime is discarded" + (firstFailure == null ? string.Empty : " (" + firstFailure.Message + ")"));
            Exception? secondFailure = null;
            try { runtimes.Invoke(failing, failRequest); } catch (Exception ex) { secondFailure = ex; }
            check(secondFailure != null && !runtimes.Holds("failing"), "init failure: inside the backoff the same sources are not rebuilt");
            File.WriteAllText(failMain, "export function handle(): boolean {\n    return true;\n}\n\nexport function other(): number { return 2; }\n");
            File.SetLastWriteTimeUtc(failMain, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));
            Exception? afterEdit = null;
            try { runtimes.Invoke(failing, failRequest); } catch (Exception ex) { afterEdit = ex; }
            check(afterEdit == null && runtimes.Holds("failing"), "init failure: edited sources run again without a restart" + (afterEdit == null ? string.Empty : " (" + afterEdit.Message + ")"));
            Exception? healthyAgain = null;
            try { runtimes.Invoke(failing, failRequest); } catch (Exception ex) { healthyAgain = ex; }
            check(healthyAgain == null && runtimes.Holds("failing"), "init failure: without a failure the runtime is kept between calls");
            try { Directory.Delete(Path.Combine(root, "initfail"), recursive: true); } catch { /* best effort */ }
        }

        var caDir = Path.Combine(root, "NetRelay");
        using var ca = new NetRelayCa(caDir);
        using var upstreamCert = NetRelaySelfCheck.SelfSigned("upstream.test");
        using var upstream = new NetRelayFakeUpstream(upstreamCert, serveHttp: true);
        var store = new CaptureStore(Path.Combine(root, "Captures"));
        var recorder = new NetRelayRecorder(store);
        using var relay = new NetRelayServer(ca, recorder, logger, allowPrivateUpstream: true, backends: router);
        relay.Start(new IPEndPoint(IPAddress.Loopback, 0));
        var session = NetRelaySelfCheck.Session;
        string Url(string host, string path) => "https://" + host + ":" + upstream.Port + path;

        // Claimed host: answered by the module, upstream untouched.
        using var http = NetRelaySelfCheck.Client(relay.Port, upstream.Port, ca);
        var hello = await http.GetAsync(Url("api.selftest.test", "/hello?x=1"));
        var helloJson = JsonDocument.Parse(await hello.Content.ReadAsStringAsync()).RootElement;
        check(hello.IsSuccessStatusCode && helloJson.GetProperty("hello").GetString() == "one" && upstream.RequestCount == 0, "claimed host: answered by the module, upstream saw 0 requests");
        check(helloJson.GetProperty("session").GetString() == session && helloJson.GetProperty("ip").GetString() == "127.0.0.1" && helloJson.GetProperty("pid").GetInt32() == Environment.ProcessId
            && helloJson.GetProperty("host").GetString() == "api.selftest.test" && helloJson.GetProperty("query").GetString() == "x=1" && helloJson.GetProperty("tls").GetBoolean(), "claimed host: request carries session, client ip, pid, host, query, tls");
        // A client that sends no SNI (Mono's TLS): the host of the hook's preamble claims the connection, the module answers.
        {
            var requestsBefore = upstream.RequestCount;
            using var rawSocket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await rawSocket.ConnectAsync(IPAddress.Loopback, relay.Port);
            using var rawNet = new NetworkStream(rawSocket, false);
            await rawNet.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", upstream.Port, "api.selftest.test", session, Environment.ProcessId)));
            using var noSni = new SslStream(rawNet, false, (_, cert, _, _) => cert != null && NetRelaySelfCheck.ChainsToCa(ca, new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)));
            await noSni.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "127.0.0.1" });   // an IP literal: no SNI extension
            await noSni.WriteAsync(Encoding.ASCII.GetBytes("GET /hello?nosni=1 HTTP/1.1\r\nHost: api.selftest.test\r\nConnection: close\r\n\r\n"));
            var text = string.Empty;
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                var chunk = new byte[4096];
                try { while (!text.Contains("\"hello\":\"one\"", StringComparison.Ordinal)) { var n = await noSni.ReadAsync(chunk, limit.Token); if (n == 0) break; text += Encoding.ASCII.GetString(chunk, 0, n); } }
                catch (OperationCanceledException) { }
            }
            check(text.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && text.Contains("\"hello\":\"one\"") && upstream.RequestCount == requestsBefore, "claimed host: a TLS client without SNI is claimed by the preamble host and answered by the module (" + text.Replace(((char)13).ToString(), "").Replace(((char)10).ToString(), "|") + ", upstream " + upstream.RequestCount + "/" + requestsBefore + ")");
        }
        check(hello.Headers.Date != null && hello.Content.Headers.ContentLength > 0 && hello.Content.Headers.ContentType?.MediaType == "application/json", "response framing: Date, Content-Length and the module's Content-Type");

        // Unclaimed host: transparent forward.
        var plain = await http.GetStringAsync(Url("fake.test", "/hello"));
        check(plain == "hello" && upstream.RequestCount == 1, "unclaimed host: forwarded unchanged to the upstream");

        // Forward from a claimed host: the module does not answer.
        var pass = await http.GetAsync(Url("api.selftest.test", "/pass"));
        check(pass.StatusCode == HttpStatusCode.NotFound && upstream.RequestCount == 2, "claimed host: fallthrough reaches the upstream and its answer is relayed");
        var unknown = await http.GetStringAsync(Url("api.selftest.test", "/hello-upstream"));
        check(unknown == "hello" && upstream.RequestCount == 3, "claimed host: a path the module does not know is forwarded (upstream connection reused)");

        // Bodies and methods.
        var echo = await http.PostAsync(Url("api.selftest.test", "/echo"), Json("{\"n\":1}", ("X-Test", "abc")));
        var echoJson = JsonDocument.Parse(await echo.Content.ReadAsStringAsync()).RootElement;
        check(echoJson.GetProperty("isOne").GetBoolean() && echoJson.GetProperty("x").GetString() == "abc" && echoJson.GetProperty("len").GetInt32() == 7 && echoJson.GetProperty("method").GetString() == "POST", "echo: JSON body parsed, integer === literal, header read");
        using var gzipBody = new ByteArrayContent(Gzip("{\"n\":1}"));
        gzipBody.Headers.ContentEncoding.Add("gzip");
        var gzipEcho = JsonDocument.Parse(await (await http.PostAsync(Url("api.selftest.test", "/echo"), gzipBody)).Content.ReadAsStringAsync()).RootElement;
        check(gzipEcho.GetProperty("isOne").GetBoolean(), "request body: gzip decoded for the module");
        var chunkedEcho = JsonDocument.Parse(await (await http.PostAsync(Url("api.selftest.test", "/echo"), new ChunkedContent("{\"n\":1}"))).Content.ReadAsStringAsync()).RootElement;
        check(chunkedEcho.GetProperty("isOne").GetBoolean() && chunkedEcho.GetProperty("len").GetInt32() == 7, "request body: chunked body de-chunked for the module");
        var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, Url("api.selftest.test", "/headbody")));
        check(head.StatusCode == HttpStatusCode.OK && head.Content.Headers.ContentLength == 8 && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD: Content-Length of the body, no body sent");
        var empty = await http.GetAsync(Url("api.selftest.test", "/nocontent"));
        check(empty.StatusCode == HttpStatusCode.NoContent && (await empty.Content.ReadAsByteArrayAsync()).Length == 0 && empty.Content.Headers.ContentLength is null or 0, "204: no body");
        var ints = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/ints"))).RootElement;
        check(ints.GetProperty("a").GetBoolean() && ints.GetProperty("c").GetBoolean(), "JSON numbers: integers compare === to literals, fractions to fractions");
        check(await http.GetStringAsync(Url("api.selftest.test", "/fixture")) == "fixture text", "fixture: bytes read from the module's fixtures folder");

        // Crypto and data vectors through the module.
        var crypto = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/crypto"))).RootElement;
        check(crypto.GetProperty("sha").GetString() == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "crypto: SHA-256 of abc");
        check(crypto.GetProperty("hmac").GetString() == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843", "crypto: HMAC-SHA256 RFC 4231 case 2");
        check(crypto.GetProperty("b64u").GetString() == "-_8" && crypto.GetProperty("b64").GetString() == "+/8=" && crypto.GetProperty("back").GetString() == "fbff", "data: base64 url-safe without padding, standard with padding, decode of both");
        check(crypto.GetProperty("rnd").GetInt32() == 16 && crypto.GetProperty("text").GetString() == "héllo", "data: random bytes length, UTF-8 round trip");
        using (var rsa = RSA.Create(2048))
        {
            foreach (var (padding, mode) in new[] { ("pkcs1", RSAEncryptionPadding.Pkcs1), ("oaep", RSAEncryptionPadding.OaepSHA1) })
            {
                var request = JsonSerializer.Serialize(new { pem = rsa.ExportSubjectPublicKeyInfoPem(), padding });
                var ct = JsonDocument.Parse(await (await http.PostAsync(Url("api.selftest.test", "/rsa"), Json(request))).Content.ReadAsStringAsync()).RootElement.GetProperty("ct").GetString()!;
                check(Encoding.UTF8.GetString(rsa.Decrypt(Convert.FromBase64String(ct), mode)) == "secret", "crypto: RSA " + padding + " ciphertext decrypts with the private key");
            }
        }

        // Keep-alive, several connections, pipelining, Expect.
        using (var ka = NetRelaySelfCheck.Client(relay.Port, upstream.Port, ca))
        {
            for (var i = 0; i < 3; i++)
            {
                await ka.GetStringAsync(Url("ka.wild.selftest.test", "/hello"));
            }
        }

        using (var second = NetRelaySelfCheck.Client(relay.Port, upstream.Port, ca))
        {
            await second.GetStringAsync(Url("ka.wild.selftest.test", "/hello"));
        }

        await using (var raw = await OpenRawAsync(relay.Port, upstream.Port, "api.selftest.test", ca))
        {
            await raw.WriteAsync(Encoding.ASCII.GetBytes("GET /hello?a=1 HTTP/1.1\r\nHost: api.selftest.test\r\n\r\nGET /hello?a=2 HTTP/1.1\r\nHost: api.selftest.test\r\n\r\n"));
            var text = await ReadUntilAsync(raw, t => Regex.Matches(t, "HTTP/1.1 200").Count == 2 && t.TrimEnd().EndsWith('}'));
            check(Regex.Matches(text, "\"query\":\"a=").Count == 2 && text.IndexOf("a=1", StringComparison.Ordinal) < text.IndexOf("a=2", StringComparison.Ordinal), "pipelining: two requests in one write are answered in order");
        }

        await using (var raw = await OpenRawAsync(relay.Port, upstream.Port, "api.selftest.test", ca))
        {
            await raw.WriteAsync(Encoding.ASCII.GetBytes("POST /echo HTTP/1.1\r\nHost: api.selftest.test\r\nExpect: 100-continue\r\nContent-Length: 7\r\n\r\n"));
            var interim = await ReadUntilAsync(raw, t => t.Contains("100 Continue\r\n\r\n"));
            await raw.WriteAsync(Encoding.ASCII.GetBytes("{\"n\":1}"));
            var final = await ReadUntilAsync(raw, t => t.TrimEnd().EndsWith('}'));
            check(interim.StartsWith("HTTP/1.1 100 Continue") && final.Contains("HTTP/1.1 200") && final.Contains("\"isOne\":true"), "Expect: 100-continue answered by the relay before the module runs");
        }

        var before = upstream.RequestCount;
        await using (var raw = await OpenRawAsync(relay.Port, upstream.Port, "api.selftest.test", ca))
        {
            await raw.WriteAsync(Encoding.ASCII.GetBytes("POST /login HTTP/1.1\r\nHost: api.selftest.test\r\nExpect: 100-continue\r\nContent-Length: 4\r\n\r\n"));
            await ReadUntilAsync(raw, t => t.Contains("100 Continue\r\n\r\n"));
            await raw.WriteAsync(Encoding.ASCII.GetBytes("abcd"));
            var final = await ReadUntilAsync(raw, t => t.EndsWith("abcd"));
            check(upstream.RequestCount == before + 1 && Regex.Matches(final, "100 Continue").Count == 0 && final.Contains("HTTP/1.1 200"), "Expect: 100-continue on a forwarded request: one interim answer, the upstream's own is skipped");
        }

        // Conflicting framing is never interpreted by the module path: it goes to the transparent pumps untouched.
        before = upstream.RequestCount;
        await using (var raw = await OpenRawAsync(relay.Port, upstream.Port, "api.selftest.test", ca))
        {
            await raw.WriteAsync(Encoding.ASCII.GetBytes("POST /hello HTTP/1.1\r\nHost: api.selftest.test\r\nContent-Length: 4\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n"));
            var smuggled = await ReadUntilAsync(raw, t => t.Contains("HTTP/1.1 "));
            check(upstream.RequestCount == before + 1 && smuggled.Contains("HTTP/1.1 200"), "request with Content-Length and Transfer-Encoding: handed to the transparent path, not answered by the module");
        }

        var foreign = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        foreign.Request.Method = "DELETE";
        foreign.Request.Host = new Microsoft.AspNetCore.Http.HostString("server.test", 5000);
        foreign.Request.Headers.Origin = "http://evil.test";
        check(!CaptureBrowserEndpoints.IsAdmin(foreign.Request, null!), "admin endpoints: a state-changing request from a foreign Origin is refused before the session is looked at");

        // WebSocket upgrade: forwarded transparently, first frame behind the 101 head arrives, then both directions work.
        await using (var raw = await OpenRawAsync(relay.Port, upstream.Port, "ws.wild.selftest.test", ca))
        {
            before = upstream.RequestCount;
            await raw.WriteAsync(Encoding.ASCII.GetBytes("GET /ws HTTP/1.1\r\nHost: ws.wild.selftest.test\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"));
            var head101 = await ReadUntilAsync(raw, t => t.Contains("\r\n\r\nWS1"));
            await raw.WriteAsync(Encoding.ASCII.GetBytes("ping"));
            var pong = await ReadUntilAsync(raw, t => t.Contains("ping"));
            check(head101.StartsWith("HTTP/1.1 101") && upstream.RequestCount == before + 1 && pong.Contains("ping"), "websocket: upgrade forwarded, frame behind the 101 head delivered, bytes flow both ways");
        }

        // Large bodies: over the cap the connection is handed to the transparent pumps (no 413, nothing dropped).
        var cap = NetRelayBackendConnection.BodyCap;
        var bigRequest = new byte[cap + 100];
        Array.Fill(bigRequest, (byte)'q');
        using (var big = NetRelaySelfCheck.Client(relay.Port, upstream.Port, ca))
        {
            before = upstream.RequestCount;
            var echoed = await big.PostAsync(Url("api.selftest.test", "/login"), new ByteArrayContent(bigRequest));
            check(echoed.IsSuccessStatusCode && (await echoed.Content.ReadAsByteArrayAsync()).Length == bigRequest.Length && upstream.RequestCount == before + 1, "large request: " + bigRequest.Length + " bytes forwarded, echoed back in full, no 413");
        }

        using (var huge = NetRelaySelfCheck.Client(relay.Port, upstream.Port, ca))
        {
            var response = await huge.GetAsync(Url("api.selftest.test", "/huge"));
            check((await response.Content.ReadAsByteArrayAsync()).Length == cap + 1000, "large response: " + (cap + 1000) + " bytes relayed in full");
        }

        // Failures: exception, host-function failure, build error; the host stays claimed and the runtime stays usable.
        var boom = await http.GetAsync(Url("api.selftest.test", "/boom"));
        var boomBody = await boom.Content.ReadAsStringAsync();
        check(boom.StatusCode == HttpStatusCode.InternalServerError && boomBody == "{\"error\":\"backend module error\",\"module\":\"sample\"}", "handler exception: 500 JSON, not forwarded");
        check(trace.GetSince(0).Any(e => e.Kind == "error" && e.Path == "/boom") && router.Claims("api.selftest.test"), "handler exception: logged in the trace, host still claimed");
        var hostBoom = await http.GetAsync(Url("api.selftest.test", "/hostboom"));
        check(hostBoom.StatusCode == HttpStatusCode.InternalServerError && !trace.GetSince(0).Any(e => e.Kind == "log:info" && e.Detail == "after-failure") && trace.GetSince(0).Any(e => e.Kind == "error" && e.Detail.Contains("host function failed")), "environment fault (missing fixture file): the function throws the recoverable error, the uncaught handler ends in 500, the cause is traced");
        var hostCatch = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/hostcatch"))).RootElement;
        check(hostCatch.GetProperty("caught").GetBoolean() && hostCatch.GetProperty("name").GetString() == "Error" && hostCatch.GetProperty("message").GetString() == "Host function failed", "environment fault caught by the script: Error(\"Host function failed\"), the request is answered 200");
        var wrongType = await http.GetAsync(Url("api.selftest.test", "/wrongtype"));
        check(wrongType.StatusCode == HttpStatusCode.InternalServerError && !trace.GetSince(0).Any(e => e.Kind == "log:info" && e.Detail == "after-wrongtype"), "host bug (argument of the wrong type): not catchable, the handler ends, request answered 500");
        var gzipBad = new ByteArrayContent(Encoding.UTF8.GetBytes("not gzip data"));
        gzipBad.Headers.ContentEncoding.Add("gzip");
        var badInput = await http.PostAsync(Url("api.selftest.test", "/badinput"), gzipBad);
        var badInputJson = JsonDocument.Parse(await badInput.Content.ReadAsStringAsync()).RootElement;
        check(badInput.StatusCode == HttpStatusCode.OK && badInputJson.EnumerateObject().All(p => p.Value.GetBoolean()), "invalid input (JSON, base64, hex, UTF-8, RSA key, corrupt gzip body): the functions return null, the handler answers itself (200, not 500)");
        var escape = await http.GetAsync(Url("api.selftest.test", "/escape"));
        check(escape.StatusCode == HttpStatusCode.InternalServerError, "fixture path with '..' is refused");
        check((await http.GetStringAsync(Url("api.selftest.test", "/hello"))).Contains("\"hello\":\"one\""), "after failures the module answers again");
        var brokenResponse = await http.GetAsync(Url("broken2.selftest.test", "/hello"));
        check(brokenResponse.StatusCode == HttpStatusCode.InternalServerError && router.Claims("broken2.selftest.test"), "module that fails to build: 500, host stays claimed");
        check(runtimes.Ensure(catalog.Find("sample")!).Loaded && !runtimes.Ensure(catalog.Find("broken")!).Loaded, "runtime state: sample loaded, broken module reports its build error");

        // Storage persists across a hot reload; module-level script state does not.
        var count1 = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/count"))).RootElement;
        var count2 = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/count"))).RootElement;
        var callsBefore = count2.GetProperty("calls").GetInt32();
        var mainPath = Path.Combine(backends, "sample", "main.ts");
        File.WriteAllText(mainPath, File.ReadAllText(mainPath).Replace("hello: \"one\"", "hello: \"three\""));
        File.SetLastWriteTimeUtc(mainPath, DateTime.UtcNow.AddSeconds(5));
        var count3 = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/count"))).RootElement;
        check(count2.GetProperty("n").GetInt32() == count1.GetProperty("n").GetInt32() + 1 && count3.GetProperty("n").GetInt32() == count2.GetProperty("n").GetInt32() + 1
            && count3.GetProperty("calls").GetInt32() == 1 && callsBefore > 1, "hot reload: counter continues from storage, module variable restarted");
        check((await http.GetStringAsync(Url("api.selftest.test", "/hello"))).Contains("\"hello\":\"three\""), "hot reload: the edited module answers the next request");
        var list = JsonDocument.Parse(await http.GetStringAsync(Url("api.selftest.test", "/list"))).RootElement;
        check(list.GetProperty("count").GetInt32() == 2 && list.GetProperty("first").GetString() == "a1" && list.GetProperty("x").GetInt32() == 1 && list.GetProperty("deleted").GetBoolean() && list.GetProperty("missing").GetBoolean(), "storage: prefix list ordered by id, delete, get after delete");
        docs.Put("other", "c", "n", "{\"v\":99}");
        check(docs.Count("sample") >= 3 && docs.Get("other", "c", "n") == "{\"v\":99}", "storage: rows exist in backends.db, keyed per module");
        check(docs.DeleteModule("sample") >= 3 && docs.Count("sample") == 0 && docs.Get("other", "c", "n") != null, "storage: deleting a module's data leaves other modules alone");

        // Idle answers: a run of them is recorded once and counted, and the marker header never reaches the client.
        var idleHeaderSeen = false;
        for (var i = 0; i < 6; i++)
        {
            using var idleResponse = await http.GetAsync(Url("api.selftest.test", "/idle"));
            idleHeaderSeen |= idleResponse.Headers.Contains("X-Skynet-Idle");
        }

        check(!idleHeaderSeen, "idle: the marker header is stripped before the client sees the answer");

        // Records.
        var flows = Path.Combine(root, "Captures", session, "flows.jsonl");
        List<JsonElement> records = [];
        for (var i = 0; i < 100; i++)
        {
            records = NetRelaySelfCheck.ReadRecords(flows);
            if (records.Count(r => NetRelaySelfCheck.Str(r, "note") == "backend-demoted") == 4)
            {
                break;
            }

            await Task.Delay(100);
        }

        string? Mode(string kind, string url)
        {
            var record = records.FirstOrDefault(r => NetRelaySelfCheck.Str(r, "kind") == kind && NetRelaySelfCheck.Str(r, "url") == url);
            return record.ValueKind == JsonValueKind.Object && record.TryGetProperty("backend", out var b) ? b.GetProperty("module").GetString() + ":" + b.GetProperty("mode").GetString() : null;
        }

        check(records.Count(r => NetRelaySelfCheck.Str(r, "kind") == "req" && NetRelaySelfCheck.Str(r, "url") == "/idle") <= 3, "idle: a run of identical idle exchanges is recorded once, not six times");
        var helloReq = records.First(r => NetRelaySelfCheck.Str(r, "kind") == "req" && NetRelaySelfCheck.Str(r, "url") == "/hello?x=1");
        var helloRes = records.First(r => NetRelaySelfCheck.Str(r, "kind") == "res" && r.TryGetProperty("reqSeq", out var q) && q.GetInt32() == helloReq.GetProperty("seq").GetInt32());
        check(Mode("req", "/hello?x=1") == "sample:emulated" && helloRes.GetProperty("backend").GetProperty("mode").GetString() == "emulated" && helloRes.GetProperty("status").GetInt32() == 200, "records: emulated exchange carries the marker on req and res, res paired by reqSeq");
        check(Mode("req", "/pass") == "sample:forward" && Mode("req", "/boom") == "sample:error" && Mode("req", "/hello") == null, "records: forward and error markers; unclaimed host has none");
        check(records.Any(r => NetRelaySelfCheck.Str(r, "kind") == "open" && r.TryGetProperty("backend", out var b) && b.ValueKind == JsonValueKind.True && !r.TryGetProperty("upstreamTls", out _)), "records: claimed open line says backend, no upstreamTls");
        check(records.Any(r => NetRelaySelfCheck.Str(r, "note") == "upstream-open"), "records: upstream-open note when the first request was forwarded");
        check(records.Count(r => NetRelaySelfCheck.Str(r, "kind") == "open" && NetRelaySelfCheck.Str(r, "sni") == "ka.wild.selftest.test") == 2, "records: three requests on one connection share one open line; a second client opens a second connection");
        var bigRecord = records.FirstOrDefault(r => NetRelaySelfCheck.Str(r, "kind") == "req" && r.TryGetProperty("bodyLen", out var l) && l.GetInt64() == bigRequest.Length);
        check(bigRecord.ValueKind == JsonValueKind.Object && bigRecord.TryGetProperty("bodyFile", out var bf) && File.Exists(Path.Combine(root, "Captures", session, bf.GetString()!.Replace('/', Path.DirectorySeparatorChar)))
            && new FileInfo(Path.Combine(root, "Captures", session, bf.GetString()!.Replace('/', Path.DirectorySeparatorChar))).Length == bigRequest.Length, "records: the demoted large request is recorded in full (sidecar)");
        check(records.Count(r => NetRelaySelfCheck.Str(r, "note") == "backend-demoted") == 4 && records.Any(r => NetRelaySelfCheck.Str(r, "kind") == "res" && r.TryGetProperty("bodyLen", out var l) && l.GetInt64() == cap + 1000), "records: demotions noted, the demoted large response recorded in full");
        check(records.Any(r => NetRelaySelfCheck.Str(r, "kind") == "raw"), "records: websocket frames recorded as raw chunks");

        var indexes = new CaptureIndexes(store);
        var index = new FlowCallIndex();
        index.Update(indexes.Get(session, "flows.jsonl"));
        var paired = index.Calls.FirstOrDefault(c => c.Url == "/hello?x=1");
        check(paired != null && paired.Backend == "sample:emulated" && paired.Status == 200 && index.Calls.Any(c => c.Backend == "sample:error"), "capture browser: FlowCallIndex pairs the exchange and exposes module:mode");

        // Demoted exchanges are marked, not left unmarked.
        check(records.Any(r => NetRelaySelfCheck.Str(r, "kind") == "res" && r.TryGetProperty("bodyLen", out var l) && l.GetInt64() == cap + 1000 && DemotedBy(r) == "sample")
            && records.Any(r => NetRelaySelfCheck.Str(r, "kind") == "req" && NetRelaySelfCheck.Str(r, "url") == "/ws" && DemotedBy(r) == "sample")
            && bigRecord.ValueKind == JsonValueKind.Object && DemotedBy(bigRecord) == "sample", "records: demoted requests and responses carry backend.mode 'demoted' with the module");
        check(index.Calls.Any(c => c.Backend == "sample:demoted"), "capture browser: a demoted exchange shows as module:demoted");

        await BombChecksAsync(http, Url, check);
        await RuntimeLifecycleChecksAsync(backends, catalog, runtimes, router, http, Url, check);
        await UpstreamChecksAsync(relay, upstream, ca, flows, check);
        await new BackendWebSocketSelfCheck(new WsCheckContext(
            backends, Path.Combine(root, "Captures"), session, ca, upstream, relay, store, catalog, runtimes, trace, logger, new CheckLogger<BackendWebSocketHost>(log), new CheckLogger<BackendRouter>(log)), check).RunAsync();
    }

    private static string? DemotedBy(JsonElement record)
    {
        return record.TryGetProperty("backend", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("mode", out var mode) && mode.GetString() == "demoted"
            ? b.GetProperty("module").GetString()
            : null;
    }

    /// <summary>Compressed request bodies that expand past the decoded cap are invalid input (null in the module), not a host fault, for every supported encoding.</summary>
    private static async Task BombChecksAsync(HttpClient http, Func<string, string, string> url, Action<bool, string> check)
    {
        foreach (var encoding in new[] { "gzip", "deflate", "br" })
        {
            var bomb = Compress(encoding, BackendExchangeApi.MaxDecodedBytes + 1024 * 1024);
            using var content = new ByteArrayContent(bomb);
            content.Headers.ContentEncoding.Add(encoding);
            var response = await http.PostAsync(url("api.selftest.test", "/bomb"), content);
            var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            check(response.StatusCode == HttpStatusCode.OK && bomb.Length < NetRelayBackendConnection.BodyCap && json.GetProperty("text").GetBoolean() && json.GetProperty("reached").GetBoolean(),
                "request body: a " + encoding + " bomb (" + bomb.Length + " bytes -> over " + BackendExchangeApi.MaxDecodedBytes + ") is invalid input, handler answers 200");
        }

        using var fine = new ByteArrayContent(Compress("gzip", 2 * 1024 * 1024));
        fine.Headers.ContentEncoding.Add("gzip");
        var ok = JsonDocument.Parse(await (await http.PostAsync(url("api.selftest.test", "/bomb"), fine)).Content.ReadAsStringAsync()).RootElement;
        check(!ok.GetProperty("text").GetBoolean() && ok.GetProperty("len").GetInt32() == 2 * 1024 * 1024, "request body: a 2 MiB compressed body still decodes in full");
    }

    /// <summary>Removing, disabling or breaking a module disposes its runtime and frees the host; claiming it again builds a new runtime.</summary>
    private static async Task RuntimeLifecycleChecksAsync(
        string backends, BackendCatalog catalog, BackendRuntimeCache runtimes, BackendRouter router, HttpClient http, Func<string, string, string> url, Action<bool, string> check)
    {
        const string manifest = "{\"id\":\"gone\",\"hosts\":[\"gone.selftest.test\"]}";
        var folder = Path.Combine(backends, "gone");
        Module(backends, "gone", manifest, SampleMain);
        catalog.Rescan();
        var first = await http.GetStringAsync(url("gone.selftest.test", "/hello"));
        check(first.Contains("\"hello\":\"one\"") && runtimes.Holds("gone"), "lifecycle: a new module answers and holds a runtime");

        File.WriteAllText(Path.Combine(folder, "backend.json"), manifest.Replace("\"id\"", "\"enabled\":false,\"id\""));
        catalog.Rescan();
        runtimes.Sweep();
        check(!runtimes.Holds("gone") && !router.Claims("gone.selftest.test"), "lifecycle: disabling a module disposes its runtime and frees the host");

        File.WriteAllText(Path.Combine(folder, "backend.json"), manifest);
        catalog.Rescan();
        var again = await http.GetStringAsync(url("gone.selftest.test", "/hello"));
        check(again.Contains("\"hello\":\"one\"") && runtimes.Holds("gone"), "lifecycle: enabling it again builds a fresh runtime that answers");

        File.WriteAllText(Path.Combine(folder, "backend.json"), "{ not json");
        catalog.Rescan();
        runtimes.Sweep();
        check(!runtimes.Holds("gone") && !router.Claims("gone.selftest.test"), "lifecycle: a manifest that became invalid disposes the runtime");

        File.WriteAllText(Path.Combine(folder, "backend.json"), manifest);
        catalog.Rescan();
        await http.GetStringAsync(url("gone.selftest.test", "/hello"));
        Directory.Delete(folder, true);
        catalog.Rescan();
        runtimes.Sweep();
        check(!runtimes.Holds("gone") && !router.Claims("gone.selftest.test") && catalog.Find("gone") == null, "lifecycle: deleting the module folder disposes the runtime");

        Module(backends, "gone", manifest, SampleMain);
        catalog.Rescan();
        check((await http.GetStringAsync(url("gone.selftest.test", "/hello"))).Contains("\"hello\":\"one\"") && runtimes.Holds("gone"), "lifecycle: a module restored with the same files is rebuilt on its next request");
    }

    /// <summary>An upstream that never answers the handshake gives the 502 after the claimed-host timeout; a client that leaves mid-response ends the connection without a retry or an upstream failure.</summary>
    private static async Task UpstreamChecksAsync(NetRelayServer relay, NetRelayFakeUpstream upstream, NetRelayCa ca, string flows, Action<bool, string> check)
    {
        using var mute = new TcpListener(IPAddress.Loopback, 0);
        mute.Start();
        var held = new List<TcpClient>();
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await mute.AcceptTcpClientAsync());
                }
            }
            catch (Exception)
            {
            }
        });
        using (var slow = NetRelaySelfCheck.Client(relay.Port, ((IPEndPoint)mute.LocalEndpoint).Port, ca))
        {
            var started = Environment.TickCount64;
            var response = await slow.GetAsync("https://api.selftest.test/unknown-path");
            var seconds = (Environment.TickCount64 - started) / 1000.0;
            check(response.StatusCode == HttpStatusCode.BadGateway && seconds >= NetRelayBackendConnection.UpstreamTimeout.TotalSeconds - 0.5 && seconds < 9, "unreachable upstream of a claimed host: 502 after " + seconds.ToString("0.0") + " s (limit " + NetRelayBackendConnection.UpstreamTimeout.TotalSeconds + " s)");
        }

        mute.Stop();
        await accepting;
        foreach (var c in held)
        {
            c.Dispose();
        }

        // A reused upstream connection, then a client that resets the connection while the second response is relayed.
        var before = upstream.RequestCount;
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, relay.Port);
        var network = tcp.GetStream();
        await network.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", upstream.Port, null, NetRelaySelfCheck.Session, Environment.ProcessId)));
        var ssl = new SslStream(network, false, (_, cert, _, _) => cert != null && NetRelaySelfCheck.ChainsToCa(ca, new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "api.selftest.test", ApplicationProtocols = [SslApplicationProtocol.Http11] });
        await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET /hello-upstream HTTP/1.1\r\nHost: api.selftest.test\r\n\r\n"));
        await ReadUntilAsync(ssl, t => t.EndsWith("hello"));
        await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET /big HTTP/1.1\r\nHost: api.selftest.test\r\n\r\n"));
        tcp.Client.LingerState = new LingerOption(true, 0);
        tcp.Dispose();

        List<JsonElement> records = [];
        string? flowId = null;
        for (var i = 0; i < 100 && flowId == null; i++)
        {
            await Task.Delay(100);
            records = NetRelaySelfCheck.ReadRecords(flows);
            flowId = records.Where(r => NetRelaySelfCheck.Str(r, "note") == "client-write-failed").Select(r => NetRelaySelfCheck.Str(r, "flow")).FirstOrDefault();
        }

        check(flowId != null && !records.Any(r => NetRelaySelfCheck.Str(r, "flow") == flowId && NetRelaySelfCheck.Str(r, "note") == "upstream-failed") && upstream.RequestCount == before + 2,
            "client write failure while forwarding: connection ends with 'client-write-failed', no 'upstream-failed' note, no retry (upstream saw exactly the 2 requests)");
    }

    private static byte[] Compress(string encoding, int zeroBytes)
    {
        using var ms = new MemoryStream();
        using (Stream encoder = encoding switch
        {
            "gzip" => new GZipStream(ms, CompressionLevel.Fastest, true),
            "deflate" => new ZLibStream(ms, CompressionLevel.Fastest, true),
            _ => new BrotliStream(ms, CompressionLevel.Fastest, true),
        })
        {
            var chunk = new byte[1024 * 1024];
            for (var written = 0; written < zeroBytes; written += chunk.Length)
            {
                encoder.Write(chunk, 0, Math.Min(chunk.Length, zeroBytes - written));
            }
        }

        return ms.ToArray();
    }

    private static StringContent Json(string text, params (string Name, string Value)[] headers)
    {
        var content = new StringContent(text, Encoding.UTF8, "application/json");
        foreach (var (name, value) in headers)
        {
            content.Headers.Add(name, value);
        }

        return content;
    }

    private static byte[] Gzip(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
        {
            gz.Write(Encoding.UTF8.GetBytes(text));
        }

        return ms.ToArray();
    }

    /// <summary>A TLS connection through the relay to the fake upstream with the given server name.</summary>
    internal static async Task<SslStream> OpenRawAsync(int relayPort, int upstreamPort, string sni, NetRelayCa ca)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, relayPort);
        var ns = tcp.GetStream();
        await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", upstreamPort, null, NetRelaySelfCheck.Session, Environment.ProcessId)));
        var ssl = new SslStream(ns, false, (_, cert, _, _) => cert != null && NetRelaySelfCheck.ChainsToCa(ca, new System.Security.Cryptography.X509Certificates.X509Certificate2(cert)));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = sni, ApplicationProtocols = [SslApplicationProtocol.Http11] });
        return ssl;
    }

    private static async Task<string> ReadUntilAsync(Stream stream, Func<string, bool> done)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var text = new StringBuilder();
        var buffer = new byte[8192];
        try
        {
            while (!done(text.ToString()))
            {
                var n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0)
                {
                    break;
                }

                text.Append(Encoding.Latin1.GetString(buffer, 0, n));
            }
        }
        catch (OperationCanceledException)
        {
        }

        return text.ToString();
    }

    /// <summary>A request body without a known length, so the client sends it chunked.</summary>
    private sealed class ChunkedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public ChunkedContent(string text)
        {
            _bytes = Encoding.UTF8.GetBytes(text);
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private class CheckLogger(Action<string> log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                log("  server " + logLevel + ": " + formatter(state, exception).Split('\n')[0]);
            }
        }
    }

    private sealed class CheckLogger<T>(Action<string> log) : CheckLogger(log), ILogger<T>;
}
