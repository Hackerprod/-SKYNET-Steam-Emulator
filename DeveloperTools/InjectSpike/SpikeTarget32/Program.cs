using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// S0b spike target. Usage: SpikeTarget32 [--seconds N] [--lazy-dll path] [--child] [--shell <text>]
//   --child      spawns itself (an x86 child, --seconds 25) from the main thread after 4 s
//   --lazy-dll   LoadLibraryW of the DLL after 5 s (load-order proof; the DLL is not called)
//   --shell      calls ShellExecuteW / ShellExecuteExW / CreateProcessW with <text> (safety-detour unit run; use non-existent paths only)
// The log goes to %SPIKE_OUT%\target_<pid>.log (stdout when unset).
internal static class Program
{
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr ShellExecuteW(IntPtr h, string verb, string file, string args, string dir, int show);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize, fMask; public IntPtr hwnd; public string lpVerb, lpFile, lpParameters, lpDirectory; public int nShow; public IntPtr hInstApp, lpIDList;
        public string lpClass; public IntPtr hkeyClass; public int dwHotKey; public IntPtr hIcon, hProcess;
    }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string r, d, t; public int x, y, xs, ys, xc, yc, fa, fl; public short sw, cbr; public IntPtr r2, hi, ho, he;
    }

    private static StreamWriter _log;
    private static readonly object Gate = new object();
    private static void Log(string s)
    {
        lock (Gate)
        {
            var line = DateTime.UtcNow.ToString("HH:mm:ss.fff") + " " + s;
            if (_log != null) _log.WriteLine(line); else Console.WriteLine(line);
        }
    }

    private static int Main(string[] args)
    {
        int seconds = 90; string lazy = null, shell = null; bool child = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seconds") seconds = int.Parse(args[++i]);
            else if (args[i] == "--lazy-dll") lazy = args[++i];
            else if (args[i] == "--child") child = true;
            else if (args[i] == "--shell") shell = args[++i];
        }
        var outDir = Environment.GetEnvironmentVariable("SPIKE_OUT");
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
            _log = new StreamWriter(new FileStream(Path.Combine(outDir, "target_" + Process.GetCurrentProcess().Id + ".log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        Log("target up pid " + Process.GetCurrentProcess().Id + " IntPtr.Size " + IntPtr.Size + " seconds " + seconds + (child ? " (spawns a child)" : ""));
        var end = DateTime.UtcNow.AddSeconds(seconds);
        for (int t = 0; t < 3; t++)
        {
            var th = new Thread(() =>
            {
                long n = 0;
                while (DateTime.UtcNow < end) { for (int k = 0; k < 20; k++) { GetTickCount(); n++; } Thread.Sleep(3); }
                Log("thread " + Thread.CurrentThread.ManagedThreadId + " calls " + n);
            }) { IsBackground = true };
            th.Start();
        }
        if (shell != null) Shell(shell);
        var started = Stopwatch.StartNew();
        bool lazyDone = false, childDone = false;
        while (DateTime.UtcNow < end)
        {
            if (lazy != null && !lazyDone && started.ElapsedMilliseconds > 5000)
            {
                lazyDone = true;
                var h = LoadLibraryW(lazy);
                Log("lazy LoadLibraryW " + lazy + " -> 0x" + h.ToInt32().ToString("X") + " err " + Marshal.GetLastWin32Error());
            }
            if (child && !childDone && started.ElapsedMilliseconds > 4000)
            {
                childDone = true;
                try
                {
                    var psi = new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "--seconds 25") { UseShellExecute = false };
                    var p = Process.Start(psi);
                    Log("child started pid " + p.Id);
                }
                catch (Exception ex) { Log("child start failed: " + ex.Message); }
            }
            Thread.Sleep(100);
        }
        Log("target done");
        return 0;
    }

    private static void Shell(string text)
    {
        var r = ShellExecuteW(IntPtr.Zero, "open", text, null, null, 0);
        Log("ShellExecuteW '" + text + "' -> " + r.ToInt32() + " err " + Marshal.GetLastWin32Error());
        var i = new SHELLEXECUTEINFO { cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO)), lpVerb = "open", lpFile = text, nShow = 0 };
        var ok = ShellExecuteExW(ref i);
        Log("ShellExecuteExW '" + text + "' -> " + ok + " err " + Marshal.GetLastWin32Error());
        var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)) };
        PROCESS_INFORMATION pi;
        var exe = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "skynet-spike-nonexistent", "steam.exe");   // never exists: even an unblocked call cannot start anything
        var ok2 = CreateProcessW(null, new StringBuilder("\"" + exe + "\""), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out pi);
        Log("CreateProcessW '" + exe + "' -> " + ok2 + " err " + Marshal.GetLastWin32Error());
    }
}
