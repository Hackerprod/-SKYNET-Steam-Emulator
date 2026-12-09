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
            var sawHung = new ManualResetEventSlim(false); // the card-line signal (RunVerdict.Classify never marks "hung" Final: the player decides, the game may still recover)
            observer.VerdictChanged += (_, v) =>
            {
                verdicts.Add(v.State);
                Log("VerdictChanged: " + v.State + " (" + v.Confidence + ") " + v.Summary);
                if (v.State == VerdictState.Hung) sawHung.Set();
            };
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
            // Mirrors NativeLauncherRunner's own (now-fixed, verdict-D20) GameProcessSpawned ctor: Process.ExitCode
            // is unreliable on a Process obtained via GetProcessById (exactly what GameInjector.Start returns)
            // unless EnableRaisingEvents is set before it exits -- but setting EnableRaisingEvents itself throws
            // InvalidOperationException when the target already exited that fast (--crash's ExitProcess as main()'s
            // first instruction: a real, structural race, reproduced 2/2 by D). Caught the same way: an already-
            // exited target is not this harness's failure to report as a crash of itself.
            try { proc.EnableRaisingEvents = true; } catch (InvalidOperationException) { Log("EnableRaisingEvents: process already exited before it could be armed (the real race verdict-D20 found)"); }
            observer.Attach(proc);

            bool ok;
            if (scenario == "hang")
            {
                // "hung" is deliberately never Final (RunVerdict.Classify: the player decides, a hung window may still
                // recover) -- it is exactly the card-line signal DiagRunUi.CardLine shows while the game keeps running.
                // Wait for that signal first (the real, owner-visible proof of this slice), THEN end the run ourselves
                // (standing in for the player closing an unresponsive game) to also prove the Finished/dialog half.
                var sawHungInTime = sawHung.Wait(timeoutMs);
                Log(sawHungInTime ? "hang confirmed live (card-line signal)" : "FAIL: never saw a Hung VerdictChanged within " + timeoutMs + " ms");
                var stillRunning1 = false;
                try { stillRunning1 = !proc.HasExited; } catch { }
                if (stillRunning1 && VerifiedOwnPid(proc.Id, Path.GetFileName(target)))
                {
                    Log("ending the hung run ourselves (standing in for the player closing it) -> killing by verified exact pid " + proc.Id);
                    try { proc.Kill(); } catch { }
                }
                var finishedInTime = done.Wait(Math.Max(timeoutMs / 2, 10000));
                if (!finishedInTime) Log("FAIL: observer did not report Finished after the kill");
                ok = sawHungInTime && finishedInTime && finalReport != null;
            }
            else
            {
                var waited = done.Wait(timeoutMs);
                if (!waited) Log("FAIL: observer did not finish within " + timeoutMs + " ms");
                var stillRunning2 = false;
                try { stillRunning2 = !proc.HasExited; } catch { }
                if (stillRunning2 && VerifiedOwnPid(proc.Id, Path.GetFileName(target)))
                {
                    Log("target still running after the wait -> killing by verified exact pid " + proc.Id);
                    try { proc.Kill(); } catch { }
                }
                ok = waited && finalReport != null && finalReport.Verdict.State == VerdictState.Crashed;
            }
            observer.Dispose();

            Log("verdict sequence: " + string.Join(" -> ", verdicts));
            Console.WriteLine("OBSERVER_RESULT=" + (ok ? "PASS" : "FAIL") + " scenario=" + scenario
                + " got=" + (finalReport?.Verdict.State ?? "(none)") + " bundleDir=" + (finalReport?.BundleDir ?? "(none)") + " pid=" + proc.Id);
            return ok ? 0 : 1;
        }
    }
}
