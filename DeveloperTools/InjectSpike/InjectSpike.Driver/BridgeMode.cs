using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InjectSpike.Driver
{
    /// <summary>
    /// plan-A17 S2 verification: exercises the real SKYNET.Hook.Bridge(.x86) through the
    /// real, repo-built SKYNET.Bootstrap64.dll / SKYNET.Bootstrap32.dll -- now pointed at
    /// the bridge's fixed assembly name instead of S1's throwaway no-op stand-in (see
    /// SKYNET.Bootstrap\native\bootstrap.cpp's SKYNET_BOOTSTRAP_ENTRY_* macros) -- against
    /// this harness's own throwaway target (InjectSpike.NativeTarget64/32.exe, same plain
    /// native exe BootstrapMode already uses) plus a real copy of the Steamworks SDK's own
    /// redistributable steam_api64.dll/steam_api.dll (never a real game, never any file
    /// under a real Steam installation) placed beside it, so the real, unchanged
    /// HookEntryPoint.RunEmulator genuinely has a steam_api copy to find and arm.
    ///
    /// Unlike BootstrapMode, this mode calls the real SKYNET.Hook.HookEntryPoint (via the
    /// bridge) instead of a no-op stand-in, so Run() never returns (it blocks forever in
    /// the real Main() hits-table loop, exactly like an EasyHook-injected hook does today)
    /// -- this mode never waits on the target process to exit normally; it kills it itself
    /// by verified exact pid + image path once the log evidence has had time to land, same
    /// hygiene discipline as the rest of this harness.
    ///
    /// Invoked as: InjectSpike.Driver.exe bridge --target &lt;exe&gt; --bootstrap-dll &lt;path&gt;
    ///   --bridge-dir &lt;dir with SKYNET.Hook.Bridge(.x86).dll + deps&gt; --steam-api &lt;path&gt;
    ///   --out &lt;dir&gt; [--role r] [--log-suffix s] [--cross-bitness] [--timeout-ms N]
    ///
    /// Owner/quota rules this mode follows: only ever spawns its own --target exe, hard
    /// timeout on every wait, and kills by verified exact pid + image path before any
    /// TerminateProcess call -- never touches a process it did not just create.
    /// </summary>
    internal static class BridgeMode
    {
        private const uint CREATE_SUSPENDED = 0x00000004;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_READWRITE = 0x04;
        private const int FILE_MAP_WRITE = 0x0002;
        private const int FILE_MAP_READ = 0x0004;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public uint cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public uint dwX; public uint dwY; public uint dwXSize; public uint dwYSize; public uint dwXCountChars; public uint dwYCountChars;
            public uint dwFillAttribute; public uint dwFlags; public short wShowWindow; public short cbReserved2; public IntPtr lpReserved2;
            public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public uint dwProcessId; public uint dwThreadId; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MODULEENTRY32
        {
            public uint dwSize; public uint th32ModuleID; public uint th32ProcessID;
            public uint GlblcntUsage; public uint ProccntUsage; public IntPtr modBaseAddr;
            public uint modBaseSize; public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(string lpApplicationName, string lpCommandLine, IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
            string lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, uint nSize, out IntPtr lpNumberOfBytesWritten);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, uint dwStackSize,
            IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out IntPtr lpThreadId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr hThread);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetProcessId(IntPtr hProcess);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileMappingW(IntPtr hFile, IntPtr lpAttributes, uint flProtect, uint dwMaxSizeHigh, uint dwMaxSizeLow, string lpName);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

        private const int ArgsMappingMaxChars = 4096; // matches SKYNET_HOOK_ARGS_MAX_CHARS

        private static void Log(string msg) => Console.WriteLine("[bridge-mode] " + msg);

        private static bool WaitForExactPidPath(IntPtr hProcess, uint expectedPid, string expectedExeContains)
        {
            uint realPid = GetProcessId(hProcess);
            if (realPid != expectedPid) return false;
            var sb = new StringBuilder(1024);
            uint sz = (uint)sb.Capacity;
            if (!QueryFullProcessImageNameW(hProcess, 0, sb, ref sz)) return false;
            string path = sb.ToString();
            return path.IndexOf(expectedExeContains, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // G7 (cross-bitness): resolve a 32-bit kernel32.dll export's RVA by hand-parsing the
        // PE file on disk -- a 64-bit process cannot LoadLibrary a 32-bit image. Same
        // technique as BootstrapMode's own copy.
        private static uint ResolveExportRvaFromPeFile(string dllPath, string exportName)
        {
            byte[] bytes = File.ReadAllBytes(dllPath);
            using var ms = new MemoryStream(bytes);
            using var br = new BinaryReader(ms);
            ms.Position = 0x3C;
            uint peOffset = br.ReadUInt32();
            ms.Position = peOffset;
            uint sig = br.ReadUInt32();
            if (sig != 0x00004550) throw new InvalidDataException("not a PE file: " + dllPath);
            long fileHeaderStart = ms.Position;
            ms.Position = fileHeaderStart + 2;
            ushort numberOfSections = br.ReadUInt16();
            ms.Position = fileHeaderStart + 16;
            ushort sizeOfOptionalHeader = br.ReadUInt16();
            long optionalHeaderStart = fileHeaderStart + 20;
            ushort magic = BitConverter.ToUInt16(bytes, (int)optionalHeaderStart);
            if (magic != 0x10B) throw new InvalidDataException("expected PE32 (32-bit) optional header, got magic 0x" + magic.ToString("X"));
            long dataDirStart = optionalHeaderStart + 96;
            uint exportTableRva = BitConverter.ToUInt32(bytes, (int)dataDirStart);
            long sectionHeadersStart = optionalHeaderStart + sizeOfOptionalHeader;

            uint RvaToOffset(uint rva)
            {
                for (int i = 0; i < numberOfSections; i++)
                {
                    long secStart = sectionHeadersStart + i * 40;
                    uint vsize = BitConverter.ToUInt32(bytes, (int)secStart + 8);
                    uint vaddr = BitConverter.ToUInt32(bytes, (int)secStart + 12);
                    uint rawSize = BitConverter.ToUInt32(bytes, (int)secStart + 16);
                    uint rawPtr = BitConverter.ToUInt32(bytes, (int)secStart + 20);
                    uint size = Math.Max(vsize, rawSize);
                    if (rva >= vaddr && rva < vaddr + size) return rawPtr + (rva - vaddr);
                }
                throw new InvalidDataException("RVA 0x" + rva.ToString("X") + " not in any section");
            }

            long exportDirOffset = RvaToOffset(exportTableRva);
            uint numberOfNames = BitConverter.ToUInt32(bytes, (int)exportDirOffset + 24);
            uint addrOfNamesRva = BitConverter.ToUInt32(bytes, (int)exportDirOffset + 32);
            uint addrOfOrdinalsRva = BitConverter.ToUInt32(bytes, (int)exportDirOffset + 36);
            uint addrOfFunctionsRva = BitConverter.ToUInt32(bytes, (int)exportDirOffset + 28);
            long namesOffset = RvaToOffset(addrOfNamesRva);
            long ordinalsOffset = RvaToOffset(addrOfOrdinalsRva);
            long functionsOffset = RvaToOffset(addrOfFunctionsRva);

            for (uint i = 0; i < numberOfNames; i++)
            {
                uint nameRva = BitConverter.ToUInt32(bytes, (int)namesOffset + (int)(i * 4));
                long nameOff = RvaToOffset(nameRva);
                int end = (int)nameOff;
                while (bytes[end] != 0) end++;
                string name = Encoding.ASCII.GetString(bytes, (int)nameOff, end - (int)nameOff);
                if (name == exportName)
                {
                    ushort ordinalIndex = BitConverter.ToUInt16(bytes, (int)ordinalsOffset + (int)(i * 2));
                    return BitConverter.ToUInt32(bytes, (int)functionsOffset + ordinalIndex * 4);
                }
            }
            throw new InvalidDataException("export not found: " + exportName);
        }

        private static IntPtr GetRemoteModuleBase(uint pid, string moduleName)
        {
            IntPtr snap = CreateToolhelp32Snapshot(0x8 | 0x10, pid);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return IntPtr.Zero;
            try
            {
                var me = new MODULEENTRY32 { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32>() };
                if (!Module32FirstW(snap, ref me)) return IntPtr.Zero;
                do
                {
                    if (string.Equals(me.szModule, moduleName, StringComparison.OrdinalIgnoreCase)) return me.modBaseAddr;
                } while (Module32NextW(snap, ref me));
            }
            finally { CloseHandle(snap); }
            return IntPtr.Zero;
        }

        /// <summary>
        /// Writes the packed handshake string into Local\SKYNET_HOOK_ARGS_&lt;pid&gt;,
        /// strictly before the remote LoadLibraryW trigger (plan-A17 S2 point 1 /
        /// verdict-B20 C2). Format: outDir|role|logSuffix|parentPid -- the exact order
        /// HookEntryPoint's own ctor/Run already expect.
        /// </summary>
        private static IntPtr WriteArgsHandshake(uint pid, string packed)
        {
            string name = @"Local\SKYNET_HOOK_ARGS_" + pid;
            if (packed.Length > ArgsMappingMaxChars) throw new ArgumentException("handshake payload exceeds the " + ArgsMappingMaxChars + "-char cap");
            uint sizeBytes = (uint)((packed.Length + 1) * 2);
            IntPtr hMap = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, 0x04 /* PAGE_READWRITE */, 0, sizeBytes, name);
            if (hMap == IntPtr.Zero) throw new InvalidOperationException("CreateFileMappingW failed, err=" + Marshal.GetLastWin32Error());
            IntPtr view = MapViewOfFile(hMap, (uint)(FILE_MAP_WRITE | FILE_MAP_READ), 0, 0, (UIntPtr)sizeBytes);
            if (view == IntPtr.Zero) { CloseHandle(hMap); throw new InvalidOperationException("MapViewOfFile failed, err=" + Marshal.GetLastWin32Error()); }
            try
            {
                byte[] bytes = Encoding.Unicode.GetBytes(packed + "\0");
                Marshal.Copy(bytes, 0, view, bytes.Length);
            }
            finally { UnmapViewOfFile(view); }
            return hMap;
        }

        /// <summary>
        /// --target exe --bootstrap-dll path --bridge-dir dir --steam-api path --out dir
        ///   [--role r] [--log-suffix s] [--cross-bitness] [--timeout-ms N]
        ///
        /// --bridge-dir: the SKYNET.Hook.Bridge(.x86) build output folder (SKYNET.Hook.
        ///   Bridge(.x86).dll + SKYNET.Hook(.x86).dll + the EasyHook managed/native files
        ///   its own PackageReference already copied there). The freshly built bootstrap
        ///   DLL is copied into this same folder before the run, since bootstrap.cpp
        ///   resolves its managed assembly next to its own module.
        /// --steam-api: a real Steamworks SDK redistributable copy (steam_api64.dll for
        ///   the x64 run, steam_api.dll for the x86/--cross-bitness run) -- never a real
        ///   game's own copy, never anything under a real Steam installation -- copied
        ///   beside --target so the real, unchanged ShimImports.Arm has an actual
        ///   steam_api copy under the target's own folder to find, load and IAT-patch.
        /// </summary>
        internal static int Run(string[] args)
        {
            string target = "", bootstrapDll = "", bridgeDir = "", steamApi = "", outDir = "", role = "client", logSuffix = "S2";
            int timeoutMs = 10000; bool crossBitness = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--target": target = args[++i]; break;
                    case "--bootstrap-dll": bootstrapDll = args[++i]; break;
                    case "--bridge-dir": bridgeDir = args[++i]; break;
                    case "--steam-api": steamApi = args[++i]; break;
                    case "--out": outDir = args[++i]; break;
                    case "--role": role = args[++i]; break;
                    case "--log-suffix": logSuffix = args[++i]; break;
                    case "--timeout-ms": timeoutMs = int.Parse(args[++i]); break;
                    case "--cross-bitness": crossBitness = true; break;
                }
            }
            if (target.Length == 0 || bootstrapDll.Length == 0 || bridgeDir.Length == 0 || steamApi.Length == 0 || outDir.Length == 0)
            {
                Console.Error.WriteLine("usage: bridge --target exe --bootstrap-dll path --bridge-dir dir --steam-api path --out dir [--role r] [--log-suffix s] [--cross-bitness] [--timeout-ms N]");
                return 2;
            }
            if (!File.Exists(target)) { Log("FAIL: target missing: " + target); return 3; }
            if (!File.Exists(bootstrapDll)) { Log("FAIL: bootstrap dll missing: " + bootstrapDll); return 3; }
            if (!Directory.Exists(bridgeDir)) { Log("FAIL: bridge-dir missing: " + bridgeDir); return 3; }
            if (!File.Exists(steamApi)) { Log("FAIL: steam-api dll missing: " + steamApi); return 3; }

            Directory.CreateDirectory(outDir);

            // The target's own folder gets a copy of the steam_api dll beside it (never
            // touching the SDK's own copy), separate from --bridge-dir: ShimImports.Arm
            // scans the TARGET exe's own directory, while the bootstrap resolves the
            // managed bridge next to ITS OWN module (--bridge-dir).
            string targetDir = Path.Combine(outDir, "target");
            Directory.CreateDirectory(targetDir);
            string targetCopy = Path.Combine(targetDir, Path.GetFileName(target));
            File.Copy(target, targetCopy, true);
            File.Copy(steamApi, Path.Combine(targetDir, Path.GetFileName(steamApi)), true);

            string bootstrapCopy = Path.Combine(bridgeDir, Path.GetFileName(bootstrapDll));
            File.Copy(bootstrapDll, bootstrapCopy, true);

            // outDir|role|logSuffix|parentPid -- the exact order HookEntryPoint's own
            // ctor/Run expect; parentPid=0 means "not a child" (HookEntryPoint._child).
            string packed = outDir + "|" + role + "|" + logSuffix + "|0";

            // plan-A17 §6: x86 gets ONLY the delayed (non-suspended) form -- suspended x86
            // injection does not work at all (G7, a pre-existing spike finding this slice
            // does not try to fix). --cross-bitness therefore always means delayed here,
            // same as BootstrapMode's own --cross-bitness/--delayed combination.
            bool delayed = crossBitness;

            var si = new STARTUPINFO { cb = (uint)Marshal.SizeOf<STARTUPINFO>() };
            string cmdLine = "\"" + targetCopy + "\"";
            uint flags = CREATE_NO_WINDOW | (delayed ? 0 : CREATE_SUSPENDED);

            Log("CreateProcessW: " + cmdLine + (delayed ? " (not suspended, delayed form)" : " (suspended)"));
            bool created = CreateProcessW(null, cmdLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, targetDir, ref si, out var pi);
            if (!created) { Log("FAIL: CreateProcessW failed, err=" + Marshal.GetLastWin32Error()); return 1; }
            Log("target created pid=" + pi.dwProcessId);
            if (delayed) Thread.Sleep(300); // DefaultSettleMs, matching plan-A17 S6 / BootstrapMode

            IntPtr hArgsMap = IntPtr.Zero;
            EventWaitHandle readyEvent = null;
            bool ok = true;
            try
            {
                readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SKYNET_HOOK_READY_" + pi.dwProcessId);

                hArgsMap = WriteArgsHandshake(pi.dwProcessId, packed);
                Log("handshake written to Local\\SKYNET_HOOK_ARGS_" + pi.dwProcessId + ": " + packed);

                byte[] pathBytes = Encoding.Unicode.GetBytes(bootstrapCopy + "\0");
                IntPtr loadLibAddr, remoteBuf;

                if (!crossBitness)
                {
                    IntPtr hK32 = GetModuleHandleW("kernel32.dll");
                    loadLibAddr = GetProcAddress(hK32, "LoadLibraryW");
                    remoteBuf = VirtualAllocEx(pi.hProcess, IntPtr.Zero, (UIntPtr)(uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                    if (remoteBuf == IntPtr.Zero) { Log("FAIL: VirtualAllocEx err=" + Marshal.GetLastWin32Error()); ok = false; }
                    else WriteProcessMemory(pi.hProcess, remoteBuf, pathBytes, (uint)pathBytes.Length, out _);
                }
                else
                {
                    IntPtr remoteK32Base = IntPtr.Zero;
                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                    while (DateTime.UtcNow < deadline)
                    {
                        remoteK32Base = GetRemoteModuleBase(pi.dwProcessId, "kernel32.dll");
                        if (remoteK32Base != IntPtr.Zero) break;
                        Thread.Sleep(50);
                    }
                    if (remoteK32Base == IntPtr.Zero)
                    {
                        Log("FAIL: kernel32.dll not mapped in x86 target within timeout");
                        ok = false; loadLibAddr = IntPtr.Zero; remoteBuf = IntPtr.Zero;
                    }
                    else
                    {
                        string sysWow64Kernel32 = Path.Combine(Environment.GetEnvironmentVariable("WINDIR") ?? "C:\\Windows", "SysWOW64", "kernel32.dll");
                        uint rva = ResolveExportRvaFromPeFile(sysWow64Kernel32, "LoadLibraryW");
                        loadLibAddr = IntPtr.Add(remoteK32Base, (int)rva);
                        remoteBuf = VirtualAllocEx(pi.hProcess, IntPtr.Zero, (UIntPtr)(uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                        if (remoteBuf == IntPtr.Zero) { Log("FAIL: VirtualAllocEx err=" + Marshal.GetLastWin32Error()); ok = false; }
                        else WriteProcessMemory(pi.hProcess, remoteBuf, pathBytes, (uint)pathBytes.Length, out _);
                    }
                }

                if (ok)
                {
                    IntPtr hRemoteThread = CreateRemoteThread(pi.hProcess, IntPtr.Zero, 0, loadLibAddr, remoteBuf, 0, out _);
                    if (hRemoteThread == IntPtr.Zero) { Log("FAIL: CreateRemoteThread err=" + Marshal.GetLastWin32Error()); ok = false; }
                    else
                    {
                        uint waitRes = WaitForSingleObject(hRemoteThread, (uint)timeoutMs);
                        GetExitCodeThread(hRemoteThread, out uint exitCode);
                        Log("remote LoadLibraryW thread wait=" + waitRes + " exitCode(HMODULE low32)=0x" + exitCode.ToString("X"));
                        CloseHandle(hRemoteThread);
                        if (waitRes != 0) { Log("FAIL: remote inject thread did not finish in time"); ok = false; }
                        else if (exitCode == 0) { Log("FAIL: LoadLibraryW returned NULL in target"); ok = false; }
                    }
                }

                if (!ok)
                {
                    Log("injection failed, killing target (verified pid=" + pi.dwProcessId + ")");
                    if (WaitForExactPidPath(pi.hProcess, pi.dwProcessId, Path.GetFileName(target))) TerminateProcess(pi.hProcess, 1);
                    return 1;
                }

                bool signaled = readyEvent.WaitOne(timeoutMs);
                Log("ready-event wait result=" + (signaled ? "SIGNALED" : "TIMEOUT/FAIL"));

                if (!signaled)
                {
                    Log("target never signalled ready within " + timeoutMs + "ms -> killing by verified exact pid, not resuming");
                    if (WaitForExactPidPath(pi.hProcess, pi.dwProcessId, Path.GetFileName(target))) TerminateProcess(pi.hProcess, 2);
                    Console.WriteLine("BRIDGE_RESULT=READY_TIMEOUT pid=" + pi.dwProcessId);
                    return 3;
                }

                if (!delayed)
                {
                    Log("ResumeThread: resuming the target's main thread; the real HookEntryPoint.Run() is now running forever on the bootstrap's own worker thread");
                    ResumeThread(pi.hThread);
                }
                else
                {
                    Log("delayed form: target was never suspended; the real HookEntryPoint.Run() is now running forever on the bootstrap's own worker thread");
                }

                // HookEntryPoint.Run() never returns (it blocks in its own infinite Main()
                // loop) -- this mode does not wait for the process to exit by itself. It
                // gives the real hook logic (config resolve, ShimImports.Arm, at least one
                // 2 s hits-table write) time to run and log, then kills its own target by
                // verified exact pid + image path, same hygiene as the rest of this harness.
                int grace = Math.Max(timeoutMs, 6000);
                Log("letting the real hook run for " + grace + " ms before killing the target (own pid, verified)...");
                Thread.Sleep(grace);

                bool gotExit = GetExitCodeProcess(pi.hProcess, out uint exitCodeNow);
                bool stillRunning = gotExit && exitCodeNow == 259; // STILL_ACTIVE
                if (stillRunning)
                {
                    Log("target still running after the grace period (expected: Run() blocks forever) -> killing by verified exact pid");
                    if (WaitForExactPidPath(pi.hProcess, pi.dwProcessId, Path.GetFileName(target))) TerminateProcess(pi.hProcess, 0);
                }
                else
                {
                    Log("target exited on its own with code 0x" + exitCodeNow.ToString("X") + " (native target's own 5 s spin ended before the kill)");
                }

                Console.WriteLine("BRIDGE_RESULT=DONE pid=" + pi.dwProcessId + " logDir=" + outDir);
                Log("DONE pid=" + pi.dwProcessId);
                return 0;
            }
            finally
            {
                readyEvent?.Dispose();
                if (hArgsMap != IntPtr.Zero) CloseHandle(hArgsMap);
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                try { File.Delete(bootstrapCopy); } catch { }
            }
        }
    }
}
