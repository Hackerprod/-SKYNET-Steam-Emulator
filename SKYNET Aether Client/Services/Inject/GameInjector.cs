using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Inject;

/// <summary>
/// In-process replacement for the legacy launcher's EasyHook-based injection (<c>HookInjector.Start</c> +
/// <c>HiddenStart</c>), x64 only (plan-A17 S3; x86 is a later slice, S5, and <c>RealSteamCapture</c> is S6).
/// Starts the game exe hidden-suspended, or normally for the delayed/compat-hinted form, and loads
/// <c>SKYNET.Bootstrap64.dll</c> into it with its own remote <c>LoadLibraryW</c> thread instead of EasyHook's
/// managed <c>RemoteHooking.Inject</c>/<c>CreateAndInject</c> (those fail on net10 with
/// <c>PlatformNotSupportedException: BinaryFormatter was removed</c> -- <c>spike\RESULT.md</c>).
///
/// Before that <c>LoadLibraryW</c> call -- and, for the suspended form, before <c>ResumeThread</c> too -- the
/// four handshake values (<c>outDir|role|logSuffix|parentPid</c>) are written into a named shared-memory
/// section, <c>Local\SKYNET_HOOK_ARGS_&lt;pid&gt;</c>, that <c>SKYNET.Bootstrap64.dll</c>'s own worker thread
/// reads and hands to <c>SKYNET.Hook.Bridge.BridgeEntry.Entry</c>, which calls the real, unchanged
/// <c>SKYNET.Hook.HookEntryPoint</c> exactly as EasyHook's own loader already does today
/// (<c>SKYNET.Hook</c>/<c>SKYNET.Hook.Bridge</c> are not touched by this file). The ready event
/// (<c>Local\SKYNET_HOOK_READY_&lt;pid&gt;</c>) is the same one <c>HookEntryPoint.SignalReady</c> already
/// opens; child-following (the hook's own role 5) is unaffected -- it still runs inside the hooked game
/// through EasyHook, unchanged.
///
/// Deliberately self-contained: no dependency on <see cref="SKYNET.Client.Models.GameEntry"/>,
/// <c>AppConfig</c> or any Aether-client-only type, so it links unmodified into a bare harness
/// (<c>DeveloperTools\InjectSpike</c>) the same way <c>HookInjector.cs</c> already does. The pre-injection
/// steps that belong to the game's own settings (steam_api.ini, the compat-hint lookup, <c>SteamEnvironment</c>)
/// are the caller's job -- see <c>NativeLauncherRunner.cs</c>, the Aether client's own wiring of this class.
/// </summary>
internal static class GameInjector
{
    /// <summary>The native bootstrap DLL this class remote-loads (x64 only; plan-A17 §3).</summary>
    public const string BootstrapDllName = "SKYNET.Bootstrap64.dll";
    /// <summary>The managed bridge the bootstrap DLL hosts CLR4 to call (plan-A17 §4 point 2).</summary>
    public const string BridgeDllName = "SKYNET.Hook.Bridge.dll";
    /// <summary>EasyHook's WOW64 helper DLL, needed only when the hook later follows a child process (role 5, unchanged, still EasyHook-based); found missing in G6 (verdict-B19 §5).</summary>
    public const string EasyLoadDllName = "EasyLoad64.dll";
    /// <summary>EasyHook's WOW64 helper service exe, same reason as <see cref="EasyLoadDllName"/>.</summary>
    public const string EasyHookSvcName = "EasyHook64Svc.exe";

    /// <summary>Settle after the awaited modules are loaded when the hint does not say (mirrors <c>HookInjector.DefaultSettleMs</c>, not linked here since it lives in the excluded EasyHook-calling file).</summary>
    public const int DefaultSettleMs = 300;

    private const int ArgsMappingMaxChars = 4096; // SKYNET_HOOK_ARGS_MAX_CHARS, SKYNET.Bootstrap\native\handshake.h
    private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, PAGE_READWRITE = 0x04;
    private const uint FILE_MAP_WRITE = 0x0002, FILE_MAP_READ = 0x0004;

    /// <summary>
    /// Outcome of <see cref="Start"/>: the started game process, or an English failure message (the caller renders it
    /// as a <c>LocText</c>, same as <c>HookInjector.Start</c>'s own thrown exceptions do today).
    /// <see cref="Process"/> is returned with <c>EnableRaisingEvents</c> already <c>true</c> (see
    /// <see cref="StartHiddenSuspended"/>/<see cref="StartDelayed"/>): the caller's own later
    /// <c>Exited</c>/<c>EnableRaisingEvents</c>/<c>HasExited</c>/<c>ExitCode</c> use the handle that call already
    /// cached, instead of each opening a fresh one by pid.
    /// </summary>
    public sealed class StartResult
    {
        public bool Ok { get; }
        public Process? Process { get; }
        public string? Error { get; }
        private StartResult(bool ok, Process? process, string? error) { Ok = ok; Process = process; Error = error; }
        public static StartResult Success(Process process) => new(true, process, null);
        public static StartResult Failure(string error) => new(false, null, error);
    }

