using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest nettap: the network recorder (installed by NetHarness after the relay, with its records going to a fake ingest endpoint instead of any file) sees a loopback TCP
/// exchange against one listener that is recorded and the "server" endpoint (the fake ingest, excluded); the records the ingest endpoint received must hold the exact bytes and the peer
/// for the first and nothing for the second, the full transfer (no cut), and no dropped marker. The TLS layer is checked by calling sspicli!EncryptMessage with a SECBUFFER_DATA
/// buffer (the plaintext is recorded before the real call, which fails on the fake context).
/// </summary>
internal static class NetTapChecks
{
    [StructLayout(LayoutKind.Sequential)] private struct SecBuffer { public uint cb, type; public IntPtr pv; }
    [StructLayout(LayoutKind.Sequential)] private struct SecBufferDesc { public uint ver, count; public IntPtr buffers; }
    [DllImport("sspicli.dll")] private static extern int EncryptMessage(IntPtr ctx, uint qop, ref SecBufferDesc desc, uint seq);
    [DllImport("sspicli.dll")] private static extern int DecryptMessage(IntPtr ctx, ref SecBufferDesc desc, uint seq, IntPtr qop);

    private static Socket Listen(out int port)
    {
        var l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        l.Bind(new IPEndPoint(IPAddress.Loopback, 0)); l.Listen(4);
        port = ((IPEndPoint)l.LocalEndPoint!).Port;
        return l;
    }

    /// <summary>Connects, sends <paramref name="ping"/>, the accepted side answers <paramref name="pong"/>; returns the client socket handle.</summary>
    private static long Exchange(Socket listener, int port, byte[] ping, byte[] pong)
    {
        using var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        c.Connect(IPAddress.Loopback, port);
        using var a = listener.Accept();
        c.Send(ping);
        var got = new byte[ping.Length]; var n = 0;
        while (n < got.Length) n += a.Receive(got, n, got.Length - n, SocketFlags.None);
        a.Send(pong);
        var back = new byte[pong.Length]; n = 0;
        while (n < back.Length) n += c.Receive(back, n, back.Length - n, SocketFlags.None);
        return (long)c.Handle;
    }

