using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace InjectSpike.Driver
{
    /// <summary>
    /// plan-A17 S3 verification: calls the real, unmodified
    /// SKYNET Aether Client\Services\Inject\GameInjector.cs (linked above, see
    /// InjectSpike.Driver.csproj) directly -- not a reimplementation of its logic, the
    /// actual production file -- against this harness's own throwaway target
    /// (InjectSpike.NativeTarget64.exe) plus a real copy of the Steamworks SDK's own
    /// redistributable steam_api64.dll (never a real game, never anything under a real
    /// Steam installation) placed beside it, exactly as S2's BridgeMode did. baseDir is
    /// built from the already-proven S1/S2 outputs (SKYNET.Bootstrap64.dll,
    /// SKYNET.Hook.Bridge.dll, SKYNET.Hook.dll, EasyHook.dll/EasyHook64.dll/
    /// EasyLoad64.dll/EasyHook64Svc.exe) so GameInjector.Start's own file-presence checks
    /// and HookShadow.Prepare's extended extraFiles overload run for real, not stubbed.
    ///
    /// Invoked as: InjectSpike.Driver.exe gameinjector --target &lt;exe&gt; --basedir &lt;dir with
    ///   the 6 files above&gt; --steam-api &lt;path&gt; --out &lt;dir&gt; [--delayed] [--timeout-ms N]
    ///
    /// Owner/quota rules this mode follows: only ever spawns its own --target exe, hard
    /// timeout on every wait, and kills by verified exact pid + image path before any
    /// TerminateProcess call -- never touches a process it did not just create.
    /// </summary>
    internal static class GameInjectorMode
    {
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        private static void Log(string msg) => Console.WriteLine("[gameinjector-mode] " + msg);

        private static bool VerifiedOwnPid(int pid, string expectedExeContains)
        {
            var h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return false;
            try
            {
                var sb = new StringBuilder(1024);
                var sz = (uint)sb.Capacity;
                if (!QueryFullProcessImageNameW(h, 0, sb, ref sz)) return false;
                return sb.ToString().IndexOf(expectedExeContains, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            finally { CloseHandle(h); }
        }

        internal static int Run(string[] args)
        {
            string target = "", baseDir = "", steamApi = "", outDir = ""; var delayed = false; var timeoutMs = 15000;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--target": target = args[++i]; break;
                    case "--basedir": baseDir = args[++i]; break;
                    case "--steam-api": steamApi = args[++i]; break;
                    case "--out": outDir = args[++i]; break;
                    case "--delayed": delayed = true; break;
                    case "--timeout-ms": timeoutMs = int.Parse(args[++i]); break;
                }
            }
            if (target.Length == 0 || baseDir.Length == 0 || steamApi.Length == 0 || outDir.Length == 0)
            {
                Console.Error.WriteLine("usage: gameinjector --target exe --basedir dir --steam-api path --out dir [--delayed] [--timeout-ms N]");
                return 2;
            }
            if (!File.Exists(target)) { Log("FAIL: target missing: " + target); return 3; }
            if (!File.Exists(steamApi)) { Log("FAIL: steam-api dll missing: " + steamApi); return 3; }

            Directory.CreateDirectory(outDir);
            var targetDir = Path.Combine(outDir, "target");
            Directory.CreateDirectory(targetDir);
            var targetCopy = Path.Combine(targetDir, Path.GetFileName(target));
            File.Copy(target, targetCopy, true);
            File.Copy(steamApi, Path.Combine(targetDir, Path.GetFileName(steamApi)), true);

            var logged = new List<string>();
            void CaptureLog(string s) { Log(s); logged.Add(s); }

            var waitModules = delayed ? new List<string> { "kernel32.dll" } : new List<string>();
            var result = SKYNET.Aether.Client.Services.Inject.GameInjector.Start(targetCopy, "", targetDir, baseDir, outDir, "client", "GI3", waitModules, delayed ? 300 : 0, CaptureLog);

            if (!result.Ok)
            {
                Log("FAIL: GameInjector.Start reported: " + result.Error);
                return 1;
            }

            var proc = result.Process!;
            Log("GameInjector.Start returned the real game process, pid=" + proc.Id);

            // HookEntryPoint.Run() never returns (its own infinite Main() loop): give the real hook time to
            // resolve config / arm the shim / write at least one hits-table line, then kill the own target by
            // verified exact pid + image path -- same hygiene the rest of this harness already uses.
            Thread.Sleep(Math.Max(timeoutMs, 6000));

            var stillRunning = false;
            try { stillRunning = !proc.HasExited; } catch { }
            if (stillRunning && VerifiedOwnPid(proc.Id, Path.GetFileName(target)))
            {
                Log("target still running after the grace period (expected: Run() blocks forever) -> killing by verified exact pid " + proc.Id);
                try { proc.Kill(); } catch { }
            }
            else
            {
                Log("target was not found running under its own verified pid/path after the grace period");
            }

            var logFile = Path.Combine(outDir, "steam_api.GI3.log");
            if (File.Exists(logFile))
            {
                Log("steam_api.GI3.log exists (" + new FileInfo(logFile).Length + " bytes) -- real HookEntryPoint output, read below:");
                foreach (var line in File.ReadAllLines(logFile)) Log("  " + line);
            }
            else Log("steam_api.GI3.log was not found at " + logFile);

            Console.WriteLine("GAMEINJECTOR_RESULT=DONE pid=" + proc.Id + " logDir=" + outDir);
            return 0;
        }
    }
}