    /// <summary>
    /// Starts <paramref name="exePath"/> with the hook injected: hidden-suspended when <paramref name="waitModules"/>
    /// is empty (plan-A17 §4 rows 1+2, folded together per plan-A15), or normally and injected once every named
    /// module is loaded (plus <paramref name="settleMs"/>) when it is not (row 3, the compat-hint/already-hosts-
    /// a-CLR form). <paramref name="baseDir"/> is the folder the bootstrap/bridge/hook/EasyHook files ship beside
    /// (the Aether client's own <c>AppContext.BaseDirectory</c> in production); <paramref name="outDir"/>/<paramref name="role"/>/
    /// <paramref name="logSuffix"/> are exactly <c>HookEntryPoint</c>'s own ctor/<c>Run</c> parameters, packed into the handshake.
    /// </summary>
    public static StartResult Start(string exePath, string gameArgs, string workDir, string baseDir, string outDir, string role, string logSuffix,
        IReadOnlyList<string> waitModules, int settleMs, Action<string>? log = null)
    {
        void Log(string s) => log?.Invoke(s);
        try
        {
            exePath = LongPath.Normalize(exePath);
            workDir = LongPath.Normalize(workDir);
            baseDir = LongPath.Normalize(baseDir);
            outDir = LongPath.NormalizeFolder(outDir);
            FileUnblocker.UnblockFolder(baseDir); // a downloaded-from-internet mark on these files fails the injection with EasyHook Code 15, same reason HookInjector.Start unblocks its own folder

            var bootstrapDll = PrepareShadow(baseDir);
            var packed = outDir + "|" + role + "|" + logSuffix + "|0"; // parentPid=0: not a child, same as every HookInjector.Start call site today
            if (packed.Length > ArgsMappingMaxChars) return StartResult.Failure("the handshake payload (" + packed.Length + " chars) exceeds the " + ArgsMappingMaxChars + "-char cap");

            var proc = waitModules.Count > 0
                ? StartDelayed(exePath, gameArgs, workDir, bootstrapDll, packed, waitModules, settleMs, Log)
                : StartHiddenSuspended(exePath, gameArgs, workDir, bootstrapDll, packed, Log);
            return StartResult.Success(proc);
        }
        catch (Exception ex) { return StartResult.Failure(ex.Message); }
    }

    /// <summary>Copies the hook + bootstrap + bridge + EasyHook's WOW64 helpers into the per-build shadow folder (<see cref="HookShadow"/>'s extended overload) and returns the shadow copy's bootstrap DLL path -- the one this class remote-loads, never the one beside <paramref name="baseDir"/> directly, so a rebuild never rewrites a file a running game still holds open.</summary>
    private static string PrepareShadow(string baseDir)
    {
        var hookDll = Path.Combine(baseDir, "SKYNET.Hook.dll");
        var easyHookDll = Path.Combine(baseDir, "EasyHook.dll");
        if (!File.Exists(hookDll)) throw new FileNotFoundException("SKYNET.Hook.dll is missing beside the client", hookDll);
        if (!File.Exists(easyHookDll)) throw new FileNotFoundException("EasyHook.dll is missing beside the client", easyHookDll);

        var extra = new List<(string Target, byte[] Bytes)>();
        foreach (var name in new[] { BootstrapDllName, BridgeDllName, EasyLoadDllName, EasyHookSvcName })
        {
            var p = Path.Combine(baseDir, name);
            if (!File.Exists(p)) throw new FileNotFoundException(name + " is missing beside the client", p);
            extra.Add((p, File.ReadAllBytes(p)));
        }

        var shadowHook = LongPath.Normalize(HookShadow.Prepare(hookDll, easyHookDll, extra));
        return Path.Combine(Path.GetDirectoryName(shadowHook)!, BootstrapDllName);
    }

