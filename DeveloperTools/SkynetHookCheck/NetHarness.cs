using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Capture;

namespace SKYNET.Hook.Check;

/// <summary>Stands in for the server's ingest API: POST api/captures/&lt;session&gt;/&lt;file&gt; with JSON lines, answered 204; the first <see cref="FailNext"/> requests answer 503.</summary>
internal sealed class FakeIngest : IDisposable
{
    private readonly HttpListener _listener = new HttpListener();
    private readonly object _lock = new object();
    private readonly Dictionary<string, List<string>> _files = new Dictionary<string, List<string>>();
    public readonly List<int> RequestSizes = new List<int>();
    public int Port { get; }
    public int FailNext;

    public FakeIngest(int port = 0)
    {
        if (port == 0) { var t = new TcpListener(IPAddress.Loopback, 0); t.Start(); port = ((IPEndPoint)t.LocalEndpoint).Port; t.Stop(); }
        Port = port;
        _listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
    }

    public string Url(string session, string file) => "http://127.0.0.1:" + Port + "/api/captures/" + session + "/" + file;

    public void Start()
    {
        _listener.Start();
        new Thread(Loop) { IsBackground = true, Name = "fake-ingest" }.Start();
    }

    private void Loop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = _listener.GetContext(); } catch { return; }
            try
            {
                var parts = ctx.Request.Url!.AbsolutePath.Trim('/').Split('/');
                var ms = new MemoryStream(); ctx.Request.InputStream.CopyTo(ms);
                if (Interlocked.Decrement(ref FailNext) >= 0) { ctx.Response.StatusCode = 503; ctx.Response.Close(); continue; }
                Interlocked.Exchange(ref FailNext, 0);
                if (ctx.Request.HttpMethod != "POST" || parts.Length != 4 || parts[0] != "api" || parts[1] != "captures") { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
                var lines = Encoding.UTF8.GetString(ms.ToArray()).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                lock (_lock)
                {
                    RequestSizes.Add((int)ms.Length);
                    var key = parts[2] + "/" + parts[3];
                    if (!_files.TryGetValue(key, out var l)) _files[key] = l = new List<string>();
                    l.AddRange(lines);
                }
                ctx.Response.StatusCode = 204; ctx.Response.Close();
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }
    }

    /// <summary>The lines received for "session/file" so far.</summary>
    public string[] Lines(string key) { lock (_lock) return _files.TryGetValue(key, out var l) ? l.ToArray() : new string[0]; }

    public void Dispose() { try { _listener.Close(); } catch { } }
}

/// <summary>Stands in for the net relay: accepts connections, takes the first line as the preamble and keeps everything after it.</summary>
internal sealed class FakeRelay : IDisposable
{
    internal sealed class Conn
    {
        public string Preamble = "";
        public bool HasPreamble;
        public readonly MemoryStream Rest = new MemoryStream();
        public Socket? Socket;
        public byte[] RestBytes() { lock (Rest) return Rest.ToArray(); }
    }

    private readonly Socket _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly List<Conn> _conns = new List<Conn>();
    public int Port { get; }

    public FakeRelay()
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0)); _listener.Listen(16);
        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        new Thread(Accept) { IsBackground = true, Name = "fake-relay" }.Start();
    }

    private void Accept()
    {
        while (true)
        {
            Socket s;
            try { s = _listener.Accept(); } catch { return; }
            var c = new Conn { Socket = s };
            lock (_conns) _conns.Add(c);
            new Thread(() => Read(c)) { IsBackground = true }.Start();
        }
    }

    private static void Read(Conn c)
    {
        var buf = new byte[8192]; var head = new MemoryStream();
        try
        {
            while (true)
            {
                var n = c.Socket!.Receive(buf);
                if (n <= 0) return;
                if (c.HasPreamble) { lock (c.Rest) c.Rest.Write(buf, 0, n); continue; }
                head.Write(buf, 0, n);
                var all = head.ToArray(); var nl = Array.IndexOf(all, (byte)'\n');
                if (nl < 0) continue;
                c.Preamble = Encoding.ASCII.GetString(all, 0, nl);
                lock (c.Rest) c.Rest.Write(all, nl + 1, all.Length - nl - 1);
                c.HasPreamble = true;
            }
        }
        catch { }
    }

    public Conn[] All() { lock (_conns) return _conns.ToArray(); }

    /// <summary>The first connection whose preamble line contains <paramref name="marker"/>, waiting up to <paramref name="timeoutMs"/>.</summary>
    public Conn? Wait(string marker, int timeoutMs)
    {
        var until = Environment.TickCount + timeoutMs;
        while (true)
        {
            foreach (var c in All()) if (c.HasPreamble && c.Preamble.Contains(marker)) return c;
            if (Environment.TickCount - until >= 0) return null;
            Thread.Sleep(10);
        }
    }

    public void Dispose() { try { _listener.Close(); } catch { } foreach (var c in All()) try { c.Socket?.Close(); } catch { } }
}

