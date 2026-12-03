using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Client.Services;

/// <summary>
/// Hidden start: EasyHook's CreateAndInject has no STARTUPINFO control, and the game allocates its console window itself
/// (CREATE_NO_WINDOW alone does not hide it, measured), so the game is created suspended with STARTF_USESHOWWINDOW + SW_HIDE
/// (the console window inherits the show state) and injected with RemoteHooking.Inject. The hook arms the shim (loads the game's steam_api64.dll copies and patches their import slots) while the
/// main thread is still suspended and signals the named event Local\SKYNET_HOOK_READY_&lt;pid&gt;; only then the main thread is resumed.
/// </summary>
internal static class HiddenStart
{
    public static int StartSuspendedHidden(string exe, string commandLineArgs, string workDir, out IntPtr hThread, out IntPtr hProcess)
    {
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 1 /*STARTF_USESHOWWINDOW*/, wShowWindow = 0 /*SW_HIDE*/ };
        var cl = new StringBuilder("\"" + exe + "\"" + (commandLineArgs.Length > 0 ? " " + commandLineArgs : ""));
        const uint CREATE_SUSPENDED = 4, CREATE_NO_WINDOW = 0x08000000;
        if (!CreateProcessW(exe, cl, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | CREATE_NO_WINDOW, IntPtr.Zero, workDir, ref si, out var pi))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess failed");
        hThread = pi.hThread; hProcess = pi.hProcess;
        return (int)pi.dwProcessId;
    }

    /// <summary>Starts the game normally (not suspended), for the delayed injection (server hint or SKYNET_INJECT_WAIT_MODULE).</summary>
    public static int StartNormal(string exe, string commandLineArgs, string workDir, bool hidden, out IntPtr hThread, out IntPtr hProcess)
    {
        var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = hidden ? 1 : 0, wShowWindow = 0 };
        var cl = new StringBuilder("\"" + exe + "\"" + (commandLineArgs.Length > 0 ? " " + commandLineArgs : ""));
        if (!CreateProcessW(exe, cl, IntPtr.Zero, IntPtr.Zero, false, hidden ? 0x08000000u : 0u, IntPtr.Zero, workDir, ref si, out var pi))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess failed");
        hThread = pi.hThread; hProcess = pi.hProcess;
        return (int)pi.dwProcessId;
    }

    public static void Resume(IntPtr hThread) { if (ResumeThread(hThread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread failed"); }
    public static void Terminate(IntPtr hProcess) { TerminateProcess(hProcess, 1); }
    public static void Close(IntPtr h) { if (h != IntPtr.Zero) CloseHandle(h); }

    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr h, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
}
