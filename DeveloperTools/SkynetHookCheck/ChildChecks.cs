using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook.Check;

/// <summary>
/// selftest childhook / libwatch: the two system hooks of the hook assembly, against copies of system executables and DLLs in a temp "game folder" (no game files).
/// childhook injects the real hook into real child processes (RemoteHooking.Inject from the hooked checker process), so it needs EasyHook64.dll (EasyHook32.dll in the x86 build) beside the checker.
/// </summary>
internal static class ChildChecks
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo { public int cb; public string? reserved, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, res2; public IntPtr res2p, hIn, hOut, hErr; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcInfo { public IntPtr hProcess, hThread; public int pid, tid; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref StartupInfo si, out ProcInfo pi);
    [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string n);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr LoadLibraryA(string n);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr h);

    private static readonly string LogFile = Path.Combine(Path.GetTempPath(), "skynet-hook-selftest", "steam_api.log");

    private static string LogFrom(long offset)
    {
        try
        {
            Log.Flush(5000);
            using var f = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            f.Seek(offset, SeekOrigin.Begin);
            return new StreamReader(f, Encoding.UTF8).ReadToEnd();
        }
        catch { return ""; }
    }
    private static long LogLength() { try { Log.Flush(5000); return new FileInfo(LogFile).Length; } catch { return 0; } }

    private static ProcInfo Create(string exe, string args, uint flags)
    {
        var si = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
        if (!CreateProcessW(exe, new StringBuilder("\"" + exe + "\" " + args), IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, null, ref si, out var pi)) throw new Exception("CreateProcess failed " + Marshal.GetLastWin32Error());
        return pi;
    }

    private static bool Exited(IntPtr h, uint ms, out uint code) { code = 0; return WaitForSingleObject(h, ms) == 0 && GetExitCodeProcess(h, out code); }

    public static int Run()
    {
        var bad = 0;
        bad += Pure();
        // the hooks skip the thread that installed them (EasyHook ACL), so the checks run on another thread
        var game = Path.Combine(Path.GetTempPath(), "skynet-childhook", "game");
        Directory.CreateDirectory(Path.Combine(game, "SKYNET"));
        ShimImports.Install();
        LibraryWatch.Install();
        ChildProcessHook.Install(Path.Combine(game, "SKYNET"), "client", "");
        foreach (var check in new Func<int>[] { LibraryWatchCheck, ChildHookCheck })
        {
            var n = 0; var t = new Thread(() => n = check()); t.Start(); t.Join();
            bad += n;
        }
        return bad;
    }

    private static int Pure()
    {
        var bad = 0;
        void Chk(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("selftest childhook: " + what); } }
        Chk(ChildProcessHook.IsUnderRoot(@"C:\Games\A\sub\x.exe", @"C:\Games\A"), "image under the root");
        Chk(ChildProcessHook.IsUnderRoot(@"c:\games\a\X.EXE", @"C:\Games\A\"), "case and trailing slash");
        Chk(ChildProcessHook.IsUnderRoot(@"\\?\C:\Games\A\x.exe", @"C:\Games\A"), "long-path prefix");
        Chk(!ChildProcessHook.IsUnderRoot(@"C:\Games\AB\x.exe", @"C:\Games\A"), "sibling folder with the same prefix");
        Chk(!ChildProcessHook.IsUnderRoot(@"C:\Games\A\..\B\x.exe", @"C:\Games\A"), ".. escaping the root");
        Chk(!ChildProcessHook.IsUnderRoot(@"C:\Windows\System32\cmd.exe", @"C:\Games\A"), "system folder");
        Chk(!ChildProcessHook.IsUnderRoot("", @"C:\Games\A") && !ChildProcessHook.IsUnderRoot(@"C:\Games\A\x.exe", ""), "empty image or root");
        Chk(ChildProcessHook.ChildSuffix("", 42) == "pid42" && ChildProcessHook.ChildSuffix("ds1", 42) == "ds1.pid42", "child suffix");
#if SKYNET_X86
        Chk(ChildProcessHook.SameBitness(true, true) && !ChildProcessHook.SameBitness(false, true) && ChildProcessHook.SameBitness(false, false), "x86 hook follows WOW64 children only (every process on a 32-bit OS)");
#else
        Chk(ChildProcessHook.SameBitness(false, true) && !ChildProcessHook.SameBitness(true, true), "x64 hook follows native children only");
#endif
        Chk(ChildProcessHook.Followable(0x4) && ChildProcessHook.Followable(0x08000000) && !ChildProcessHook.Followable(0x1) && !ChildProcessHook.Followable(0x2 | 0x4), "followable flags");
        return bad;
    }

    /// <summary>Loads copies of a system DLL named steam_api64.dll / steam_api.dll from a folder nobody scanned: the LoadLibraryExW hook must run Attach on them before the load returns.</summary>
    private static int LibraryWatchCheck()
    {
        var bad = 0; var at = LogLength();
        var src = Path.Combine(Environment.SystemDirectory, "version.dll");
        var dir = Path.Combine(Path.GetTempPath(), "skynet-libwatch"); Directory.CreateDirectory(dir);
        if (!File.Exists(src)) { Console.WriteLine("selftest libwatch: SKIPPED (no version.dll)"); return 0; }
        var p64 = Path.Combine(dir, "steam_api64.dll"); var p32 = Path.Combine(dir, "steam_api.dll");
        File.Copy(src, p64, true); File.Copy(src, p32, true);
        var h64 = LoadLibraryW(p64);                  // kernel32 LoadLibraryW -> KernelBase -> the hook
        var l1 = LogFrom(at);
        var h32 = LoadLibraryA(p32);                  // the A variant converts and calls the W one
        var l2 = LogFrom(at);
        if (h64 == IntPtr.Zero || h32 == IntPtr.Zero) { bad++; Console.WriteLine("selftest libwatch: copies did not load"); }
        if (l1.IndexOf("skynet-libwatch\\steam_api64.dll", StringComparison.OrdinalIgnoreCase) < 0) { bad++; Console.WriteLine("selftest libwatch: steam_api64.dll copy was not seen when LoadLibraryW returned"); }
        if (l2.IndexOf("skynet-libwatch\\steam_api.dll", StringComparison.OrdinalIgnoreCase) < 0) { bad++; Console.WriteLine("selftest libwatch: steam_api.dll copy was not seen when LoadLibraryA returned"); }
        var n = LogLength();
        LoadLibraryW(p64); LoadLibraryW("kernel32.dll");
        if (LogLength() != n) { bad++; Console.WriteLine("selftest libwatch: a second load of a handled module logged again"); }
        FreeLibrary(h64); FreeLibrary(h32); FreeLibrary(h64); FreeLibrary(h32);
        Console.WriteLine("selftest libwatch: late-loaded steam_api64.dll / steam_api.dll armed before the load returned" + (bad == 0 ? " ok" : " FAIL") + " (nested load from a DllMain and the implicit-dependency case are exercised by the game run only)");
        return bad;
    }

    private static int ChildHookCheck()
    {
        var bad = 0;
        void Chk(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("selftest childhook: " + what); } }
        var game = Path.Combine(Path.GetTempPath(), "skynet-childhook", "game"); var other = Path.Combine(Path.GetTempPath(), "skynet-childhook", "other");
        try { Directory.Delete(Path.Combine(game, "SKYNET"), true); } catch (DirectoryNotFoundException) { }   // files of earlier runs (legitimate steam_api.pid logs) must not count
        foreach (var d in new[] { game, other, Path.Combine(game, "SKYNET") }) Directory.CreateDirectory(d);
        string Put(string dir, string name, string from) { var p = Path.Combine(dir, name); File.Copy(from, p, true); return p; }
        var sys = Environment.SystemDirectory;   // the folder of this build's own bitness (a 32-bit process is given SysWOW64 by the redirector)
#if SKYNET_X86
        var wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative");   // the other bitness: 64-bit images, seen by a 32-bit process only through Sysnative
#else
        var wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64");
#endif
        var ping = Put(game, "ping.exe", Path.Combine(sys, "ping.exe")); var pingOther = Put(other, "ping.exe", Path.Combine(sys, "ping.exe"));
        var cmd = Put(game, "cmd.exe", Path.Combine(sys, "cmd.exe"));
        var at = LogLength();
        const string Args = "-n 3 127.0.0.1";

        // 1. a child under the game folder: hooked before it runs, runs to completion, writes no file (it armed no steam_api64.dll)
        var sw = Stopwatch.StartNew();
        var pi = Create(ping, Args, 0);
        var took = sw.ElapsedMilliseconds;
        var ok1 = Exited(pi.hProcess, 15000, out var code);
        var log = LogFrom(at);
        Chk(log.Contains("CHILD pid " + pi.pid + " ") && log.Contains("hooked in"), "the child under the game folder was not hooked: " + log.Split('\n').FirstOrDefault(l => l.Contains("CHILD")));
        Chk(ok1 && code == 0, "the hooked child did not run to completion (exit " + code + ")");
        Chk(!Directory.EnumerateFiles(Path.Combine(game, "SKYNET"), "steam_api.pid*").Any(), "an inert child left a file in the SKYNET folder");
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);

        // 2. the caller asked for CREATE_SUSPENDED: the child comes back still suspended (exactly one suspend count), hooked
        at = LogLength();
        pi = Create(ping, Args, 0x4);
        Chk(WaitForSingleObject(pi.hProcess, 500) != 0, "a CREATE_SUSPENDED child ran before the caller resumed it");
        Chk(LogFrom(at).Contains("CHILD pid " + pi.pid + " "), "the CREATE_SUSPENDED child was not hooked");
        Chk(ResumeThread(pi.hThread) == 1, "suspend count of a CREATE_SUSPENDED child is not 1");
        Chk(Exited(pi.hProcess, 15000, out code) && code == 0, "the resumed child did not run to completion");
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);

        // 3. outside the game folder, and a debuggee: not followed, not delayed
        at = LogLength();
        pi = Create(pingOther, Args, 0);
        Chk(Exited(pi.hProcess, 15000, out code) && code == 0, "a child outside the game folder did not run");
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        sw.Restart();
        pi = Create(ping, Args, 0x2 | 0x4);          // DEBUG_ONLY_THIS_PROCESS
        Chk(sw.ElapsedMilliseconds < 3000, "creating a debuggee blocked the caller");
        TerminateProcess(pi.hProcess, 0); CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        Chk(!LogFrom(at).Contains("CHILD"), "an outside or debugged child was followed: " + LogFrom(at));

        // 4. a child of the other bitness under the game folder (32-bit for the x64 hook, 64-bit for the x86 hook) is skipped and logged
        var ping32 = Path.Combine(wow, "ping.exe");
        if (File.Exists(ping32))
        {
            at = LogLength();
            pi = Create(Put(game, "ping32.exe", ping32), Args, 0);
            Chk(Exited(pi.hProcess, 15000, out code) && code == 0, "the other-bitness child did not run");
            Chk(LogFrom(at).Contains("CHILD-SKIP pid " + pi.pid + " "), "the other-bitness child was not skipped and logged");
            CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        }

        // 5. a child of a child: the hooked copy of cmd.exe starts the game-folder ping, which its own hook must follow (its log is steam_api.pid<cmd>.log)
        at = LogLength();
        pi = Create(cmd, "/c \"\"" + ping + "\" " + Args + "\"", 0);
        Chk(Exited(pi.hProcess, 20000, out code), "the intermediate child did not finish");
        var inner = Path.Combine(game, "SKYNET", "steam_api.pid" + pi.pid + ".log");
        Chk(File.Exists(inner) && File.ReadAllText(inner).Contains("hooked in") && File.ReadAllText(inner).Contains("child of pid " + Process.GetCurrentProcess().Id), "the grandchild was not followed by the child's hook (" + inner + ")");
        CloseHandle(pi.hProcess); CloseHandle(pi.hThread);
        Console.WriteLine("selftest childhook: child under the game folder hooked (" + took + " ms to create), suspended caller, outside/debug/other-bitness skipped, grandchild followed" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }
}
