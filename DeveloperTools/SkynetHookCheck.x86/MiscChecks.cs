using System.Diagnostics;
using System.Runtime.InteropServices;
using SKYNET.Client.Services;

namespace SKYNET.Hook.Check;

/// <summary>Launch guards (fail closed) and the module lister used for 32-bit targets.</summary>
internal static unsafe class MiscChecks
{
    private static int _bad;
    private static void Chk(bool ok, string what) { if (!ok) { _bad++; Console.WriteLine("selftest x86: FAIL " + what); } }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo { public int cb; public string? reserved, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, res2; public IntPtr res2p, hIn, hOut, hErr; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcInfo { public IntPtr hProcess, hThread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ShellInfo { public int cbSize, fMask; public IntPtr hwnd; public string? verb, file, parameters, dir; public int show; public IntPtr inst, idList; public string? cls; public IntPtr hkey; public int hotkey; public IntPtr icon, process; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string? app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref StartupInfo si, out ProcInfo pi);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ShellExecuteExW(ref ShellInfo i);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr ShellExecuteW(IntPtr h, string? verb, string file, string? args, string? dir, int show);

    private const string Nowhere = @"C:\skynet-selftest-does-not-exist\";


    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int ThunkD(IntPtr a, int b, int c);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int Thunk10D(int a, int b, int c, int d, int e, int f, int g, int h, int i, int j);
    [DllImport("msvcrt.dll")] private static extern uint _control87(uint value, uint mask);
    [DllImport("kernel32.dll")] private static extern uint GetLastError();
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);
    private static uint _cwInside;

    /// <summary>The x86 NetThunk stub: arguments in order (3 and 10 of them), `ret 4N` balance, the managed call runs with the CLR's 53-bit control word and the caller's is back afterwards, the pending last error is set last.</summary>
    public static int NetThunk()
    {
        _bad = 0;
        var thunk = SKYNET.Hook.NetThunk.Wrap(new ThunkD((a, b, c) => { _cwInside = _control87(0, 0) & 0x30000; SKYNET.Hook.NetThunk.Error(1234); return (int)a + b * 10 + c * 100; }));
        var old = _control87(0, 0) & 0x30000;
        _control87(0x20000, 0x30000);                       // the game left a 24-bit control word
        SetLastError(0);
        var r = thunk((IntPtr)1, 2, 3);
        var err = GetLastError();
        var after = _control87(0, 0) & 0x30000;
        _control87(old, 0x30000);
        Chk(r == 321, "NetThunk x86: three arguments arrive in order (" + r + ")");
        Chk(_cwInside == 0x10000, "NetThunk x86: the managed detour runs with the 53-bit control word (0x" + _cwInside.ToString("X") + ")");
        Chk(after == 0x20000, "NetThunk x86: the caller's control word is back (0x" + after.ToString("X") + ")");
        Chk(err == 1234, "NetThunk x86: the pending last error is set after the managed call (" + err + ")");
        var thunk10 = SKYNET.Hook.NetThunk.Wrap(new Thunk10D((a, b, c, d, e, f, g, h, i, j) => a + b * 2 + c * 3 + d * 4 + e * 5 + f * 6 + g * 7 + h * 8 + i * 9 + j * 10));
        var sum = 0; for (var k = 1; k <= 10; k++) sum += k * k;
        Chk(thunk10(1, 2, 3, 4, 5, 6, 7, 8, 9, 10) == sum, "NetThunk x86: ten arguments, stack balanced");
        var sp = new int[3];
        for (var k = 0; k < 3; k++) sp[k] = thunk10(1, 2, 3, 4, 5, 6, 7, 8, 9, 10);   // repeated calls would corrupt a frame that was not balanced
        Chk(sp.All(x => x == sum), "NetThunk x86: repeated calls stay correct");
        Console.WriteLine("selftest netthunk: x86 stdcall stub " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    public static int Safety()
    {
        _bad = 0;
        // the policy
        Chk(SafetyDetours.IsForbidden("steam://run/480") && SafetyDetours.IsForbidden(@"C:\Program Files (x86)\Steam\STEAM.EXE -applaunch 480") && !SafetyDetours.IsForbidden(@"C:\Games\x\game.exe") && !SafetyDetours.IsForbidden(null), "policy: steam:// and steam.exe, nothing else");
        // fail closed: an argument the guard cannot read is refused, never waved through
        Chk(SafetyDetours.Refuse(() => throw new AccessViolationException()) && !SafetyDetours.Refuse(() => new string?[] { "a", null }) && SafetyDetours.Refuse(() => new[] { "x", "steam://x" }), "Refuse: unreadable arguments are refused");
        // fail closed: an install that cannot find one of the functions reports failure (the entry point then kills the process before the game runs)
        SafetyDetours.ForceMissing = "ShellExecuteW";
        var logs = new List<string>();
        try { Chk(!SafetyDetours.Install(l => logs.Add(l)), "Install returns false when a guard cannot be installed"); } finally { SafetyDetours.ForceMissing = null; }
        Chk(logs.Any(l => l.Contains("NOT installed")), "the failed install is logged");
        // the real guards (on this process), exercised from another thread: only paths that do not exist, so even an unguarded call could not start anything
        Chk(SafetyDetours.Install(l => logs.Add(l)), "Install succeeded");
        var t = new Thread(() =>
        {
            var b0 = SafetyDetours.Blocked;
            var r = ShellExecuteW(IntPtr.Zero, "open", Nowhere + "steam.exe", null, null, 0);
            Chk((int)r == 5 && Marshal.GetLastWin32Error() == 5 && SafetyDetours.Blocked == b0 + 1, "ShellExecuteW(steam.exe) refused (returned " + (int)r + ")");
            var si = new ShellInfo { cbSize = Marshal.SizeOf(typeof(ShellInfo)), fMask = 0x400, verb = "open", file = "steam://run/480", show = 0 };
            var ok = ShellExecuteExW(ref si);
            Chk(!ok && Marshal.GetLastWin32Error() == 5 && SafetyDetours.Blocked == b0 + 2, "ShellExecuteExW(steam://) refused");
            var sti = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            var ok2 = CreateProcessW(null, new System.Text.StringBuilder("\"" + Nowhere + "steam.exe\" -silent"), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref sti, out _);
            Chk(!ok2 && Marshal.GetLastWin32Error() == 5 && SafetyDetours.Blocked == b0 + 3, "CreateProcessW(steam.exe) refused");
            // not steam: forwarded to the real function (which fails because the file is not there, with ITS error, not ours)
            var ok3 = CreateProcessW(null, new System.Text.StringBuilder("\"" + Nowhere + "other.exe\""), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref sti, out _);
            var e3 = Marshal.GetLastWin32Error();
            Chk(!ok3 && (e3 == 2 || e3 == 3) && SafetyDetours.Blocked == b0 + 3, "CreateProcessW(other.exe) is passed on to the real function (error " + e3 + ")");
            var si2 = new ShellInfo { cbSize = Marshal.SizeOf(typeof(ShellInfo)), fMask = 0x400, verb = "open", file = Nowhere + "other.exe", show = 0 };
            ShellExecuteExW(ref si2);
            Chk(SafetyDetours.Blocked == b0 + 3, "ShellExecuteExW(other.exe) is not counted as blocked");
        });
        t.Start(); Chk(t.Join(30000), "guard checks finished"); 
        Console.WriteLine("selftest launch guards: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    public static int Modules()
    {
        _bad = 0;
        var self = Process.GetCurrentProcess().Id;
        var mine = ModuleList.Names(self, out var err);
        Chk(mine != null && mine.Contains("kernel32.dll", StringComparer.OrdinalIgnoreCase) && mine.Contains("SkynetHookCheck.exe", StringComparer.OrdinalIgnoreCase), "ModuleList.Names of this 32-bit process lists kernel32.dll and the exe (error " + err + ")");
        Chk(ModuleList.IsWow64(self) == true, "this process is a WOW64 process");
        var ping = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "ping.exe");
        Process? p = null;
        try
        {
            p = Process.Start(new ProcessStartInfo(ping, "-n 8 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            Thread.Sleep(600);
            var theirs = ModuleList.Names(p!.Id, out var e2);
            Chk(theirs != null && theirs.Contains("kernel32.dll", StringComparer.OrdinalIgnoreCase), "ModuleList.Names of a 32-bit child lists kernel32.dll (error " + e2 + ")");
        }
        finally { try { if (p != null && !p.HasExited) p.Kill(); } catch { } }
        Console.WriteLine("selftest module list: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    /// <summary>The thread table walker of the stall detector must find THIS process and these threads in the x86-shaped records.</summary>
    public static int ThreadTable()
    {
        _bad = 0;
        var m = typeof(StallWatch).GetMethod("TryThread", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var tid = GetCurrentThreadId();
        var args = new object?[] { tid, null }; var found = (bool)m.Invoke(null, args)!;
        Chk(found, "TryThread finds this process and this thread (layout of SYSTEM_PROCESS_INFORMATION for a 32-bit process)");
        if (found)
        {
            var ti = args[1]!; var t = ti.GetType();
            var state = (int)t.GetField("State")!.GetValue(ti)!; var start = (long)t.GetField("Start")!.GetValue(ti)!; var ctx = (long)t.GetField("Ctx")!.GetValue(ti)!;
            Chk(state == 2, "this thread is Running (state " + state + ")");
            Chk(start > 0x10000 && start < 0x7FFF0000L, "its start address looks like a user-mode code address (0x" + start.ToString("X") + ")");
            Chk(ctx > 0, "its context-switch count is positive (" + ctx + ")");
        }
        // a second thread, parked in a wait: found by its OWN id, reported Waiting
        var gate = new ManualResetEventSlim(false); uint other = 0; var ready = new ManualResetEventSlim(false);
        var th = new Thread(() => { other = GetCurrentThreadId(); ready.Set(); gate.Wait(); }) { IsBackground = true }; th.Start(); ready.Wait();
        Thread.Sleep(100);
        var a2 = new object?[] { other, null }; var f2 = (bool)m.Invoke(null, a2)!;
        Chk(f2 && (int)a2[1]!.GetType().GetField("State")!.GetValue(a2[1]!)! == 5, "a parked thread is found by its id and is Waiting");
        gate.Set(); th.Join();
        Console.WriteLine("selftest thread table: " + (_bad == 0 ? "ok" : "FAIL"));
        return _bad;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
