using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using EasyHook;
using Microsoft.Win32.SafeHandles;

namespace SKYNET.Hook;

/// <summary>
/// Follows the processes the game creates (a helper process that hosts Steamworks, a game that relaunches itself): one hook on KernelBase!CreateProcessInternalW, where
/// CreateProcessA/W/AsUserW end. The child is created suspended, the same hook is injected into it from here (RemoteHooking.Inject: the pattern of the launcher's hidden
/// start, with the child's own Local\SKYNET_HOOK_READY_&lt;pid&gt; event) and it is resumed once the hook is up, so the child is patched before it runs any code.
/// Followed: native children of the hook's own bitness (x64 for SKYNET.Hook, 32-bit for SKYNET.Hook.x86) whose image lies under the game folder. Never followed: children of the other bitness, debuggees (their debug events go to the creating thread, which waits
/// here), anything outside the game folder. A failed injection resumes the child unhooked: the game never depends on it.
/// </summary>
internal static class ChildProcessHook
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int CreateProcessInternalD(IntPtr token, IntPtr app, IntPtr cmd, IntPtr procAttr, IntPtr threadAttr, int inherit, uint flags, IntPtr env, IntPtr dir, IntPtr si, IntPtr pi, IntPtr newToken);

    [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern uint GetLastError();
    [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr process, out bool wow64);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char[] name, ref uint size);

    private const uint CreateSuspended = 0x4, DebugProcess = 0x1, DebugOnlyThisProcess = 0x2;
    private const int WaitMs = 8000;                 // measured cost of a hook-up is 0.1-0.2 s; a child that cannot answer must not stall the creating thread for long

    private static LocalHook? _hook;                 // kept for the process lifetime
    private static CreateProcessInternalD? _detour, _real;
    [ThreadStatic] private static bool _inside;      // the Inject below may create processes itself
    private static string _outDir = "", _root = "", _role = "", _suffix = "", _hookPath = "";
    private static int _pid;

    /// <param name="outDir">The SKYNET folder (<game folder>\SKYNET): children log there too, and the game folder is its parent.</param>
    public static void Install(string outDir, string role, string logSuffix)
    {
        _outDir = outDir; _role = role; _suffix = logSuffix;
        _root = Path.GetDirectoryName(outDir.TrimEnd('\\', '/')) ?? "";
        _hookPath = typeof(ChildProcessHook).Assembly.Location;
        _pid = Process.GetCurrentProcess().Id;
        var addr = LocalHook.GetProcAddress("kernelbase.dll", "CreateProcessInternalW");
        _real = (CreateProcessInternalD)Marshal.GetDelegateForFunctionPointer(addr, typeof(CreateProcessInternalD));
        _detour = Detour;
        _hook = LocalHook.Create(addr, _detour, null);
        _hook.ThreadACL.SetExclusiveACL(new[] { 0 });
    }

    // ------------------------------------------------------------------ pure rules (selftest)

    /// <summary>True when the image path lies under the game folder (case-insensitive, long-path prefix ignored).</summary>
    internal static bool IsUnderRoot(string image, string root)
    {
        try
        {
            if (image.Length == 0 || root.Length == 0) return false;
            var r = Path.GetFullPath(StripLongPrefix(root)).TrimEnd('\\') + "\\";
            return Path.GetFullPath(StripLongPrefix(image)).StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>True when a child of this kind is hooked by this build: the x64 hook follows native 64-bit children, the x86 hook follows WOW64 children (on a 32-bit Windows every process is 32-bit).</summary>
    internal static bool SameBitness(bool childIsWow64, bool os64) => Abi.Is32 ? (childIsWow64 || !os64) : !childIsWow64;

    private static string StripLongPrefix(string p) => p.StartsWith(@"\\?\", StringComparison.Ordinal) ? p.Substring(4) : p;

    /// <summary>Log/hits suffix of a child: the parent's suffix and the child's pid (steam_api.pid4312.log, steam_api.ds1.pid4312.log), so processes of one game never share a file.</summary>
    internal static string ChildSuffix(string parentSuffix, int pid) => (parentSuffix.Length > 0 ? parentSuffix + "." : "") + "pid" + pid;

    /// <summary>The caller's flags are only followed when it did not ask to debug the child.</summary>
    internal static bool Followable(uint flags) => (flags & (DebugProcess | DebugOnlyThisProcess)) == 0;

    // ------------------------------------------------------------------ detour

    private static int Detour(IntPtr token, IntPtr app, IntPtr cmd, IntPtr pa, IntPtr ta, int inherit, uint flags, IntPtr env, IntPtr dir, IntPtr si, IntPtr pi, IntPtr newToken)
    {
        if (_inside || pi == IntPtr.Zero || !Followable(flags)) return _real!(token, app, cmd, pa, ta, inherit, flags, env, dir, si, pi, newToken);
        _inside = true;
        try
        {
            var callerSuspended = (flags & CreateSuspended) != 0;
            var ok = _real!(token, app, cmd, pa, ta, inherit, flags | CreateSuspended, env, dir, si, pi, newToken);
            if (ok == 0) return 0;
            var err = GetLastError();
            var hProcess = Marshal.ReadIntPtr(pi); var hThread = Marshal.ReadIntPtr(pi, IntPtr.Size); var pid = Marshal.ReadInt32(pi, 2 * IntPtr.Size);
            try { Follow(hProcess, pid); }
            catch (Exception ex) { Log.Activate(); Log.W("CHILD-WARN pid " + pid + ": " + ex.Message); }
            finally { if (!callerSuspended) ResumeThread(hThread); }
            SetLastError(err);
            return ok;
        }
        finally { _inside = false; }
    }

    private static void Follow(IntPtr hProcess, int pid)
    {
        if (!IsWow64Process(hProcess, out var wow)) return;
        var image = ImagePath(hProcess);
        if (!IsUnderRoot(image, _root)) return;
        Log.Activate();
        if (!SameBitness(wow, Environment.Is64BitOperatingSystem)) { Log.W("CHILD-SKIP pid " + pid + " " + image + ": " + (Abi.Is32 ? "64-bit" : "32-bit")); return; }
        var sw = Stopwatch.StartNew();
        var security = new EventWaitHandleSecurity();   // a restricted or low-integrity child can only signal an event that says so
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.WorldSid, null), new SecurityIdentifier("S-1-15-2-1") })
            security.AddAccessRule(new EventWaitHandleAccessRule(sid, EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify, AccessControlType.Allow));
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid, out _, security);
        using var exited = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(hProcess, false) };
        RemoteHooking.Inject(pid, InjectionOptions.Default, _hookPath, _hookPath, _outDir, _role, ChildSuffix(_suffix, pid), _pid);
        var which = WaitHandle.WaitAny(new WaitHandle[] { ready, exited }, WaitMs);
        Log.W("CHILD pid " + pid + " " + image + (which == 0 ? " hooked" : which == 1 ? " exited before the hook was up" : " TIMEOUT, resumed without waiting") + " in " + sw.ElapsedMilliseconds + " ms");
    }

    private static string ImagePath(IntPtr hProcess)
    {
        var b = new char[1024]; var n = (uint)b.Length;
        return QueryFullProcessImageNameW(hProcess, 0, b, ref n) ? new string(b, 0, (int)n) : "";
    }
}
