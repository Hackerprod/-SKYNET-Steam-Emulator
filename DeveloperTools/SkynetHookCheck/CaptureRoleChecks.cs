using System.Runtime.InteropServices;
using SKYNET.Capture;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest capturerole: the role string of the injected hook names the recorders (CaptureRole.Parse), and the role armed by NetHarness ("capture:gc,net", both recorders of one session, the code
/// the injected hook runs) sends the game coordinator messages of a fake interface to the fake ingest endpoint's gc file while the network recorder and the relay (the netrelay and nettap checks)
/// send theirs to the net file of the same session. No emulator piece is armed by the role.
/// </summary>
internal static class CaptureRoleChecks
{
    private static int _bad;
    private static void Check(string name, bool ok, string detail = "")
    {
        if (!ok) _bad++;
        Console.WriteLine("selftest capturerole: " + name + (ok ? " ok" : " FAIL" + (detail.Length > 0 ? " (" + detail + ")" : "")));
    }

    private static bool Parses(string role, bool gc, bool net)
    {
        try { var r = CaptureRole.Parse(role); return r.Gc == gc && r.Net == net; } catch { return false; }
    }

    private static bool Rejects(string role)
    {
        try { CaptureRole.Parse(role); return false; } catch (ArgumentException) { return true; }
    }

    [DllImport("ws2_32.dll", SetLastError = true)] private static extern IntPtr socket(int af, int type, int protocol);
    [DllImport("ws2_32.dll", SetLastError = true)] private static extern int ioctlsocket(IntPtr s, int cmd, ref uint arg);
    [DllImport("ws2_32.dll", SetLastError = true)] private static extern int connect(IntPtr s, byte[] name, int len);
    [DllImport("ws2_32.dll")] private static extern int closesocket(IntPtr s);

    /// <summary>
    /// What the game sees of a hooked connect: the result and the error it reads right after it. A managed detour used to return with the last error cleared (the CLR does that when a
    /// detour returns to native code), so a non-blocking connect that was redirected to the relay read WSAEWOULDBLOCK as 0: curl called it a failed connect (error 7) and the relay's
    /// preamble was dropped. The native stub of NetThunk gives the error back.
    /// </summary>
    private static (int Rc, int Err) NonBlockingConnect(int family, byte[] addr)
    {
        var s = socket(family, 1, 6);
        try
        {
            uint on = 1; ioctlsocket(s, unchecked((int)0x8004667E), ref on);
            var rc = connect(s, addr, addr.Length);
            return (rc, System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
        finally { closesocket(s); }
    }

    private static bool IniKeys(string text, out HookConfig cfg)
    {
        var path = Path.Combine(Path.GetTempPath(), "skynet-hookcheck-" + Guid.NewGuid().ToString("N") + ".ini");
        try { File.WriteAllText(path, text); cfg = HookConfig.Resolve(path, "client", ""); return true; }
        catch { cfg = null!; return false; }
        finally { try { File.Delete(path); } catch { } }
    }

    public static int Run()
    {
        _bad = 0;
        Check("role names", Parses("capture:gc", true, false) && Parses("capture:net", false, true) && Parses("capture:gc,net", true, true) && Parses("capture:net,gc", true, true));
        Check("bad roles rejected", Rejects("capture") && Rejects("capture:") && Rejects("capture:gc,x") && Rejects("client"));
        Check("capture roles recognised, emulator roles not", CaptureRole.Is("capture") && CaptureRole.Is("capture:net") && !CaptureRole.Is("client") && !CaptureRole.Is("dedicated"));

        var setup = NetHarness.Setup();
        if (setup != null) { Console.WriteLine("selftest capturerole: setup failed: " + setup); return 1; }
        var vtable = Marshal.AllocHGlobal(3 * IntPtr.Size);
        var obj = Marshal.AllocHGlobal(IntPtr.Size);
        var buf = Marshal.AllocHGlobal(16);
        GcTap.SendDelegate send = (self, type, data, size) => 7;
        GcTap.RetrieveDelegate retrieve = (IntPtr self, ref uint type, IntPtr dest, uint destSize, ref uint size) => 2;
        try
        {
            Marshal.WriteIntPtr(vtable, 0, Marshal.GetFunctionPointerForDelegate(send));
            Marshal.WriteIntPtr(vtable, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteIntPtr(vtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(retrieve));
            Marshal.WriteIntPtr(obj, vtable);
            Marshal.WriteInt64(buf, 0x0807060504030201);
            NetHarness.Tap.Bind(obj);
            Check("gc send passes the result through", NetHarness.Tap.SendDetour(obj, 0x80000000 | 4004, buf, 8) == 7);

            var gc = new string[0];
            for (var i = 0; i < 400 && gc.Length == 0; i++) { gc = NetHarness.Ingest.Lines(NetHarness.Session + "/gc"); if (gc.Length == 0) Thread.Sleep(25); }
            Check("gc record reached the session's gc file", gc.Any(l => l.Contains("\"dir\":\"send\",\"type\":4004,\"proto\":true,\"size\":8,\"b64\":\"" + Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }) + "\"")), string.Join(" | ", gc));
            Check("net recorder installed in the same session", NetHarness.Ingest.Lines(NetHarness.Session + "/net").Any(l => l.Contains("net-tap-installed")));
            Check("relay installed without failures", NetRelay.Failures.Count == 0);
            Check("relay port with captureNet=false installs the relay and not NetTap", NetHarness.RelayOnlyNetRelayFailures == 0 && !NetHarness.RelayOnlyNetTap
                && NetHarness.RelayOnlyReports.Any(r => r.StartsWith("I net relay armed")) && !NetHarness.RelayOnlyReports.Any(r => r.Contains("network recorder")), string.Join(" | ", NetHarness.RelayOnlyReports));
            Check("the role (captureNet=true) adds NetTap after the relay-only install", NetTap.IsInstalled);
            Check("ini keys: Session + RelayPort without Net", IniKeys("[Capture]\nSession = s1\nRelayPort = 4321\n", out var c1) && c1.CaptureSession == "s1" && c1.RelayPort == 4321 && !c1.CaptureNet && !c1.CaptureGc);
            Check("ini keys: Net and Gc parsed", IniKeys("[Capture]\nSession = s2\nNet = true\nGc = true\nRelayPort = 7\n", out var c2) && c2.CaptureNet && c2.CaptureGc && c2.RelayPort == 7);
            Check("ini keys: no [Capture] section, invalid port ignored", IniKeys("[Game Settings]\nAppId = 5\n", out var c3) && c3.CaptureSession.Length == 0 && c3.RelayPort == 0 && !c3.CaptureNet
                && IniKeys("[Capture]\nSession = s\nRelayPort = 70000\n", out var c4) && c4.RelayPort == 0);

            Check("ini keys: Hosts list", IniKeys("[Capture]\nSession = s\nRelayPort = 5\nHosts = a.test,*.B.test\n", out var c5) && c5.RelayHosts.SequenceEqual(new[] { "a.test", "*.b.test" }) && c3.RelayHosts.Length == 0);
            var redirected = new byte[16]; redirected[0] = 2; redirected[2] = 0x01; redirected[3] = 0xBB; redirected[4] = 203; redirected[5] = 0; redirected[6] = 113; redirected[7] = 7;
            var nb = Task.Run(() => NonBlockingConnect(2, redirected)).GetAwaiter().GetResult();      // not on this thread: it installed the hooks and is excluded from them
            Check("non-blocking connect redirected to the relay: the game reads WSAEWOULDBLOCK", nb.Rc == -1 && nb.Err == 10035, "rc " + nb.Rc + " err " + nb.Err);
            var global6 = new byte[28]; global6[0] = 23; global6[2] = 0x01; global6[3] = 0xBB; global6[8] = 0x20; global6[9] = 0x01; global6[10] = 0x0d; global6[11] = 0xb8; global6[23] = 1;
            var v6 = Task.Run(() => NonBlockingConnect(23, global6)).GetAwaiter().GetResult();
            Check("connect to a global IPv6 address: the game reads WSAENETUNREACH", v6.Rc == -1 && v6.Err == 10051, "rc " + v6.Rc + " err " + v6.Err);
        }
        catch (Exception ex) { _bad++; Console.WriteLine("selftest capturerole: " + ex); }
        finally { GC.KeepAlive(send); GC.KeepAlive(retrieve); }
        return _bad;
    }
}
