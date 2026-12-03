using System.Runtime.InteropServices;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// end-to-end: SkynetHookCheck.exe e2e --server URL --id N --src DIR --root DIR
/// The real hook code (session, query, SubscribeItem, DownloadItem worker, package download, extraction, marker, unsubscribe) against a real SKYNET server that has item N imported;
/// every file of the original folder DIR (read-only) must come out byte-identical under ROOT\Content\570\N.
/// </summary>
internal static partial class ContentChecks
{
    public static int E2E(string[] a)
    {
        string? Opt(string n) { for (var i = 0; i < a.Length - 1; i++) if (a[i] == n) return a[i + 1]; return null; }
        var url = Opt("--server"); var idText = Opt("--id"); var src = Opt("--src"); var root = Opt("--root");
        if (url == null || idText == null || src == null || root == null || !ulong.TryParse(idText, out var id)) { Console.Error.WriteLine("e2e --server URL --id N --src DIR --root DIR"); return 2; }
        _bad = 0; _checks = 0;
        Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-e2e"));
        var tmp = Path.Combine(Path.GetTempPath(), "skynet-e2e-" + Guid.NewGuid().ToString("N").Substring(0, 8)); Directory.CreateDirectory(tmp);
        N.DataDir = tmp;
        Srv.C = new Cfg { AppId = 570, ReportedAppId = 570, AccountId = 88001, Language = "english", Server = url, Persona = "e2e", Instance = "e2e-1", Role = "client" };
        Check(Srv.EnsureSession(8000), "real session established");
        SteamUGC.WorkshopRoot = root;
        var o = Obj("STEAMUGC_INTERFACE_VERSION021");
        var cbs = new List<Hub.Pending>();
        // the dialog's listing
        var h = Call(o, "CreateQueryAllUGCRequestPage", 10, 10, 570, 570, 1); Call(o, "AddRequiredTag", h, (long)Str("Bot Script"));
        var s = Send(o, h); var det = Buf(9800);
        Check(ResOf(s) == 1 && NumOf(s) >= 1, "listing through the real server: " + NumOf(s) + " row(s)");
        var found = false; for (uint i = 0; i < NumOf(s); i++) { Call(o, "GetQueryUGCResult", h, i, (long)det); if ((ulong)Marshal.ReadInt64(det, 0) == id) found = true; }
        Check(found, "item " + id + " is in the listing"); Call(o, "ReleaseQueryUGCRequest", h);
        var c = (ulong)Call(o, "SubscribeItem", (long)id); SteamUGC.Drain(); var r = Result(c, 1313, 16);
        Check(r != null && BitConverter.ToInt32(r, 0) == 1, "SubscribeItem completes with OK");
        var seen = new List<int>(); var end = Environment.TickCount + 60000; var last = -1;
        while (Environment.TickCount < end) { var st = (int)Call(o, "GetItemState", (long)id); if (st != last) { seen.Add(st); last = st; Console.WriteLine("state " + st + " at " + Environment.TickCount % 100000); } Call(o, "DownloadItem", (long)id, 1); if (st == 5) break; Thread.Sleep(100); }
        Check(last == 5, "state reaches Subscribed|Installed (5); sequence " + string.Join(" -> ", seen));
        var folder = Path.Combine(root, "Content", "570", id.ToString());
        var fb = Buf(520); var sz = Buf(16); var ts = Buf(16);
        Check(Call(o, "GetItemInstallInfo", (long)id, (long)sz, (long)fb, 512, (long)ts) == 1 && Ansi(fb) == folder, "GetItemInstallInfo returns the SKYNET folder: " + Ansi(fb));
        long total = 0, files = 0, mism = 0, missing = 0;
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = f.Substring(src.TrimEnd('\\').Length + 1); var d = Path.Combine(folder, rel); files++;
            if (!File.Exists(d)) { missing++; Console.WriteLine("missing " + rel); continue; }
            var x = File.ReadAllBytes(f); var y = File.ReadAllBytes(d); total += x.Length;
            if (!x.SequenceEqual(y)) { mism++; Console.WriteLine("differs " + rel); }
        }
        var extra = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length - files;
        Check(files > 0 && missing == 0 && mism == 0 && extra == 0, files + " files (" + total + " bytes): missing " + missing + ", different " + mism + ", extra " + extra);
        Check(Marshal.ReadInt64(sz) == total, "install size on disk = sum of the file sizes (" + Marshal.ReadInt64(sz) + ")");
        cbs.AddRange(Drain(false));
        Check(cbs.Count(p => p.Id == 3406 && BitConverter.ToUInt64(p.Data, 8) == id && BitConverter.ToInt32(p.Data, 16) == 1) >= 1 && cbs.Count(p => p.Id == 3405 && BitConverter.ToUInt64(p.Data, 8) == id) == 1, "DownloadItemResult_t OK and ItemInstalled_t posted");
        Console.WriteLine("marker: " + File.ReadAllText(Path.Combine(root, "_skynet-state", id + ".json")));
        var cu = (ulong)Call(o, "UnsubscribeItem", (long)id); SteamUGC.Drain();
        Check(!Directory.Exists(folder) && !File.Exists(Path.Combine(root, "_skynet-state", id + ".json")) && Call(o, "GetItemState", (long)id) == 0, "unsubscribe through the real server removes the install and the marker");
        Console.WriteLine("e2e: " + _checks + " checks" + (_bad == 0 ? " ok" : " FAIL"));
        try { Directory.Delete(tmp, true); } catch { }
        return _bad == 0 ? 0 : 1;
    }
}