    /// <summary>
    /// Form (2): the game starts suspended and hidden (plan-A17 §4 row 2; row 1 "visible CreateAndInject" is folded
    /// in, per plan-A15). Mirrors <c>HookInjector.Start</c>'s own hidden branch, substituting the handshake+remote-
    /// LoadLibraryW for <c>RemoteHooking.Inject</c>.
    /// <c>EnableRaisingEvents</c> is armed on the returned <see cref="Process"/> wrapper right here, before
    /// <see cref="HiddenStart.Resume"/> -- while the target is still suspended it cannot possibly have exited yet,
    /// so this <c>Process.GetProcessById</c>+<c>OpenProcess</c> is guaranteed to succeed and cache a real, live
    /// handle. That cached handle is what makes every later read (<c>NativeLauncherRunner.GameProcessSpawned</c>'s
    /// own <c>EnableRaisingEvents</c>/<c>HasExited</c>, and <c>RunObserver.Step</c>'s own <c>ExitCode</c> read) safe
    /// even once the game exits or crashes an instant after being resumed: none of them need to open a fresh handle
    /// by pid again, so none of them can lose the pid-recycling race verdict-D20/D20b found. Holding
    /// <c>GameInjector</c>'s own <c>hProcess</c> open for longer (the previous attempt at this fix) does NOT work --
    /// measured directly: a fresh <c>OpenProcess(pid)</c> lookup for an already-exited process can still fail even
    /// while an unrelated handle to it remains open elsewhere; only a handle obtained while the process was
    /// provably still running avoids that lookup altogether.
    /// </summary>
    private static Process StartHiddenSuspended(string exePath, string gameArgs, string workDir, string bootstrapDll, string packed, Action<string> log)
    {
        var pid = HiddenStart.StartSuspendedHidden(exePath, gameArgs, workDir, out var hThread, out var hProcess);
        var proc = Process.GetProcessById(pid);
        proc.EnableRaisingEvents = true; // safe: still suspended, cannot have exited yet (see the ctor comment above)
        var hArgsMap = IntPtr.Zero;
        try
        {
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
            hArgsMap = WriteArgsHandshake((uint)pid, packed);
            log($"inject: handshake written to Local\\SKYNET_HOOK_ARGS_{pid}");
            if (!RemoteLoadLibrary(hProcess, bootstrapDll, 60000, log))
                throw new InvalidOperationException("remote LoadLibraryW of " + Path.GetFileName(bootstrapDll) + " failed");
            ready.WaitOne(60000); // not checked, same as HookInjector.Start today: it resumes regardless once the wait returns
            HiddenStart.Resume(hThread);
        }
        catch { HiddenStart.Terminate(hProcess); proc.Dispose(); throw; }
        finally { CloseIfOpen(hArgsMap); HiddenStart.Close(hThread); HiddenStart.Close(hProcess); }
        return proc;
    }

