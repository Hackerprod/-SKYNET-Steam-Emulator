using System.Runtime.InteropServices;

namespace SKYNET.Client.Diag;

internal static unsafe class DiagNative
{
    private const uint TH32CS_SNAPPROCESS = 2;

    // Blittable on purpose (a fixed buffer, no ByValTStr): marshalling a string per process of a 600-process machine cost about 20 ms per snapshot.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed char szExeFile[260];
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    /// <summary>pid -> parent pid of every process now (one Toolhelp snapshot).</summary>
    public static Dictionary<int, int> ProcessParents()
    {
        var r = new Dictionary<int, int>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return r;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W)) };
            if (!Process32FirstW(snap, ref e)) return r;
            do r[(int)e.th32ProcessID] = (int)e.th32ParentProcessID; while (Process32NextW(snap, ref e));
        }
        finally { CloseHandle(snap); }
        return r;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    public sealed class WindowInfo { public IntPtr Handle; public int Pid; public bool Visible; }

    /// <summary>Every top-level window whose owner process is in <paramref name="pids"/>.</summary>
    public static List<WindowInfo> WindowsOf(HashSet<int> pids)
    {
        var r = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pids.Contains(pid)) r.Add(new WindowInfo { Handle = h, Pid = pid, Visible = IsWindowVisible(h) });
            return true;
        }, IntPtr.Zero);
        return r;
    }

    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    /// <summary>CPU cycles used by the calling thread so far (not wall time: a preempted tick is not charged). For the observer's own cost numbers.</summary>
    public static long ThreadCycles() { QueryThreadCycleTime(new IntPtr(-2), out var c); return (long)c; }

    public static bool IsHung(IntPtr h) { try { return IsHungAppWindow(h); } catch { return false; } }

    public static string ClassOf(IntPtr h) { var sb = new System.Text.StringBuilder(64); try { GetClassName(h, sb, 64); } catch { } return sb.ToString(); }

    /// <summary>Self-check seam: replaces the UIPI probe (returns a Win32 error code, 0 = the window answers the probe).</summary>
    public static Func<IntPtr, int>? ProbeOverride;

    /// <summary>
    /// The UIPI probe: SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG, 1 s). Returns 5 (ERROR_ACCESS_DENIED) when the window belongs to an elevated process this one may not message, 0 when it answered,
    /// another code otherwise (1460 timeout, or the abort of a hung window). It is NOT independent evidence of a hang (it measures the same non-pumping); it only tells whether the window can be judged at all.
    /// </summary>
    public static int Probe(IntPtr h)
    {
        if (ProbeOverride != null) return ProbeOverride(h);
        var r = SendMessageTimeout(h, 0, IntPtr.Zero, IntPtr.Zero, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _);
        return r != IntPtr.Zero ? 0 : Marshal.GetLastWin32Error();
    }

    // ---- minidump (opt-in)
    [DllImport("dbghelp.dll", SetLastError = true)] private static extern bool MiniDumpWriteDump(IntPtr process, uint pid, IntPtr file, int type, IntPtr exc, IntPtr user, IntPtr cb);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "CloseHandle")] private static extern bool CloseH(IntPtr h);

    /// <summary>MiniDumpNormal | WithThreadInfo of the process into <paramref name="path"/>. Returns 0 on success, else the Win32 error (5 = access denied: an elevated game).</summary>
    public static int WriteDump(int pid, string path)
    {
        var h = OpenProcess(0x0400 | 0x0010 /* QUERY_INFORMATION | VM_READ */, false, pid);
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error();
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var ok = MiniDumpWriteDump(h, (uint)pid, fs.SafeFileHandle.DangerousGetHandle(), 0x0 | 0x1000, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return ok ? 0 : Marshal.GetLastWin32Error();
        }
        finally { CloseH(h); }
    }
}
