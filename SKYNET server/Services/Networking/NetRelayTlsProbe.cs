using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// <c>--probe-relay-tls</c>: a recorded tooling run, not a check and not part of CI. It starts the relay's real client handshake path on loopback
/// with its own temporary data root and an OS-assigned port, then offers it old TLS versions and prints a matrix of accepted or refused. The first half
/// sends hand-written ClientHello records (SSL 3.0, TLS 1.0, 1.1 and 1.2 as a control, each with and without the server_name extension) and reads the
/// server's first reply; the second half connects with a .NET <see cref="SslStream"/> client forced to each version. Every connection has a hard
/// deadline, every payload is tiny, no OS-level protocol setting is changed, and nothing outside the temporary folder is written.
/// </summary>
public static class NetRelayTlsProbe
{
    private const string Session = "p1probe";
    private const string Host = "api.example.test";

    public static bool Run(Action<string> log)
    {
        var root = Path.Combine(Path.GetTempPath(), "skynet-tls-probe-" + Guid.NewGuid().ToString("N"));
        using var overall = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        try
        {
            RunAsync(root, log, overall.Token).GetAwaiter().GetResult();
            log("tls probe: finished (a refusal in the matrix is a result, not a failure)");
            return true;
        }
        catch (Exception ex)
        {
            log("tls probe: aborted: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            for (var attempt = 1; attempt <= 5 && Directory.Exists(root); attempt++)
            {
                try
                {
                    Directory.Delete(root, true);
                }
                catch (Exception ex)
                {
                    if (attempt == 5)
                    {
                        log("tls probe: could not delete the temporary folder " + root + ": " + ex.GetType().Name);
                    }
                    else
                    {
                        Thread.Sleep(300 * attempt);
                    }
                }
            }
        }
    }

    private static async Task RunAsync(string root, Action<string> log, CancellationToken ct)
    {
        log("tls probe: " + Environment.OSVersion + ", " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        using var ca = new NetRelayCa(Path.Combine(root, "NetRelay"));
        var captures = Path.Combine(root, "Captures");
        var recorder = new NetRelayRecorder(new CaptureStore(captures));
        using var relay = new NetRelayServer(ca, recorder, NullLogger.Instance, allowPrivateUpstream: true);
        relay.Start(new IPEndPoint(IPAddress.Loopback, 0));
        var flows = Path.Combine(captures, Session, "flows.jsonl");

        log("raw ClientHello (version, server_name, ciphers) -> first server reply; relay note");
        var offers = new (string Name, ushort Version)[] { ("SSL3", 0x0300), ("TLS1.0", 0x0301), ("TLS1.1", 0x0302), ("TLS1.2 (control)", 0x0303) };
        foreach (var (name, version) in offers)
        {
            foreach (var withSni in new[] { true, false })
            {
                var before = LineCount(flows);
                var reply = await RawAsync(relay.Port, version, withSni, ct);
                log($"  raw {name,-16} sni={(withSni ? "yes" : "no "),-3} -> {reply}; {RelayNotes(flows, before)}");
            }
        }

        log(".NET SslStream client forced to one protocol (accept-any certificate; the handshake is what is measured)");
        foreach (var (name, protocol) in ClientProtocols())
        {
            foreach (var withSni in new[] { true, false })
            {
                var before = LineCount(flows);
                var result = await ClientAsync(relay.Port, protocol, withSni, ct);
                log($"  client {name,-16} sni={(withSni ? "yes" : "no "),-3} -> {result}; {RelayNotes(flows, before)}");
            }
        }
    }

#pragma warning disable SYSLIB0039, CS0618 // Obsolete TLS versions are the point of the probe.
    private static (string Name, SslProtocols Protocol)[] ClientProtocols() =>
    [
        ("SSL3", SslProtocols.Ssl3),
        ("TLS1.0", SslProtocols.Tls),
        ("TLS1.1", SslProtocols.Tls11),
        ("TLS1.2 (control)", SslProtocols.Tls12),
    ];
#pragma warning restore SYSLIB0039, CS0618

    private static async Task<string> ClientAsync(int relayPort, SslProtocols protocol, bool withSni, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(TimeSpan.FromSeconds(8));
            await tcp.ConnectAsync(IPAddress.Loopback, relayPort, step.Token);
            var ns = tcp.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", 1, null, Session, Environment.ProcessId)), step.Token);
            using var ssl = new SslStream(ns, false, (_, _, _, _) => true);
            var options = new SslClientAuthenticationOptions
            {
                // An IP literal as target host makes the client omit server_name.
                TargetHost = withSni ? Host : "127.0.0.1",
                EnabledSslProtocols = protocol,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
            };
            await ssl.AuthenticateAsClientAsync(options, step.Token);
            return "ACCEPTED " + ssl.SslProtocol + " " + ssl.NegotiatedCipherSuite;
        }
        catch (NotSupportedException ex)
        {
            return "not testable on this runtime (" + Short(ex) + ")";
        }
        catch (Exception ex)
        {
            return "REFUSED " + ex.GetType().Name + " " + Short(ex);
        }
    }

    private static async Task<string> RawAsync(int relayPort, ushort version, bool withSni, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(TimeSpan.FromSeconds(8));
            await tcp.ConnectAsync(IPAddress.Loopback, relayPort, step.Token);
            var ns = tcp.GetStream();
            await ns.WriteAsync(Encoding.ASCII.GetBytes(NetRelayPreamble.Format("127.0.0.1", 1, null, Session, Environment.ProcessId)), step.Token);
            await ns.WriteAsync(ClientHello(version, withSni ? Host : null), step.Token);
            var buffer = new byte[2048];
            var read = 0;
            try
            {
                while (read < 64)
                {
                    var n = await ns.ReadAsync(buffer.AsMemory(read, buffer.Length - read), step.Token);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                    if (read >= 5 && read >= 5 + ((buffer[3] << 8) | buffer[4]))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return read == 0 ? "no reply within 8 s" : Describe(buffer, read);
            }
            catch (IOException ex)
            {
                return read == 0 ? "connection reset (" + Short(ex) + ")" : Describe(buffer, read);
            }

            return read == 0 ? "closed without a reply" : Describe(buffer, read);
        }
        catch (Exception ex)
        {
            return "probe error " + ex.GetType().Name + " " + Short(ex);
        }
    }

    private static string Describe(byte[] b, int n)
    {
        if (b[0] == 0x15 && n >= 7)
        {
            return $"ALERT level={b[5]} description={b[6]}";
        }

        if (b[0] == 0x16 && n >= 11 && b[5] == 2)
        {
            var sid = n > 43 ? b[43] : 0;
            var cipher = n >= 46 + sid ? (b[44 + sid] << 8) | b[45 + sid] : -1;
            return $"SERVER_HELLO version={b[9]:x2}{b[10]:x2} cipher=0x{cipher:x4}";
        }

        return "unrecognised reply, first byte 0x" + b[0].ToString("x2") + ", " + n + " bytes";
    }

    /// <summary>One ClientHello record with a handful of RSA key exchange suites (no real handshake continues after it).</summary>
    private static byte[] ClientHello(ushort version, string? serverName)
    {
        ushort[] suites = version == 0x0303
            ? [0x002f, 0x0035, 0x003c, 0x003d, 0x000a]
            : [0x002f, 0x0035, 0x000a, 0x0005, 0x0004];
        var body = new List<byte> { (byte)(version >> 8), (byte)version };
        body.AddRange(new byte[32]);
        body.Add(0);
        body.Add((byte)((suites.Length * 2) >> 8));
        body.Add((byte)(suites.Length * 2));
        foreach (var s in suites)
        {
            body.Add((byte)(s >> 8));
            body.Add((byte)s);
        }

        body.Add(1);
        body.Add(0);
        if (serverName != null)
        {
            var name = Encoding.ASCII.GetBytes(serverName);
            var entry = new List<byte> { 0, (byte)(name.Length >> 8), (byte)name.Length };
            entry.AddRange(name);
            var list = new List<byte> { (byte)(entry.Count >> 8), (byte)entry.Count };
            list.AddRange(entry);
            var ext = new List<byte> { 0, 0, (byte)(list.Count >> 8), (byte)list.Count };
            ext.AddRange(list);
            body.Add((byte)(ext.Count >> 8));
            body.Add((byte)ext.Count);
            body.AddRange(ext);
        }

        var hs = new List<byte> { 1, 0, (byte)(body.Count >> 8), (byte)body.Count };
        hs.AddRange(body);
        // The record layer of the first message uses the lowest version a client may send (SSL 3.0 uses 0x0300).
        var record = new List<byte> { 0x16, 0x03, version == 0x0300 ? (byte)0x00 : (byte)0x01, (byte)(hs.Count >> 8), (byte)hs.Count };
        record.AddRange(hs);
        return [.. record];
    }

    private static int LineCount(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllLines(path).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static string RelayNotes(string path, int skip)
    {
        // The relay writes its notes asynchronously to the connection; give the last one a moment.
        Thread.Sleep(150);
        var notes = new List<string>();
        try
        {
            if (File.Exists(path))
            {
                foreach (var line in File.ReadAllLines(path).Skip(skip))
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("note", out var note) || note.GetString() == "upstream-connect-failed" || note.GetString() == "close")
                    {
                        continue;
                    }

                    var sni = root.TryGetProperty("sni", out var s) ? s.GetString() : null;
                    var side = root.TryGetProperty("side", out var d) ? d.GetString() : null;
                    var detail = root.TryGetProperty("detail", out var t) ? t.GetString() : null;
                    notes.Add(note.GetString() + " side=" + side + " sni=" + (sni ?? "-") + " detail=" + Short(detail));
                }
            }
        }
        catch (Exception ex)
        {
            return "relay notes unreadable (" + ex.GetType().Name + ")";
        }

        return notes.Count == 0 ? "relay: handshake completed, no handshake note" : "relay: " + string.Join(" | ", notes);
    }

    private static string Short(Exception ex) => Short(ex.Message + (ex.InnerException == null ? string.Empty : " / " + ex.InnerException.Message));

    private static string Short(string? text)
    {
        if (text == null)
        {
            return "-";
        }

        var flat = text.Replace('\r', ' ').Replace('\n', ' ');
        return flat.Length <= 140 ? flat : flat[..140];
    }
}
