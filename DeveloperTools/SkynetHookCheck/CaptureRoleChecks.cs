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
        }
        catch (Exception ex) { _bad++; Console.WriteLine("selftest capturerole: " + ex); }
        finally { GC.KeepAlive(send); GC.KeepAlive(retrieve); }
        return _bad;
    }
}
