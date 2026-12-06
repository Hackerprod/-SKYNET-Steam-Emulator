using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest netrelay: NetRelay (installed first) and NetTap (second) run in this process against a fake relay on loopback and a fake ingest endpoint. Connections to a public test
/// address (203.0.113.7, never reached because the connect is rewritten) are made with every connect flavour of a game: blocking Socket.Connect (connect), Socket.ConnectAsync
/// (ConnectEx on IOCP), a non-blocking connect, WSAConnect and WSAConnectByNameW called directly. Each must arrive at the relay as the exact preamble line followed by the
/// game's own bytes; UDP, LAN and loopback destinations are left alone, a global IPv6 destination fails with 10051, closesocket drops a pending preamble, the ConnectEx pointer
/// is the same for both families, NetTap's records name the destination the game asked for and never contain the preamble, and the certificate policy hook turns a failing
/// SSL/base policy verdict into "no error" while leaving other policies alone. The relay of the checks has a host list: only a connect to an address that was resolved for a matching name
/// (exact or *.suffix) is redirected, with that name in the preamble; an address of another name, an unresolved literal and a global IPv6 address of another name are left alone, and the
/// resolver hooks (getaddrinfo, GetAddrInfoW, GetAddrInfoExW, gethostbyname) teach NetNames the names they resolve.
/// </summary>
internal static class NetRelayChecks
{
    [DllImport("ws2_32.dll")] private static extern int WSAConnect(IntPtr s, byte[] name, int len, IntPtr callerData, IntPtr calleeData, IntPtr sqos, IntPtr gqos);
    [DllImport("ws2_32.dll")] private static extern int send(IntPtr s, byte[] buf, int len, int flags);
    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WSAConnectByNameW(IntPtr s, string node, string service, IntPtr localLen, IntPtr local, IntPtr remoteLen, IntPtr remote, IntPtr timeout, IntPtr reserved);
    [DllImport("ws2_32.dll")] private static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", CharSet = CharSet.Ansi)] private static extern int getaddrinfo(string node, string? service, IntPtr hints, out IntPtr result);
    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode)] private static extern int GetAddrInfoW(string node, string? service, IntPtr hints, out IntPtr result);
    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode)] private static extern int GetAddrInfoExW(string name, string? service, uint ns, IntPtr provider, IntPtr hints, out IntPtr result, IntPtr timeout, IntPtr overlapped, IntPtr completion, IntPtr handle);
    [DllImport("ws2_32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr gethostbyname(string name);

    private const string Dest = "203.0.113.7";
    private static int _bad;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine("selftest netrelay: " + name + (ok ? " ok" : " FAIL" + (detail.Length > 0 ? " (" + detail + ")" : "")));
        if (!ok) _bad++;
    }

    private static string Line(int port) => "SKYNETRELAY 1 " + Dest + " " + port + " " + NetHarness.ClaimedHost + " " + NetHarness.Session + " " + System.Diagnostics.Process.GetCurrentProcess().Id;

    private static IPEndPoint Ep(int port) => new IPEndPoint(IPAddress.Parse(Dest), port);

    private static byte[] SockaddrIn(int port)
    {
        var b = new byte[16]; b[0] = 2; b[2] = (byte)(port >> 8); b[3] = (byte)port;
        Array.Copy(IPAddress.Parse(Dest).GetAddressBytes(), 0, b, 4, 4);
        return b;
    }

    /// <summary>The relay saw exactly <paramref name="port"/>'s preamble, and (after the game sent <paramref name="data"/>) that data right behind it.</summary>
    private static void Arrives(string what, int port, string? data)
    {
        var c = NetHarness.Relay.Wait(" " + Dest + " " + port + " ", 4000);
        if (c == null) { Check(what + ": preamble at the relay", false, "no connection with this destination reached the relay"); return; }
        Check(what + ": preamble line", c.Preamble == Line(port), c.Preamble);
        if (data == null) return;
        var until = Environment.TickCount + 3000;
        while (Encoding.ASCII.GetString(c.RestBytes()) != data && Environment.TickCount - until < 0) Thread.Sleep(10);
        Check(what + ": the game's bytes follow the preamble unchanged", Encoding.ASCII.GetString(c.RestBytes()) == data, Encoding.ASCII.GetString(c.RestBytes()));
    }

    public static int Run()
    {
        _bad = 0;
        var err = NetHarness.Setup();
        if (err != null) { Console.WriteLine("selftest netrelay: setup failed: " + err); return 1; }
        var keep = new List<Socket>();
        try
        {
            Check("all hooks installed", NetRelay.Failures.Count == 0, string.Join("; ", NetRelay.Failures));
            Check("ConnectEx address is the same for AF_INET and AF_INET6", NetRelay.ConnectExPointersMatch);

            // 1. blocking connect: the preamble is written right after connect returns, before the game sends anything
            var c1 = Task.Run(() => { var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); s.Connect(Ep(40001)); return s; }).GetAwaiter().GetResult();
            keep.Add(c1);
            Arrives("blocking connect (eager preamble)", 40001, null);
            Task.Run(() => c1.Send(Encoding.ASCII.GetBytes("HELLO1"))).GetAwaiter().GetResult();
            Arrives("blocking connect", 40001, "HELLO1");

            // 2. ConnectEx through Socket.ConnectAsync
            var c2 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); keep.Add(c2);
            var done = new ManualResetEventSlim(false); SocketError? result = null;
            var args = new SocketAsyncEventArgs { RemoteEndPoint = Ep(40002) };
            args.Completed += (_, a) => { result = a.SocketError; done.Set(); };
            Task.Run(() => { if (!c2.ConnectAsync(args)) { result = args.SocketError; done.Set(); } }).GetAwaiter().GetResult();
            Check("ConnectAsync (ConnectEx) completes", done.Wait(5000) && result == SocketError.Success, result?.ToString() ?? "timeout");
            Task.Run(() => c2.Send(Encoding.ASCII.GetBytes("HELLO2"))).GetAwaiter().GetResult();
            Arrives("ConnectAsync (ConnectEx)", 40002, "HELLO2");

            // 3. non-blocking connect: WSAEWOULDBLOCK, completes later, the preamble goes before the first send
            var c3 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false }; keep.Add(c3);
            Task.Run(() => { try { c3.Connect(Ep(40003)); } catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { } c3.Poll(5000000, SelectMode.SelectWrite); c3.Send(Encoding.ASCII.GetBytes("HELLO3")); }).GetAwaiter().GetResult();
            Arrives("non-blocking connect", 40003, "HELLO3");

            // 4. WSAConnect called directly
            var c4 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); keep.Add(c4);
            var rc4 = Task.Run(() => { var rc = WSAConnect(c4.Handle, SockaddrIn(40004), 16, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); send(c4.Handle, Encoding.ASCII.GetBytes("HELLO4"), 6, 0); return rc; }).GetAwaiter().GetResult();
            Check("WSAConnect returns 0", rc4 == 0, rc4.ToString());
            Arrives("WSAConnect", 40004, "HELLO4");

            // 5. WSAConnectByNameW called directly (measured earlier: it bypasses the connect/WSAConnect/ConnectEx hooks, so it has hooks of its own)
            var c5 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); keep.Add(c5);
            var tv = Marshal.AllocHGlobal(8); Marshal.WriteInt32(tv, 0, 3); Marshal.WriteInt32(tv, 4, 0);
            var ok5 = Task.Run(() => { var ok = WSAConnectByNameW(c5.Handle, Dest, "40005", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, tv, IntPtr.Zero); var e = WSAGetLastError(); if (ok) send(c5.Handle, Encoding.ASCII.GetBytes("HELLO5"), 6, 0); return ok ? 0 : e; }).GetAwaiter().GetResult();
            Marshal.FreeHGlobal(tv);
            Check("WSAConnectByNameW returns TRUE", ok5 == 0, "WSAGetLastError " + ok5);
            if (ok5 == 0) Arrives("WSAConnectByNameW", 40005, "HELLO5");

            // 6. UDP is left alone: the connected peer stays the destination
            using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                Task.Run(() => udp.Connect(Ep(40006))).GetAwaiter().GetResult();
                Check("UDP connect is not redirected", Equals(udp.RemoteEndPoint, Ep(40006)), udp.RemoteEndPoint?.ToString() ?? "");
            }

            // 7. LAN (and loopback) destinations are not redirected
            var lan = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
            Task.Run(() => { try { lan.Connect(new IPEndPoint(IPAddress.Parse("192.168.77.9"), 40007)); } catch (SocketException) { } }).GetAwaiter().GetResult();
            var lo = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var loopListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            loopListener.Bind(new IPEndPoint(IPAddress.Loopback, 0)); loopListener.Listen(1);
            Task.Run(() => lo.Connect(IPAddress.Loopback, ((IPEndPoint)loopListener.LocalEndPoint!).Port)).GetAwaiter().GetResult();
            Thread.Sleep(500);
            var stray = NetHarness.Relay.All().Where(c => c.HasPreamble && (c.Preamble.Contains(" 192.168.77.9 ") || c.Preamble.Contains(" 127.0.0.1 "))).ToList();
            Check("LAN and loopback destinations are not redirected", stray.Count == 0, string.Join(";", stray.Select(s => s.Preamble)));
            lan.Close(); lo.Close();

            // 8. global IPv6: fails fast with WSAENETUNREACH
            if (Socket.OSSupportsIPv6)
            {
                var code = Task.Run(() => { using var s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp); try { s6.Connect(IPAddress.Parse("2001:db8::1"), 443); return 0; } catch (SocketException e) { return e.NativeErrorCode; } }).GetAwaiter().GetResult();
                Check("global IPv6 connect fails with 10051", code == 10051, code.ToString());
            }
            else Console.WriteLine("selftest netrelay: IPv6 not available here, skipped");

            // 9. closesocket drops the preamble of a socket that never did I/O
            var before = NetRelay.PendingCount;
            var c9 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
            Task.Run(() => { try { c9.Connect(Ep(40009)); } catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { } c9.Poll(5000000, SelectMode.SelectWrite); }).GetAwaiter().GetResult();
            var held = NetRelay.PendingCount;
            Task.Run(() => c9.Close()).GetAwaiter().GetResult();   // not on this thread: the installing thread is excluded from the hooks
            for (var i = 0; i < 200 && NetRelay.PendingCount != before; i++) Thread.Sleep(10);   // the handle is released a moment after Close returns
            Check("a never-used redirected socket holds a pending preamble, closesocket drops it", held == before + 1 && NetRelay.PendingCount == before, "before " + before + ", held " + held + ", after " + NetRelay.PendingCount);

            // 9b. host filter: an address resolved for a matching name is redirected (the wildcard needs one more label), every other connect is left alone
            NetNames.Remember("other.selftest.test", IPAddress.Parse("203.0.113.8"));
            NetNames.Remember("api.wild.selftest.test", IPAddress.Parse("203.0.113.10"));
            NetNames.Remember("wild.selftest.test", IPAddress.Parse("203.0.113.11"));
            foreach (var (ip, port) in new[] { ("203.0.113.10", 40010), ("203.0.113.8", 40008), ("203.0.113.9", 40011), ("203.0.113.11", 40012) })
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false }; keep.Add(sock);
                Task.Run(() => { try { sock.Connect(new IPEndPoint(IPAddress.Parse(ip), port)); } catch (SocketException) { } sock.Poll(1000000, SelectMode.SelectWrite); try { sock.Send(Encoding.ASCII.GetBytes("HELLO")); } catch (SocketException) { } }).GetAwaiter().GetResult();
            }
            var wild = NetHarness.Relay.Wait(" 203.0.113.10 40010 ", 4000);
            Check("host filter: a name matching *.suffix is redirected, the preamble carries the name", wild != null && wild.Preamble == "SKYNETRELAY 1 203.0.113.10 40010 api.wild.selftest.test " + NetHarness.Session + " " + System.Diagnostics.Process.GetCurrentProcess().Id, wild?.Preamble ?? "no connection");
            foreach (var (what, port) in new[] { ("an address resolved for another name", 40008), ("an address nobody resolved", 40011), ("the apex of a wildcard (*.suffix needs one more label)", 40012) })
                Check("host filter: " + what + " is not redirected", NetHarness.Relay.Wait(" " + port + " ", 1500) == null);

            // 9c. the resolver hooks teach the table: each API, asked for localhost, makes its addresses claimed by a pattern that matches the name
            bool Learns(Action call, string ip)
            {
                NetNames.Clear();
                Task.Run(call).GetAwaiter().GetResult();
                return NetNames.Claimed(IPAddress.Parse(ip), new[] { "localhost" }, out _);
            }
            Check("resolver: getaddrinfo", Learns(() => getaddrinfo("localhost", null, IntPtr.Zero, out _), "127.0.0.1"));
            Check("resolver: GetAddrInfoW", Learns(() => GetAddrInfoW("localhost", null, IntPtr.Zero, out _), "127.0.0.1"));
            Check("resolver: GetAddrInfoExW (synchronous)", Learns(() => GetAddrInfoExW("localhost", null, 0, IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero), "127.0.0.1"));
            Check("resolver: GetAddrInfoExW (overlapped)", Learns(() =>
            {
                using var done = new ManualResetEvent(false);
                var ov = Marshal.AllocHGlobal(32);
                try
                {
                    for (var i = 0; i < 32; i++) Marshal.WriteByte(ov, i, 0);
                    Marshal.WriteIntPtr(ov, 24, done.SafeWaitHandle.DangerousGetHandle());
                    var rc = GetAddrInfoExW("localhost", null, 0, IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, ov, IntPtr.Zero, IntPtr.Zero);
                    if (rc == 11001) done.WaitOne(5000);
                }
                finally { Marshal.FreeHGlobal(ov); }
            }, "127.0.0.1"));
            Check("resolver: gethostbyname", Learns(() => gethostbyname("localhost"), "127.0.0.1"));
            NetNames.Clear(); NetHarness.Teach();
            Check("host patterns: exact, *.suffix, case and trailing dot", HostPatterns.Matches("a.b.test", "A.B.test.") && HostPatterns.Matches("*.b.test", "x.y.b.test") && !HostPatterns.Matches("*.b.test", "b.test") && !HostPatterns.Matches("a.b.test", "xa.b.test")
                && HostPatterns.Parse("A.test, *.B.test;a.test").SequenceEqual(new[] { "a.test", "*.b.test" }));

            // 10. NetTap (outer hook) names the destination the game asked for and never saw the preamble
            if (!NetTap.Drain(8000)) Check("NetTap uploads drained", false);
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var rows = NetHarness.Ingest.Lines(NetHarness.Session + "/net").Select(l => (Dictionary<string, object>)ser.DeserializeObject(l)).ToList();
            bool Row(string api, long sock, string peer) => rows.Any(r => r.TryGetValue("api", out var a) && (string)a == api && r.TryGetValue("sock", out var sk) && Convert.ToInt64(sk) == sock && r.TryGetValue("peer", out var p) && (string)p == peer);
            Check("NetTap: connect record has the real destination", Row("connect", (long)c1.Handle, Dest + ":40001"));
            Check("NetTap: send record has the game's bytes and the real destination", rows.Any(r => r.TryGetValue("b64", out var b) && (string)b == Convert.ToBase64String(Encoding.ASCII.GetBytes("HELLO1")) && r.TryGetValue("peer", out var p) && (string)p == Dest + ":40001"));
            Check("NetTap: no record of the preamble among the client sends (the in-process fake relay itself receives it)", !rows.Any(r => (string)r["dir"] == "send" && r.TryGetValue("b64", out var b) && Encoding.ASCII.GetString(Convert.FromBase64String((string)b)).Contains("SKYNETRELAY")));
            Check("NetTap: no record names the relay endpoint", !rows.Any(r => r.TryGetValue("peer", out var p) && (string)p == "127.0.0.1:" + NetHarness.Relay.Port));

            // 11. certificate policy: a failing SSL verdict (name mismatch of a trusted root) becomes "no error", other policies are untouched
            if (NetHarness.CertBaselineSsl > 0)
            {
                var after = Task.Run(() => NetHarness.CertVerdict(4)).GetAwaiter().GetResult();
                Check("CertVerifyCertificateChainPolicy SSL: failing verdict (0x" + NetHarness.CertBaselineSsl.ToString("X") + ") becomes 0", after == 0, "dwError " + after);
            }
            else Console.WriteLine("selftest netrelay: certificate policy check skipped (baseline " + NetHarness.CertBaselineSsl + ")");
            if (NetHarness.CertBaselineSsl > 0)
            {
                var real = NetRelay.CaThumbprintForCheck;
                NetRelay.CaThumbprintForCheck = "0000000000000000000000000000000000000000";
                var other = Task.Run(() => NetHarness.CertVerdict(4)).GetAwaiter().GetResult();
                NetRelay.CaThumbprintForCheck = "";
                var none = Task.Run(() => NetHarness.CertVerdict(4)).GetAwaiter().GetResult();
                NetRelay.CaThumbprintForCheck = real;
                Check("CertVerifyCertificateChainPolicy SSL: a chain that does not end in the relay CA (or an unknown relay CA) keeps its real verdict", other == NetHarness.CertBaselineSsl && none == NetHarness.CertBaselineSsl, "other " + other + " none " + none + " baseline " + NetHarness.CertBaselineSsl);
            }
            if (NetHarness.CertBaselineAuthenticode > 0)
            {
                var after = Task.Run(() => NetHarness.CertVerdict(2)).GetAwaiter().GetResult();
                Check("CertVerifyCertificateChainPolicy other policy: verdict unchanged", after == NetHarness.CertBaselineAuthenticode, "was " + NetHarness.CertBaselineAuthenticode + " now " + after);
            }
        }
        catch (Exception ex) { _bad++; Console.WriteLine("selftest netrelay: " + ex); }
        finally { foreach (var s in keep) try { s.Close(); } catch { } }
        return _bad;
    }
}