    public static int Run()
    {
        var bad = 0;
        var setup = NetHarness.Setup();
        if (setup != null) { Console.WriteLine("selftest nettap: setup failed: " + setup); return 1; }
        using var shown = Listen(out var shownPort);
        var serverPort = NetHarness.Ingest.Port;
        try
        {
            var ping = new byte[] { 0x50, 0x49, 0x4E, 0x47, 0x01, 0x02, 0xFE, 0x00, 0x7F }; var pong = System.Text.Encoding.ASCII.GetBytes("PONG-visible-xyz");
            // the installing thread is excluded from the hooks (ThreadACL {0}), as the injected thread of a game is: the traffic runs on a pool thread
            var sockShown = Task.Run(() => Exchange(shown, shownPort, ping, pong)).GetAwaiter().GetResult();
            // the "server" endpoint is the fake ingest: a client connection to it that sends bytes must leave no record
            Task.Run(() => { using var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp); c.Connect(IPAddress.Loopback, serverPort); c.Send(System.Text.Encoding.ASCII.GetBytes("HIDDEN-ping")); }).GetAwaiter().GetResult();

            var plain = System.Text.Encoding.ASCII.GetBytes("GET /tls-plain HTTP/1.1");
            var pin = GCHandle.Alloc(plain, GCHandleType.Pinned);
            var buf = new SecBuffer { cb = (uint)plain.Length, type = 1, pv = pin.AddrOfPinnedObject() };
            var bufs = Marshal.AllocHGlobal(16); Marshal.StructureToPtr(buf, bufs, false);
            var ctx = Marshal.AllocHGlobal(16); Marshal.WriteInt64(ctx, 0x1234); Marshal.WriteInt64(ctx, 8, 0x5678);
            var desc = new SecBufferDesc { ver = 0, count = 1, buffers = bufs };
            var d2 = desc; Task.Run(() => EncryptMessage(ctx, 0, ref d2, 0)).GetAwaiter().GetResult();
            // DecryptMessage through the hook with the same fake context: the real call fails, the 4-argument stub returns its error and the stack stays balanced (a bad ret N would crash the calls below)
            var d3 = desc; var decRc = Task.Run(() => { var a = DecryptMessage(ctx, ref d3, 0, IntPtr.Zero); var b = DecryptMessage(ctx, ref d3, 0, IntPtr.Zero); return a != 0 && b != 0; }).GetAwaiter().GetResult();
            if (!decRc) { bad++; Console.WriteLine("selftest nettap: DecryptMessage on a fake context did not fail as the real call does"); }
            pin.Free(); Marshal.FreeHGlobal(bufs); Marshal.FreeHGlobal(ctx);

            if (!NetTap.Drain(5000)) { bad++; Console.WriteLine("selftest nettap: queue not drained"); }
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var rows = NetHarness.Ingest.Lines(NetHarness.Session + "/net").Select(l => (Dictionary<string, object>)ser.DeserializeObject(l)).ToList();
            string B(byte[] b) => Convert.ToBase64String(b);
            bool Has(string api, string dirn, byte[] data, string peer) => rows.Any(r => r.TryGetValue("api", out var a) && (string)a == api && (string)r["dir"] == dirn
                && r.TryGetValue("sock", out var s) && Convert.ToInt64(s) == sockShown && r.TryGetValue("b64", out var b) && (string)b == B(data) && r.TryGetValue("peer", out var p) && (string)p == peer);
            var peerText = "127.0.0.1:" + shownPort;
            var okMeta = rows.Count > 0 && (string)rows[0]["dir"] == "meta" && (string)rows[0]["note"] == "net-tap-installed";
            var okConnect = rows.Any(r => r.TryGetValue("api", out var a) && (string)a == "connect" && Convert.ToInt64(r["sock"]) == sockShown && (string)r["peer"] == peerText);
            var okSend = Has("send", "send", ping, peerText);
            var okRecv = Has("recv", "recv", pong, peerText);
            // the accepted side of the same exchange lives in this process too and has no known peer (accept is not hooked): only the client side, which knows the endpoint, is excluded
            var okHidden = !rows.Any(r => r.TryGetValue("peer", out var p) && (string)p == "127.0.0.1:" + serverPort);
            var okTls = rows.Any(r => r.TryGetValue("layer", out var l) && (string)l == "tls" && (string)r["api"] == "encrypt" && (string)r["dir"] == "send" && (string)r["ctx"] == "0x1234" && (string)r["b64"] == B(plain));
            var okNoDrop = !rows.Any(r => r.TryGetValue("note", out var n) && (string)n == "dropped") && !rows.Any(r => r.ContainsKey("trunc"));
            var failed = rows.Where(r => r.TryGetValue("note", out var n) && (string)n == "hook-failed").Select(r => (string)r["api"]).ToList();
            foreach (var (name, ok) in new[] { ("meta first record", okMeta), ("connect + peer", okConnect), ("send bytes + peer", okSend), ("recv bytes + peer", okRecv), ("server endpoint not recorded", okHidden), ("tls encrypt plaintext + ctx", okTls), ("nothing dropped or cut", okNoDrop), ("all hooks installed", failed.Count == 0) })
            {
                Console.WriteLine("selftest nettap: " + name + (ok ? " ok" : " FAIL"));
                if (!ok) bad++;
            }
            if (failed.Count > 0) Console.WriteLine("selftest nettap: hooks failed: " + string.Join(",", failed));
            Console.WriteLine("selftest nettap: " + rows.Count + " records received by the fake ingest endpoint, loopback TLS (SslStream) not covered");
        }
        catch (Exception ex) { bad++; Console.WriteLine("selftest nettap: " + ex); }
        return bad;
    }
}
