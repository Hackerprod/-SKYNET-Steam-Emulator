using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.DiagFixture;

/// <summary>
/// SkynetDiagFixture.exe &lt;mode&gt; [seconds]: a stand-in for a game, started by the launcher's `--verify-diag`. The scripted hook log goes to `&lt;exe folder&gt;\SKYNET\steam_api.log`
/// (child: `steam_api.pid&lt;pid&gt;.log`) in the format of the real hook (`seconds [tid] message`).
///   ok            armed, session ok, a GC exchange that is answered; runs `seconds` (default 8), exit 0
///   exit-early    exit 0 at once, no log
///   crash         armed, then ends with exit code 0xC0000005
///   fatal         armed, `ERROR SHIM-FATAL`, exit 1
///   bootstrapper  starts `child` and ends after 0.5 s (the child continues)
///   child         what a hooked child writes (steam_api.pid&lt;pid&gt;.log), runs `seconds`
///   idle          armed, session ok, then silence at ~0 % CPU
///   busy          armed, then silence while burning CPU
///   nogc200       `GC SendMessage` and `GC exchange status=200` but never a `GC Retrieve` (what a disabled coordinator looks like)
///   nogc-status0  `GC SendMessage` and three `GC exchange status=0 bytes=-1`
///   noserver      three `HTTP GET api/friends failed: WebException`
///   ugc           three `[UGC] GET api/workshop/... -> HTTP 500`
///   hookdead      armed, hits file rewritten for 1 s and then never again
///   hang          a window whose thread stops pumping messages (see below), log silent
///   hangbusy      like hang but the thread burns CPU
///   hangloop      like hang, but the thread keeps writing the log
///   unhang        a window that stops pumping for 3 s and then pumps again
///   elevated-ish  (not used)
/// </summary>
internal static class Program
{
    private static readonly Stopwatch T = Stopwatch.StartNew();
    private static string _dir = "";
    private static string _log = "";

    [STAThread]
    private static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "ok";
        var seconds = args.Length > 1 && double.TryParse(args[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 8;
        var exe = Process.GetCurrentProcess().MainModule!.FileName;
        _dir = Path.Combine(Path.GetDirectoryName(exe)!, "SKYNET");
        Directory.CreateDirectory(_dir);
        var pid = Process.GetCurrentProcess().Id;
        _log = Path.Combine(_dir, mode == "child" || args.Contains("--child") ? "steam_api.pid" + pid + ".log" : "steam_api.log");

        switch (mode)
        {
            case "exit-early": return 0;
            case "ok": Hello(); W("session ok steamId=76561198000001000 persona=Tester"); W("GC SendMessage type=1 size=10"); W("GC exchange msg=1 status=200 bytes=20"); W("GC Retrieve type=1 size=20"); return Run(seconds, true);
            case "crash": Hello(); return Terminate(0xC0000005);
            case "fatal": Hello(); W("ERROR SHIM-FATAL install/arm failed, the launch is aborted: System.Exception: scripted"); return 1;
            case "bootstrapper":
                Process.Start(new ProcessStartInfo(exe, "child " + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)) { UseShellExecute = false });
                Thread.Sleep(500); return 0;
            case "child": Hello(); W("session ok steamId=76561198000001000 persona=Tester"); return Run(seconds, true);
            case "idle": Hello(); W("session ok steamId=76561198000001000 persona=Tester"); return Run(seconds, false);
            case "busy": Hello(); W("session ok steamId=76561198000001000 persona=Tester"); return Burn(seconds);
            case "nogc200": Hello(); W("session ok steamId=76561198000001000 persona=Tester"); W("GC SendMessage type=5 size=12"); W("GC exchange msg=5 status=200 bytes=2"); return Run(seconds, false);
            case "nogc-status0":
                Hello(); W("session ok steamId=76561198000001000 persona=Tester"); W("GC SendMessage type=5 size=12");
                for (var i = 0; i < 3; i++) W("GC exchange msg=5 status=0 bytes=-1");
                return Run(seconds, false);
            case "noserver":
                Hello();
                for (var i = 0; i < 3; i++) W("HTTP GET api/friends failed: WebException");
                return Run(seconds, false);
            case "ugc":
                Hello(); W("session ok steamId=76561198000001000 persona=Tester");
                for (var i = 0; i < 3; i++) W("[UGC] GET api/workshop/items/12 -> HTTP 500");
                return Run(seconds, false);
            case "hookdead":
            {
                Hello(); W("session ok steamId=76561198000001000 persona=Tester");
                var end = T.Elapsed.TotalSeconds + 1;
                while (T.Elapsed.TotalSeconds < end) { File.WriteAllText(Path.Combine(_dir, "steam_api.hits.tsv"), "interface\tmethod\thits\toverride\tfirst_caller\n"); Thread.Sleep(100); }
                return Run(seconds, false);
            }
            default: return Windows.Run(mode, seconds, _log, W, Hello);
        }
    }

    private static int Run(double seconds, bool chatty)
    {
        var end = T.Elapsed.TotalSeconds + seconds; var n = 0;
        while (T.Elapsed.TotalSeconds < end)
        {
            Thread.Sleep(chatty ? 200 : 100);
            if (chatty) { File.WriteAllText(Path.Combine(_dir, "steam_api.hits.tsv"), "interface\tmethod\thits\toverride\tfirst_caller\n"); if (++n % 5 == 0) W("shim stats: iat=1 calls=" + n); }
        }
        return 0;
    }

    private static int Burn(double seconds)
    {
        var end = T.Elapsed.TotalSeconds + seconds; long x = 0;
        while (T.Elapsed.TotalSeconds < end) x += Environment.TickCount;
        return x == 1 ? 1 : 0;
    }

    private static void Hello()
    {
        var pid = Process.GetCurrentProcess().Id;
        W("hook up in pid " + pid + " config: Role=client ini=C:\\Users\\Someone\\Games\\Fixture\\SKYNET\\steam_api.ini ClientInstanceId=abc123SECRETinstance AppId=1 ReportedAppId=1 lang=english account=1000 persona=Secret Person server=http://192.168.1.50:27080/ logSuffix=");
        W("shim armed: iat-slots=14 via=init module=0x7FF000000000 C:\\Other\\Place\\steam_api64.dll");
        W("shim armed: 14 IAT slots in 1 module(s)");
    }

    internal static void W(string msg)
    {
        try
        {
            using var fs = new FileStream(_log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var b = Encoding.UTF8.GetBytes(T.Elapsed.TotalSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + " [1] " + msg + "\r\n");
            fs.Write(b, 0, b.Length);
        }
        catch { }
    }

    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr h, uint code);
    private static int Terminate(uint code) { TerminateProcess(Process.GetCurrentProcess().Handle, code); return 0; }
}
