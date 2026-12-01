using System.Runtime.InteropServices;
using SKYNET.Capture;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest gcbridge: the emulated game coordinator path (GcBridge, the fake ISteamGameCoordinator) records the messages between the game and the emulated coordinator, in both directions,
/// in the record format of GcTap, to the gc file of the session on the fake ingest endpoint. The server of the hook points at a closed port, so the exchange itself goes nowhere.
/// </summary>
internal static class GcBridgeChecks
{
    private static int _bad;
    private static void Check(string name, bool ok, string detail = "")
    {
        if (!ok) _bad++;
        Console.WriteLine("selftest gcbridge: " + name + (ok ? " ok" : " FAIL" + (detail.Length > 0 ? " (" + detail + ")" : "")));
    }

    public static int Run()
    {
        _bad = 0;
        var setup = NetHarness.Setup();
        if (setup != null) { Console.WriteLine("selftest gcbridge: setup failed: " + setup); return 1; }
        var oldCfg = Srv.C;
        var send = Marshal.AllocHGlobal(16);
        var recv = Marshal.AllocHGlobal(64);
        var pType = Marshal.AllocHGlobal(4);
        var pSize = Marshal.AllocHGlobal(4);
        try
        {
            Srv.C = new Cfg { Server = "http://127.0.0.1:1/", Role = "client" };
            const string session = NetHarness.Session + "-gcbridge";
            var up = new CaptureUploader(NetHarness.Ingest.Url(session, "gc"));
            GcBridge.StartRecording(up.Enqueue);
            var o = new IfaceObj { Spec = "SteamGameCoordinator001" };

            var outbound = new byte[] { 0x0C, 0x0F, 0x00, 0x80, 0, 0, 0, 0, 9, 8, 7, 6 };   // type 3852 with the protobuf flag, empty header, 4 body bytes
            Marshal.Copy(outbound, 0, send, outbound.Length);
            var r = GcBridge.SendMessage(o, 0x80000000u | 3852, send, (uint)outbound.Length);
            Check("send is accepted", r == 0);

            var inbound = new byte[] { 1, 2, 3, 4, 5 };
            GcBridge.PushServerMessage(7001, inbound, ulong.MaxValue, false);
            Check("message is available", GcBridge.IsMessageAvailable(o, pSize) == 1 && Marshal.ReadInt32(pSize) == inbound.Length);
            Check("retrieve returns it", GcBridge.RetrieveMessage(o, pType, recv, 64, pSize) == 0 && Marshal.ReadInt32(pSize) == inbound.Length);

            Check("records flushed to the server", up.Flush(10000));
            var lines = NetHarness.Ingest.Lines(session + "/gc");
            Check("send record", lines.Any(l => l.Contains("\"dir\":\"send\",\"type\":3852,\"proto\":true,\"size\":12,\"b64\":\"" + Convert.ToBase64String(outbound) + "\"")), string.Join(" | ", lines));
            Check("recv record", lines.Any(l => l.Contains("\"dir\":\"recv\",\"type\":7001,\"proto\":false,\"size\":5,\"b64\":\"" + Convert.ToBase64String(inbound) + "\"")), string.Join(" | ", lines));
            Check("send comes before recv", lines.ToList().FindIndex(l => l.Contains("\"dir\":\"send\"")) < lines.ToList().FindIndex(l => l.Contains("\"dir\":\"recv\"")));
            Thread.Sleep(2000);
        }
        catch (Exception ex) { _bad++; Console.WriteLine("selftest gcbridge: " + ex); }
        finally
        {
            Srv.C = oldCfg;
            Marshal.FreeHGlobal(send); Marshal.FreeHGlobal(recv); Marshal.FreeHGlobal(pType); Marshal.FreeHGlobal(pSize);
        }
        return _bad;
    }
}
