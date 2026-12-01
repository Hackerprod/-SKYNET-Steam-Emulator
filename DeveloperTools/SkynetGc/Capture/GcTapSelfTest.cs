using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Capture;

namespace SKYNET.Gc.Capture;

/// <summary>
/// selftest of the shared recorder (Shared\GcTap.cs), no game and no injection: a fake interface object whose send and retrieve methods are managed
/// delegates is bound to a tap, the two detours are called with known buffers, and the JSON-lines file is compared with the expected records
/// (type masked with 0x7FFFFFFF, proto flag from the top bit, size, exact base64 body; a retrieve that returns non-zero is not recorded; results pass through).
/// </summary>
internal static class GcTapSelfTest
{
    private static int _ok, _fail;

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond) _ok++; else { _fail++; Console.WriteLine("FAIL " + name + (detail.Length > 0 ? ": " + detail : "")); }
    }

    public static int Run()
    {
        var path = Path.Combine(Path.GetTempPath(), "skynet-gctap-selftest-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var body = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        var pending = new byte[] { 0xAA, 0xBB, 0xCC };
        var results = new Queue<int>(new[] { 0, 2 });
        GcTap.SendDelegate send = (self, type, data, size) => 7;
        GcTap.RetrieveDelegate retrieve = (IntPtr self, ref uint type, IntPtr dest, uint destSize, ref uint size) =>
        {
            var r = results.Dequeue();
            if (r == 0) { Marshal.Copy(pending, 0, dest, pending.Length); type = 0x80000000 | 5001; size = (uint)pending.Length; }
            return r;
        };
        var vtable = Marshal.AllocHGlobal(3 * IntPtr.Size);
        var obj = Marshal.AllocHGlobal(IntPtr.Size);
        var buf = Marshal.AllocHGlobal(64);
        try
        {
            Marshal.WriteIntPtr(vtable, 0 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(send));
            Marshal.WriteIntPtr(vtable, 1 * IntPtr.Size, IntPtr.Zero);
            Marshal.WriteIntPtr(vtable, 2 * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(retrieve));
            Marshal.WriteIntPtr(obj, vtable);
            Marshal.Copy(body, 0, buf, body.Length);

            var tap = new GcTap(line => File.AppendAllText(path, line));
            tap.Bind(obj);
            Check("send passes the result through", tap.SendDetour(obj, 0x80000000 | 4004, buf, (uint)body.Length) == 7);
            uint t = 0, s = 0;
            Check("retrieve result 0 passes through", tap.RetrieveDetour(obj, ref t, buf, 64, ref s) == 0 && s == 3);
            Check("retrieve result 2 passes through", tap.RetrieveDetour(obj, ref t, buf, 64, ref s) == 2);

            var lines = File.ReadAllLines(path);
            Check("two records (the failed retrieve is not recorded)", lines.Length == 2, "lines=" + lines.Length);
            if (lines.Length == 2)
            {
                var b64 = Convert.ToBase64String(body);
                Check("send record", lines[0].Contains("\"dir\":\"send\",\"type\":4004,\"proto\":true,\"size\":10,\"b64\":\"" + b64 + "\""), lines[0]);
                Check("recv record", lines[1].Contains("\"dir\":\"recv\",\"type\":5001,\"proto\":true,\"size\":3,\"b64\":\"" + Convert.ToBase64String(pending) + "\""), lines[1]);
                Check("records start with the time field", lines[0].StartsWith("{\"t\":") && lines[1].StartsWith("{\"t\":"));
            }
            Check("send of a non-proto type", tap.SendDetour(obj, 12, IntPtr.Zero, 0) == 7 && File.ReadAllLines(path).Last().Contains("\"type\":12,\"proto\":false,\"size\":0}"));
            GC.KeepAlive(send); GC.KeepAlive(retrieve);
        }
        finally
        {
            Marshal.FreeHGlobal(vtable); Marshal.FreeHGlobal(obj); Marshal.FreeHGlobal(buf);
            try { File.Delete(path); } catch { }
        }
        Console.WriteLine("gc-tap selftest: " + _ok + " passed, " + _fail + " failed");
        return _fail == 0 ? 0 : 1;
    }
}