    /// <summary>
    /// Form (3): the game starts normally (not suspended) and is injected once <paramref name="waitModules"/> are
    /// all loaded, plus <paramref name="settleMs"/> (plan-A17 §4 row 3). Mirrors <c>HookInjector.Start</c>'s delayed
    /// branch. Same <c>EnableRaisingEvents</c> arming as <see cref="StartHiddenSuspended"/>, done as early as
    /// possible (the very next statement after <see cref="HiddenStart.StartNormal"/> returns, before
    /// <see cref="WaitForModules"/> or the settle delay can run) -- this form never suspends the target, so unlike
    /// the hidden-suspended form this is not a 100%-provable window, but it is the earliest possible one and no
    /// worse than the pre-existing, already-safe <c>ProcessRunner.SpawnedProcess</c> (<c>Process.Start</c> itself
    /// arms no earlier than its own <c>CreateProcess</c> returning, either).
    /// </summary>
    private static Process StartDelayed(string exePath, string gameArgs, string workDir, string bootstrapDll, string packed, IReadOnlyList<string> waitModules, int settleMs, Action<string> log)
    {
        var pid = HiddenStart.StartNormal(exePath, gameArgs, workDir, hidden: true, out var hThread0, out var hProcess0);
        var proc = Process.GetProcessById(pid);
        proc.EnableRaisingEvents = true;
        var hArgsMap = IntPtr.Zero;
        try
        {
            var sw = Stopwatch.StartNew();
            var found = WaitForModules(pid, waitModules, 30000);
            log($"inject: waited for {string.Join(",", waitModules)} ({sw.ElapsedMilliseconds} ms){(found ? "" : " (timeout, injecting anyway)")}{(settleMs > 0 ? $" + {settleMs} ms settle" : "")}");
            if (settleMs > 0) Thread.Sleep(settleMs);
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pid);
            hArgsMap = WriteArgsHandshake((uint)pid, packed);
            if (!RemoteLoadLibrary(hProcess0, bootstrapDll, 10000, log))
                throw new InvalidOperationException("remote LoadLibraryW of " + Path.GetFileName(bootstrapDll) + " failed");
            ready.WaitOne(10000); // not checked, same as HookInjector.Start's own delayed branch today
        }
        catch { HiddenStart.Terminate(hProcess0); proc.Dispose(); throw; }
        finally { CloseIfOpen(hArgsMap); HiddenStart.Close(hThread0); HiddenStart.Close(hProcess0); }
        return proc;
    }

    /// <summary>Polls the process's own module list every 50 ms until every named module is loaded; false on timeout. x64 target only (mirrors <c>HookInjector.WaitForModules</c>'s own non-WOW64 branch -- a WOW64/32-bit target is a later slice, S5, and never reaches this method since GameInjector is not wired for x86 launches yet).</summary>
    private static bool WaitForModules(int pid, IReadOnlyList<string> modules, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) throw new InvalidOperationException("the game exited before the hook was injected");
                var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ProcessModule m in p.Modules) loaded.Add(m.ModuleName);
                if (modules.All(loaded.Contains)) return true;
            }
            catch (InvalidOperationException) { throw; }
            catch (ArgumentException) { throw new InvalidOperationException("the game exited before the hook was injected"); }
            catch { }
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>Writes the packed handshake string into <c>Local\SKYNET_HOOK_ARGS_&lt;pid&gt;</c>, strictly before the caller's remote <c>LoadLibraryW</c> trigger (plan-A17 §2.1 / verdict-B20 C2: both are issued sequentially by this same method's caller, so there is no window where the bootstrap could run first). The caller closes the returned mapping handle once the ready event fires or on timeout.</summary>
    private static IntPtr WriteArgsHandshake(uint pid, string packed)
    {
        var name = @"Local\SKYNET_HOOK_ARGS_" + pid;
        var sizeBytes = (uint)((packed.Length + 1) * 2);
        var hMap = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_READWRITE, 0, sizeBytes, name);
        if (hMap == IntPtr.Zero) throw new InvalidOperationException("CreateFileMappingW failed, err=" + Marshal.GetLastWin32Error());
        var view = MapViewOfFile(hMap, FILE_MAP_WRITE | FILE_MAP_READ, 0, 0, (UIntPtr)sizeBytes);
        if (view == IntPtr.Zero) { CloseHandle(hMap); throw new InvalidOperationException("MapViewOfFile failed, err=" + Marshal.GetLastWin32Error()); }
        try
        {
            var bytes = Encoding.Unicode.GetBytes(packed + "\0");
            Marshal.Copy(bytes, 0, view, bytes.Length);
        }
        finally { UnmapViewOfFile(view); }
        return hMap;
    }

    /// <summary>Remote <c>LoadLibraryW</c> of <paramref name="dllPath"/> into <paramref name="hProcess"/>: own <c>VirtualAllocEx</c>/<c>WriteProcessMemory</c>/<c>CreateRemoteThread</c>, the technique the spike's own driver proved (G1) and S1/S2's verdicts (D16/D17) re-ran independently -- substitutes EasyHook's managed <c>RemoteHooking.Inject</c>, which fails on net10 (spike\RESULT.md). Same bitness only: GameInjector never targets a 32-bit process (that is S5's cross-bitness technique, G7, not reimplemented here).</summary>
    private static bool RemoteLoadLibrary(IntPtr hProcess, string dllPath, int timeoutMs, Action<string> log)
    {
        var pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
        var remoteBuf = VirtualAllocEx(hProcess, IntPtr.Zero, (UIntPtr)(uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (remoteBuf == IntPtr.Zero) { log("inject: VirtualAllocEx failed, err=" + Marshal.GetLastWin32Error()); return false; }
        if (!WriteProcessMemory(hProcess, remoteBuf, pathBytes, (uint)pathBytes.Length, out _))
        { log("inject: WriteProcessMemory failed, err=" + Marshal.GetLastWin32Error()); return false; }

        var loadLibAddr = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");
        var hRemoteThread = CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLibAddr, remoteBuf, 0, out _);
        if (hRemoteThread == IntPtr.Zero) { log("inject: CreateRemoteThread failed, err=" + Marshal.GetLastWin32Error()); return false; }
        try
        {
            var waitRes = WaitForSingleObject(hRemoteThread, (uint)timeoutMs);
            GetExitCodeThread(hRemoteThread, out var exitCode); // the remote thread's return value is LoadLibraryW's HMODULE (low 32 bits): 0 = it failed in the target
            return waitRes == 0 && exitCode != 0;
        }
        finally { CloseHandle(hRemoteThread); }
    }

    private static void CloseIfOpen(IntPtr h) { if (h != IntPtr.Zero) CloseHandle(h); }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint nSize, out IntPtr lpNumberOfBytesWritten);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, uint dwStackSize, IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out IntPtr lpThreadId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr lpAttributes, uint flProtect, uint dwMaxSizeHigh, uint dwMaxSizeLow, string lpName);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
