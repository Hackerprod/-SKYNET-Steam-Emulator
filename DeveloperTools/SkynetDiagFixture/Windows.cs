using System.Diagnostics;
using System.Windows.Forms;

namespace SKYNET.DiagFixture;

/// <summary>The window modes: a form whose UI thread stops pumping messages (Windows then flags it "not responding" after about 5 s and puts a ghost window over it).</summary>
internal static class Windows
{
    internal static int Run(string mode, double seconds, string log, Action<string> w, Action hello)
    {
        hello();
        w("session ok steamId=76561198000001000 persona=Tester");
        if (mode == "hangchild")
        {
            var exe = Process.GetCurrentProcess().MainModule!.FileName;
            Process.Start(new ProcessStartInfo(exe, "hang " + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " --child") { UseShellExecute = false });
            Thread.Sleep((int)(seconds * 1000));
            return 0;
        }
        Application.EnableVisualStyles();
        var form = new Form { Text = "SKYNET diag fixture " + mode, Width = 400, Height = 200, StartPosition = FormStartPosition.Manual, Left = 60, Top = 60 };
        var done = false;
        form.Shown += (_, _) =>
        {
            w("window ready hwnd=0x" + form.Handle.ToString("X"));
            var t = new System.Windows.Forms.Timer { Interval = 1200 };
            t.Tick += (_, _) =>
            {
                t.Stop();
                switch (mode)
                {
                    case "hang": Thread.Sleep((int)(seconds * 1000)); break;                       // no pumping, no CPU, no log
                    case "unhang": Thread.Sleep(3000); break;                                      // a short freeze, then pumping again
                    case "hangbusy": { var end = Stopwatch.StartNew(); long x = 0; while (end.Elapsed.TotalSeconds < seconds) x += Environment.TickCount; if (x == 1) w("x"); break; }
                    case "hangloop": { var end = Stopwatch.StartNew(); var n = 0; while (end.Elapsed.TotalSeconds < seconds) { Thread.Sleep(100); w("loading step " + n++); } break; }
                }
                if (mode != "unhang" && mode != "window") { done = true; form.Close(); }
            };
            t.Start();
            if (mode == "unhang" || mode == "window")
            {
                var stop = new System.Windows.Forms.Timer { Interval = (int)(seconds * 1000) };
                stop.Tick += (_, _) => { done = true; form.Close(); };
                stop.Start();
            }
        };
        Application.Run(form);
        return done ? 0 : 0;
    }
}
