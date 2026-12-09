using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Client.Diag;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace InjectSpike.Driver
{
    /// <summary>
    /// plan-A17 S4 verification: proves the real, unmodified RunObserver.cs genuinely classifies a real crash
    /// and a real hang of this harness's own throwaway target (InjectSpike.NativeTarget64.exe --crash /
    /// --hangwindow), attached to the exact Process the real, unmodified GameInjector.cs just returned -- the
    /// same two calls, in the same order (construct the observer before the game starts, Attach once
    /// GameInjector returns the Process), that NativeLauncherRunner.cs now makes in production. No status
    /// file: the observer's VerdictChanged/Finished events are read directly here, exactly as the shipped
    /// client's LaunchBridge.cs reads them.
    ///
    /// Invoked as: InjectSpike.Driver.exe observer --target &lt;exe&gt; --basedir &lt;dir with the 6 hook/
    ///   bootstrap/bridge files&gt; --steam-api &lt;path&gt; --out &lt;dir&gt; --scenario crash|hang [--timeout-ms N]
    ///
    /// Owner/quota rules this mode follows: only ever spawns its own --target exe, hard timeout on the wait,
    /// kills by verified exact pid + image path before any Kill call -- never touches a process it did not
    /// just create. DiagThresholds.Scaled (an existing self-check seam) keeps the whole run to seconds, not
    /// minutes.
    /// </summary>
    internal static class ObserverMode
    {
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        private static void Log(string msg) => Console.WriteLine("[observer-mode] " + msg);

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
            string target = "", baseDir = "", steamApi = "", outDir = "", scenario = "crash";
            var timeoutMs = 40000;
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--target": target = args[++i]; break;
                    case "--basedir": baseDir = args[++i]; break;
                    case "--steam-api": steamApi = args[++i]; break;
                    case "--out": outDir = args[++i]; break;
                    case "--scenario": scenario = args[++i]; break;
                    case "--timeout-ms": timeoutMs = int.Parse(args[++i]); break;
                }
            }
            if (target.Length == 0 || baseDir.Length == 0 || steamApi.Length == 0 || outDir.Length == 0 || (scenario != "crash" && scenario != "hang"))
            {
                Console.Error.WriteLine("usage: observer --target exe --basedir dir --steam-api path --out dir --scenario crash|hang [--timeout-ms N]");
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

            // Never the real %AppData% bundles folder: DiagBundles' own test seam redirects it into scratch.
            DiagBundles.RootOverride = Path.Combine(outDir, "diagnostics");
            IniWriter.OutDir = outDir; // Shims.cs's fake IniWriter.SkynetDir: the hook log family lands in outDir, same as GameInjectorMode.cs/BridgeMode.cs already do

            var game = new GameEntry { Name = "InjectSpikeObserverTarget", AppId = 480, ExecutablePath = targetCopy };
            // A check cannot wait minutes for a real 10 s HungMs/60 s SteadyAfterMs: DiagThresholds.Scaled is the existing seam built for exactly this.
            var th = DiagThresholds.Default.Scaled(0.1);

            var observer = new RunObserver(game, "OBS4", th);
            var verdicts = new List<string>();
            RunReport? finalReport = null;
            var done = new ManualResetEventSlim(false);
            observer.VerdictChanged += (_, v) => { verdicts.Add(v.State); Log("VerdictChanged: " + v.State + " (" + v.Confidence + ") " + v.Summary); };
            observer.Finished += r => { finalReport = r; Log("Finished: " + r.Verdict.State + " worstWasEarlier=" + r.WorstWasEarlier + " bundleDir=" + r.BundleDir); done.Set(); };

            // hang: the non-suspended/delayed form (plan-A17 §4 row 3), so the target's own ShowWindow runs on
            // its own main thread right away, same shape S2/S3's own "--delayed" already proved against this
            // harness's targets. crash: the plain hidden-suspended form -- the target exits in its first
            // instruction, well before any window would matter.
            var gameArgs = scenario == "hang" ? "--hangwindow" : "--crash";
            var waitModules = scenario == "hang" ? new List<string> { "kernel32.dll" } : new List<string>();
            var settleMs = scenario == "hang" ? 50 : 0;
            Log("GameInjector.Start: target=" + targetCopy + " args=" + gameArgs + " scenario=" + scenario);
            var result = SKYNET.Aether.Client.Services.Inject.GameInjector.Start(targetCopy, gameArgs, targetDir, baseDir, outDir, "client", "OBS4", waitModules, settleMs);
            if (!result.Ok) { Log("FAIL: GameInjector.Start reported: " + result.Error); observer.Dispose(); return 1; }

            var proc = result.Process!;
            Log("GameInjector.Start returned the real game process, pid=" + proc.Id);
            observer.Attach(proc);

            var waited = done.Wait(timeoutMs);
            if (!waited) Log("FAIL: observer did not finish within " + timeoutMs + " ms");

            var stillRunning = false;
            try { stillRunning = !proc.HasExited; } catch { }
            if (stillRunning && VerifiedOwnPid(proc.Id, Path.GetFileName(target)))
            {
                Log("target still running after the wait -> killing by verified exact pid " + proc.Id);
                try { proc.Kill(); } catch { }
            }
            observer.Dispose();

            var expected = scenario == "hang" ? VerdictState.Hung : VerdictState.Crashed;
            var ok = waited && finalReport != null && finalReport.Verdict.State == expected;
            Log("verdict sequence: " + string.Join(" -> ", verdicts));
            Console.WriteLine("OBSERVER_RESULT=" + (ok ? "PASS" : "FAIL") + " scenario=" + scenario + " expected=" + expected
                + " got=" + (finalReport?.Verdict.State ?? "(none)") + " bundleDir=" + (finalReport?.BundleDir ?? "(none)") + " pid=" + proc.Id);
            return ok ? 0 : 1;
        }
    }
}
