using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using EasyHook;

namespace InjectSpike
{
    /// <summary>
    /// S0b spike hook (x86). Not inert: two inline detours (kernel32!GetTickCount through a native entry stub that records the x87 control word the game thread arrived with,
    /// KernelBase!LoadLibraryExW), a native-stub-to-managed call from inside the detour, safety detours that block steam:// and steam.exe launches, and (with SPIKE_CHILD=1)
    /// injection of itself into x86 children under the target folder. Logs to spike_&lt;pid&gt;[.suffix].log in outDir.
    /// </summary>
    public sealed class SpikeEntry : IEntryPoint
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint TickD();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint TickManagedD(int cwAtEntry);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true, CharSet = CharSet.Unicode)] private delegate IntPtr LoadExD([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr file, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate IntPtr ShellExecuteWD(IntPtr hwnd, IntPtr verb, IntPtr file, IntPtr args, IntPtr dir, int show);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ShellExecuteExWD(IntPtr info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateProcInternalD(IntPtr token, IntPtr app, IntPtr cmd, IntPtr pa, IntPtr ta, int inherit, uint flags, IntPtr env, IntPtr dir, IntPtr si, IntPtr pi, IntPtr newToken);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CwD();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StubD(int x);

        [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr size, uint type, uint prot);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern uint ResumeThread(IntPtr t);
        [DllImport("kernel32.dll")] private static extern uint GetLastError();
        [DllImport("kernel32.dll")] private static extern void SetLastError(uint e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr p, uint flags, char[] name, ref uint size);

        private static StreamWriter _log;
        private static readonly object Gate = new object();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static int _pid;

        public SpikeEntry(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix, int parentPid) { }

        private static void L(string s)
        {
            lock (Gate)
            {
                if (_log == null) return;
                _log.WriteLine(DateTime.UtcNow.ToString("HH:mm:ss.fff") + " +" + Clock.ElapsedMilliseconds + "ms " + s);
            }
        }

        // ---------------------------------------------------------------- state
        private static LocalHook _hTick, _hLoad, _hShell, _hShellEx, _hCreate;
        private static TickD _realTick; private static LoadExD _realLoad; private static ShellExecuteWD _realShell; private static ShellExecuteExWD _realShellEx; private static CreateProcInternalD _realCreate;
        private static TickD _tickDetour; private static LoadExD _loadDetour; private static ShellExecuteWD _shellDetour; private static ShellExecuteExWD _shellExDetour; private static CreateProcInternalD _createDetour;
        private static TickManagedD _tickManaged; private static StubD _stubTarget;     // kept alive: native stubs call them
        private static CwD _readCw; private static StubD _stubToClr;
        private static long _tickHits, _loadHits, _stubToClrOk, _blocked, _stubFail;
        private static readonly HashSet<string> SeenCw = new HashSet<string>();
        private static readonly HashSet<uint> StubThreads = new HashSet<uint>();
        private static readonly HashSet<uint> DetourThreads = new HashSet<uint>();
        private static readonly SortedDictionary<string, int> CwValues = new SortedDictionary<string, int>();
        [ThreadStatic] private static bool _in;
        [ThreadStatic] private static int _lastEntryCw, _lastMgdCw;
        [ThreadStatic] private static bool _cwSeen;
        private static string _outDir = "", _role = "", _suffix = "", _hookPath = "", _root = "";
        private static bool _childMode;

        // ---------------------------------------------------------------- emitted native code
        private static IntPtr _arena; private static int _used;
        private static IntPtr Emit(byte[] code)
        {
            lock (Gate)
            {
                if (_arena == IntPtr.Zero) { _arena = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x40); if (_arena == IntPtr.Zero) throw new InvalidOperationException("VirtualAlloc failed"); }
                var at = _arena + _used; _used += (code.Length + 15) & ~15;
                Marshal.Copy(code, 0, at, code.Length);
                return at;
            }
        }
        private static byte[] WithImm(byte[] head, IntPtr imm, byte[] tail)
        {
            var b = new List<byte>(head); b.AddRange(BitConverter.GetBytes(imm.ToInt32())); b.AddRange(tail); return b.ToArray();
        }

        /// <summary>int ReadCw(): eax = x87 control word (push eax; fnstcw [esp]; pop eax; movzx eax,ax; ret).</summary>
        private static CwD BuildReadCw() => (CwD)Marshal.GetDelegateForFunctionPointer(Emit(new byte[] { 0x50, 0xD9, 0x3C, 0x24, 0x58, 0x0F, 0xB7, 0xC0, 0xC3 }), typeof(CwD));

        /// <summary>stdcall stub (1 arg): push [esp+4]; mov eax,target; call eax; ret 4 -> calls a managed stdcall delegate.</summary>
        private static StubD BuildStubToManaged(Delegate managed)
        {
            var target = Marshal.GetFunctionPointerForDelegate(managed);
            var code = WithImm(new byte[] { 0xFF, 0x74, 0x24, 0x04, 0xB8 }, target, new byte[] { 0xFF, 0xD0, 0xC2, 0x04, 0x00 });
            return (StubD)Marshal.GetDelegateForFunctionPointer(Emit(code), typeof(StubD));
        }

        /// <summary>Hook entry stub for a no-argument stdcall function: push eax; fnstcw [esp]; mov eax,target; call eax (callee pops 4); ret. The managed side receives the control word the game thread arrived with.</summary>
        private static TickD BuildTickEntry(TickManagedD managed)
        {
            var target = Marshal.GetFunctionPointerForDelegate(managed);
            var code = WithImm(new byte[] { 0x50, 0xD9, 0x3C, 0x24, 0xB8 }, target, new byte[] { 0xFF, 0xD0, 0xC3 });
            return (TickD)Marshal.GetDelegateForFunctionPointer(Emit(code), typeof(TickD));
        }

        // ---------------------------------------------------------------- Run
        public void Run(RemoteHooking.IContext ctx, string outDir, string role, string logSuffix, int parentPid)
        {
            _pid = Process.GetCurrentProcess().Id;
            _outDir = outDir; _role = role; _suffix = logSuffix; _hookPath = typeof(SpikeEntry).Assembly.Location;
            _childMode = Environment.GetEnvironmentVariable("SPIKE_CHILD") == "1";
            try
            {
                Directory.CreateDirectory(outDir);
                _log = new StreamWriter(new FileStream(Path.Combine(outDir, "spike_" + _pid + (logSuffix.Length > 0 ? "." + logSuffix : "") + ".log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                var exe = Process.GetCurrentProcess().MainModule.FileName;
                _root = Path.GetDirectoryName(exe) ?? "";
                L("hook up pid " + _pid + " bitness " + (IntPtr.Size * 8) + (parentPid != 0 ? " (child of pid " + parentPid + ")" : "") + " exe " + exe + " clr " + Environment.Version + " role " + role);
                L("hook assembly " + _hookPath + " Config.DependencyPath=" + Config.DependencyPath);
                try { L("env SKYNET_LAUNCHER_DIR=" + (Environment.GetEnvironmentVariable("SKYNET_LAUNCHER_DIR") ?? "(unset)")); } catch { }

                _readCw = BuildReadCw();
                _stubTarget = StubCallee;
                _stubToClr = BuildStubToManaged(_stubTarget);
                L("initial control word on the hook thread " + CwHex(_readCw()));

                var tickAddr = LocalHook.GetProcAddress("kernel32.dll", "GetTickCount");
                _realTick = (TickD)Marshal.GetDelegateForFunctionPointer(tickAddr, typeof(TickD));
                _tickManaged = TickDetour; _tickDetour = BuildTickEntry(_tickManaged);
                _hTick = LocalHook.Create(tickAddr, _tickDetour, null); _hTick.ThreadACL.SetExclusiveACL(new[] { 0 });
                L("detour GetTickCount installed at 0x" + tickAddr.ToInt32().ToString("X"));

                var loadAddr = LocalHook.GetProcAddress("kernelbase.dll", "LoadLibraryExW");
                _realLoad = (LoadExD)Marshal.GetDelegateForFunctionPointer(loadAddr, typeof(LoadExD));
                _loadDetour = LoadDetour;
                _hLoad = LocalHook.Create(loadAddr, _loadDetour, null); _hLoad.ThreadACL.SetExclusiveACL(new[] { 0 });
                L("detour KernelBase!LoadLibraryExW installed at 0x" + loadAddr.ToInt32().ToString("X"));

            }
            catch (Exception ex) { L("HOOK-FATAL " + ex); }
            // Fail closed: a game that calls SteamAPI_RestartAppIfNecessary must never be able to start the real Steam client, so a process whose guards are not all in is killed before it runs.
            try { InstallSafety(); }
            catch (Exception ex) { L("SAFETY-FATAL guards not installed, killing the process: " + ex); try { _log?.Flush(); } catch { } Process.GetCurrentProcess().Kill(); return; }
            Signal();
            var n = 0;
            while (true)
            {
                Thread.Sleep(5000);
                try { Summary(++n); } catch (Exception ex) { L("summary failed " + ex.Message); }
            }
        }

        private static void Signal()
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(@"Local\SKYNET_HOOK_READY_" + _pid, out var ev)) { ev.Set(); ev.Dispose(); L("READY event signalled"); return; }
                L("READY event not found (CreateAndInject start): WakeUpProcess");
                RemoteHooking.WakeUpProcess();
            }
            catch (Exception ex) { L("signal: " + ex.Message); }
        }

        private static void Summary(int n)
        {
            string cws; lock (Gate) cws = string.Join(",", CwValues.Keys);
            L("summary #" + n + ": detour hits tick=" + Interlocked.Read(ref _tickHits) + " loadLib=" + Interlocked.Read(ref _loadHits) + " stubToClrOk=" + Interlocked.Read(ref _stubToClrOk)
              + " (stub threads " + StubThreads.Count + ", detour threads " + DetourThreads.Count + ") stubFail=" + Interlocked.Read(ref _stubFail) + " blocked=" + Interlocked.Read(ref _blocked) + " controlWords={" + cws + "}");
        }

        private static string CwHex(int cw) => "0x" + (cw & 0xFFFF).ToString("X4");

        // ---------------------------------------------------------------- GetTickCount detour
        private static uint TickDetour(int cwAtEntry)
        {
            var r = _realTick();
            Interlocked.Increment(ref _tickHits);
            if (_in) return r;
            _in = true;
            try { Probe(cwAtEntry & 0xFFFF); }
            catch { }
            finally { _in = false; }
            return r;
        }

        private static void Probe(int entryCw)
        {
            var tid = GetCurrentThreadId();
            var mgdCw = _readCw() & 0xFFFF;
            if (!_cwSeen || _lastEntryCw != entryCw || _lastMgdCw != mgdCw)
            {
                _cwSeen = true; _lastEntryCw = entryCw; _lastMgdCw = mgdCw;
                var key = tid + "/" + entryCw + "/" + mgdCw;
                bool first;
                lock (Gate) { first = SeenCw.Add(key); if (first) { DetourThreads.Add(tid); CwValues[CwHex(entryCw) + "@entry"] = 1; CwValues[CwHex(mgdCw) + "@managed"] = 1; } }
                if (first && SeenCw.Count <= 60)
                    L("x87 cw tid " + tid + " (managed id " + Thread.CurrentThread.ManagedThreadId + ", pool " + Thread.CurrentThread.IsThreadPoolThread + ") at native entry " + CwHex(entryCw) + ", inside the managed detour " + CwHex(mgdCw));
            }
            // one stub-to-CLR call from every new thread, then every 1024th hit
            bool firstOnThread; lock (Gate) firstOnThread = StubThreads.Add(tid);
            if (firstOnThread || (Interlocked.Read(ref _tickHits) & 1023) == 0)
            {
                var got = _stubToClr(0x1234);
                if (got == 0x1234 + 1) { var c = Interlocked.Increment(ref _stubToClrOk); if (firstOnThread && StubThreads.Count <= 40) L("stub-to-CLR ok on tid " + tid + " (total " + c + ")"); }
                else { Interlocked.Increment(ref _stubFail); L("stub-to-CLR WRONG result " + got + " on tid " + tid); }
            }
        }

        /// <summary>Managed callee of the emitted native stub.</summary>
        private static int StubCallee(int x)
        {
            try
            {
                var cw = _readCw() & 0xFFFF;
                bool first; lock (Gate) first = CwValues.ContainsKey(CwHex(cw) + "@stubcallee") ? false : (CwValues[CwHex(cw) + "@stubcallee"] = 1) == 1;
                if (first) L("x87 cw inside the stub callee (tid " + GetCurrentThreadId() + ") " + CwHex(cw));
            }
            catch { }
            return x + 1;
        }

        // ---------------------------------------------------------------- LoadLibraryExW detour
        private static IntPtr LoadDetour(string name, IntPtr file, uint flags)
        {
            var r = _realLoad(name, file, flags);
            var err = Marshal.GetLastWin32Error();
            Interlocked.Increment(ref _loadHits);
            if (!_in && name != null)
            {
                _in = true;
                try
                {
                    if (name.IndexOf("steam_api", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("steamclient", StringComparison.OrdinalIgnoreCase) >= 0)
                        L("LOAD-ORDER LoadLibraryExW(" + name + ", flags 0x" + flags.ToString("X") + ") -> 0x" + r.ToInt32().ToString("X") + " tid " + GetCurrentThreadId() + " loads so far " + Interlocked.Read(ref _loadHits));
                }
                catch { }
                finally { _in = false; }
            }
            SetLastError((uint)err);
            return r;
        }

        // ---------------------------------------------------------------- safety detours
        internal static bool Forbidden(string s) => s != null && (s.IndexOf("steam://", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("steam.exe", StringComparison.OrdinalIgnoreCase) >= 0);
        private static string Wide(IntPtr p) => p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p);

        private static void InstallSafety()
        {
            var a = LocalHook.GetProcAddress("shell32.dll", "ShellExecuteW");
            _realShell = (ShellExecuteWD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecuteWD)); _shellDetour = ShellDetour;
            _hShell = LocalHook.Create(a, _shellDetour, null); _hShell.ThreadACL.SetExclusiveACL(new[] { 0 });
            a = LocalHook.GetProcAddress("shell32.dll", "ShellExecuteExW");
            _realShellEx = (ShellExecuteExWD)Marshal.GetDelegateForFunctionPointer(a, typeof(ShellExecuteExWD)); _shellExDetour = ShellExDetour;
            _hShellEx = LocalHook.Create(a, _shellExDetour, null); _hShellEx.ThreadACL.SetExclusiveACL(new[] { 0 });
            a = LocalHook.GetProcAddress("kernelbase.dll", "CreateProcessInternalW");
            _realCreate = (CreateProcInternalD)Marshal.GetDelegateForFunctionPointer(a, typeof(CreateProcInternalD)); _createDetour = CreateDetour;
            _hCreate = LocalHook.Create(a, _createDetour, null); _hCreate.ThreadACL.SetExclusiveACL(new[] { 0 });
            L("safety detours installed: ShellExecuteW, ShellExecuteExW, CreateProcessInternalW (block steam:// and steam.exe)");
        }

        private static IntPtr ShellDetour(IntPtr hwnd, IntPtr verb, IntPtr file, IntPtr args, IntPtr dir, int show)
        {
            string f = null, p = null; var unreadable = false; try { f = Wide(file); p = Wide(args); } catch { unreadable = true; }
            if (unreadable || Forbidden(f) || Forbidden(p)) { Interlocked.Increment(ref _blocked); L("SAFETY-BLOCKED ShellExecuteW file='" + f + "' args='" + p + "'"); SetLastError(5); return (IntPtr)5; }
            return _realShell(hwnd, verb, file, args, dir, show);
        }

        private static int ShellExDetour(IntPtr info)
        {
            string f = null, p = null; var unreadable = false;
            try { f = Wide(Marshal.ReadIntPtr(info, 16)); p = Wide(Marshal.ReadIntPtr(info, 20)); } catch { unreadable = true; }   // SHELLEXECUTEINFOW x86: lpFile @16, lpParameters @20
            if (unreadable || Forbidden(f) || Forbidden(p)) { Interlocked.Increment(ref _blocked); L("SAFETY-BLOCKED ShellExecuteExW file='" + f + "' args='" + p + "'"); SetLastError(5); return 0; }
            return _realShellEx(info);
        }

        private static int CreateDetour(IntPtr token, IntPtr app, IntPtr cmd, IntPtr pa, IntPtr ta, int inherit, uint flags, IntPtr env, IntPtr dir, IntPtr si, IntPtr pi, IntPtr newToken)
        {
            string a = null, c = null; var unreadable = false; try { a = Wide(app); c = Wide(cmd); } catch { unreadable = true; }
            if (unreadable || Forbidden(a) || Forbidden(c)) { Interlocked.Increment(ref _blocked); L("SAFETY-BLOCKED CreateProcessInternalW app='" + a + "' cmd='" + c + "'"); SetLastError(5); return 0; }
            if (!_childMode || _in || pi == IntPtr.Zero || (flags & 3) != 0) return _realCreate(token, app, cmd, pa, ta, inherit, flags, env, dir, si, pi, newToken);
            _in = true;
            try
            {
                var callerSuspended = (flags & 4) != 0;
                var ok = _realCreate(token, app, cmd, pa, ta, inherit, flags | 4, env, dir, si, pi, newToken);
                if (ok == 0) return 0;
                var err = GetLastError();
                var hProcess = Marshal.ReadIntPtr(pi); var hThread = Marshal.ReadIntPtr(pi, 4); var cpid = Marshal.ReadInt32(pi, 8);   // PROCESS_INFORMATION on x86
                try { Follow(hProcess, cpid, a, c); }
                catch (Exception ex) { L("CHILD-WARN pid " + cpid + " unexpected: " + ex); }
                finally { if (!callerSuspended) ResumeThread(hThread); }
                SetLastError(err);
                return ok;
            }
            finally { _in = false; }
        }

        private static void Follow(IntPtr hProcess, int cpid, string app, string cmd)
        {
            var b = new char[1024]; var n = (uint)b.Length;
            var image = QueryFullProcessImageNameW(hProcess, 0, b, ref n) ? new string(b, 0, (int)n) : (app ?? cmd);
            var under = image.StartsWith(_root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            L("CHILD created pid " + cpid + " image " + image + " underTargetFolder=" + under);
            if (!under) return;
            var sw = Stopwatch.StartNew();
            string used = null; Exception lastEx = null;
            foreach (var attempt in new[] { "without-dependencypath", "with-SKYNET_LAUNCHER_DIR" })
            {
                try
                {
                    if (attempt.StartsWith("with"))
                    {
                        var d = Environment.GetEnvironmentVariable("SKYNET_LAUNCHER_DIR");
                        if (string.IsNullOrEmpty(d)) { L("CHILD attempt 2 impossible: SKYNET_LAUNCHER_DIR is not set"); break; }
                        Config.DependencyPath = d; Config.HelperLibraryLocation = d;
                    }
                    var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + cpid);
                    RemoteHooking.Inject(cpid, InjectionOptions.Default, _hookPath, _hookPath, _outDir, _role, (_suffix.Length > 0 ? _suffix + "." : "") + "pid" + cpid, _pid);
                    var up = ready.WaitOne(8000);
                    L("CHILD attempt '" + attempt + "' Inject returned, ready=" + up + " in " + sw.ElapsedMilliseconds + " ms; DependencyPath=" + Config.DependencyPath);
                    ready.Dispose();
                    if (up) { used = attempt; break; }
                }
                catch (Exception ex) { lastEx = ex; L("CHILD attempt '" + attempt + "' FAILED: " + ex.GetType().Name + ": " + ex.Message.Replace("\r", " ").Replace("\n", " ")); }
            }
            L("CHILD RESULT pid " + cpid + " " + (used != null ? "hooked with '" + used + "'" : "NOT hooked" + (lastEx != null ? " (" + lastEx.Message + ")" : "")));
        }
    }
}