/// <summary>
/// The one-time setup the net checks share: the capture role with both recorders ("capture:gc,net", CaptureRole.Arm, the code the injected hook runs) is armed once (the net hooks are process-wide
/// and can only be installed once), the relay is a fake listener on loopback and the fake ingest endpoint plays the SKYNET server: it receives the records of the net recorder and of the
/// game coordinator tap, and its endpoint is excluded from the recording.
/// </summary>
internal static class NetHarness
{
    public static FakeIngest Ingest = null!;
    public static FakeRelay Relay = null!;
    public static GcTap Tap = null!;
    public static long CertBaselineSsl = -2, CertBaselineAuthenticode = -2;
    public const string Session = "selftest";
    /// <summary>The host patterns the relay of the checks is installed with, and the names its test destinations are taught as (NetNames.Remember): the addresses are literals nobody resolves.</summary>
    public static readonly string[] RelayHosts = { "claimed.selftest.test", "*.wild.selftest.test" };
    public const string ClaimedHost = "claimed.selftest.test";
    public static readonly List<string> RelayOnlyReports = new();
    public static bool RelayOnlyNetTap;
    public static int RelayOnlyNetRelayFailures = -1;
    private static string? _error;
    private static bool _done;

    /// <summary>Teaches the resolver table the names of the test destinations (literals nobody resolves).</summary>
    public static void Teach()
    {
        NetNames.Remember(ClaimedHost, System.Net.IPAddress.Parse("203.0.113.7"));
        NetNames.Remember(ClaimedHost, System.Net.IPAddress.Parse("2001:db8::1"));
    }

    /// <summary>Null when the setup worked, else why not.</summary>
    public static string? Setup()
    {
        if (_done) return _error;
        _done = true;
        try
        {
            Teach();
            Ingest = new FakeIngest(); Ingest.Start();
            Relay = new FakeRelay();
            var serverUrl = "http://127.0.0.1:" + Ingest.Port + "/";
            CertBaselineSsl = Task.Run(() => CertVerdict(4)).GetAwaiter().GetResult();
            CertBaselineAuthenticode = Task.Run(() => CertVerdict(2)).GetAwaiter().GetResult();
            NetRelay.CaThumbprintOverride = FirstRootThumbprint();   // the verdict is only overridden for a chain that ends in the relay CA: the check treats the first trusted root as that CA
            // the relay alone first (a relay port without the network recording): the relay is installed, NetTap is not; the role then adds NetTap to the same relay
            NetRecorders.Install(serverUrl, Relay.Port, Session, RelayHosts, false, (text, warning) => RelayOnlyReports.Add((warning ? "W " : "I ") + text));
            RelayOnlyNetTap = NetTap.IsInstalled;
            RelayOnlyNetRelayFailures = NetRelay.Failures.Count;
            Tap = CaptureRole.Parse("capture:gc,net").Arm(serverUrl, Session, Relay.Port, out _)!;
        }
        catch (Exception ex) { _error = ex.ToString(); }
        return _error;
    }

    public static string FirstRootThumbprint()
    {
        try
        {
            var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            try { foreach (var c in store.Certificates) return c.Thumbprint!.ToUpperInvariant(); } finally { store.Close(); }
        }
        catch { }
        return "";
    }

    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CertVerifyCertificateChainPolicy(IntPtr policy, IntPtr chain, IntPtr para, IntPtr status);

    /// <summary>
    /// dwError of CertVerifyCertificateChainPolicy for a trusted root certificate checked against a server name it does not carry (SSL policy 4: name mismatch), or against the
    /// given policy; -1 when it cannot be set up here. Must run on a thread the hooks apply to (a pool thread).
    /// </summary>
    public static long CertVerdict(int policy)
    {
        try
        {
            X509Certificate2? cert = null;
            var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            foreach (var c in store.Certificates) { cert = c; break; }
            store.Close();
            if (cert == null) return -1;
            var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.Build(cert);
            var name = Marshal.StringToHGlobalUni("skynet-selftest.invalid");
            var ssl = Marshal.AllocHGlobal(24); var para = Marshal.AllocHGlobal(16); var status = Marshal.AllocHGlobal(24);
            try
            {
                for (var i = 0; i < 24; i++) { Marshal.WriteByte(ssl, i, 0); Marshal.WriteByte(status, i, 0); }
                Marshal.WriteInt32(ssl, 0, IntPtr.Size * 2 + 8); Marshal.WriteInt32(ssl, 4, 2); Marshal.WriteIntPtr(ssl, IntPtr.Size == 8 ? 16 : 12, name);   // HTTPSPolicyCallbackData: pwszServerName at 16 (x64) / 12 (x86)
                Marshal.WriteInt32(para, 0, 16); Marshal.WriteInt32(para, 4, 0); Marshal.WriteIntPtr(para, 8, policy == 4 ? ssl : IntPtr.Zero);
                Marshal.WriteInt32(status, 0, IntPtr.Size == 8 ? 24 : 20);
                if (!CertVerifyCertificateChainPolicy((IntPtr)policy, chain.ChainContext, para, status)) return -1;
                return (uint)Marshal.ReadInt32(status, 4);
            }
            finally { Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(ssl); Marshal.FreeHGlobal(para); Marshal.FreeHGlobal(status); chain.Dispose(); }
        }
        catch { return -1; }
    }
}
