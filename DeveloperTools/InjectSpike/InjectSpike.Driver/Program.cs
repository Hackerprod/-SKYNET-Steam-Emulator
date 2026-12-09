using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SKYNET.Client;
using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace InjectSpike.Driver;

/// <summary>
/// CLI: --target &lt;exe&gt; --path createandinject|hidden|afterModule|modules-probe --wait-module &lt;name&gt; --seconds N --out &lt;scratch dir&gt; [--child] [--appid N] [--args "..."]
/// The three injection paths call the launcher's real HookInjector.Start (linked unchanged); modules-probe only starts the target suspended with the real HiddenStart and compares
/// Process.Modules with EnumProcessModulesEx. Result: result_&lt;path&gt;_&lt;target&gt;.txt in --out.
/// </summary>
internal static class Program
{
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, int cb, out int needed, uint filter);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int GetModuleFileNameExW(IntPtr h, IntPtr mod, StringBuilder name, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr h, out bool wow);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr p, uint flags, char[] name, ref uint size);

    private const long MemCap = 1_500L * 1024 * 1024;
    private static readonly StringBuilder Res = new();
    private static void R(string s) { Res.AppendLine(s); Console.WriteLine(s); }

    private static int Main(string[] args)
    {
        // plan-A17 S1 verification mode: exercises SKYNET.Bootstrap64/32.dll directly
        // (named-shared-memory handshake, real ready-event name), separate from the
        // EasyHook-based paths below. See BootstrapMode.cs.
        if (args.Length > 0 && args[0] == "bootstrap")
        {
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            return BootstrapMode.Run(rest);
        }

        // plan-A17 S2 verification mode: exercises the real SKYNET.Hook.Bridge(.x86) and,
        // through it, the real unchanged HookEntryPoint -- same bootstrap mechanics as
        // "bootstrap" above, now pointed at the real bridge instead of S1's no-op stand-in.
        // See BridgeMode.cs.
        if (args.Length > 0 && args[0] == "bridge")
        {
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            return BridgeMode.Run(rest);
        }

        // plan-A17 S3 verification mode: calls the real, unmodified Aether client
        // GameInjector.cs directly (linked above) -- the production injection engine
        // itself, not a reimplementation of its mechanics. See GameInjectorMode.cs.
        if (args.Length > 0 && args[0] == "gameinjector")
        {
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            return GameInjectorMode.Run(rest);
        }

        // plan-A17 S4 verification mode: attaches the real, unmodified RunObserver.cs to the real Process
        // the real, unmodified GameInjector.cs just returned, against a deliberately crashing or hung own
        // target -- the exact in-process observer mechanism NativeLauncherRunner.cs now wires in production,
        // with no status file. See ObserverMode.cs.
        if (args.Length > 0 && args[0] == "observer")
        {
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            return ObserverMode.Run(rest);
        }

        string target = "", path = "createandinject", waitModule = "", outDir = "", extraArgs = ""; int seconds = 60; uint appId = 0; var child = false;
        for (int i = 0; i < args.Length; i++)
            switch (args[i])
            {
                case "--target": target = args[++i]; break;
                case "--path": path = args[++i]; break;
                case "--wait-module": waitModule = args[++i]; break;
                case "--seconds": seconds = int.Parse(args[++i]); break;
                case "--out": outDir = args[++i]; break;
                case "--child": child = true; break;
                case "--appid": appId = uint.Parse(args[++i]); break;
                case "--args": extraArgs = args[++i]; break;
            }
        if (target.Length == 0 || outDir.Length == 0) { Console.WriteLine("usage: --target exe --path createandinject|hidden|afterModule|modules-probe [--wait-module m] [--seconds N] --out dir [--child] [--appid N] [--args s]"); return 2; }
        var tag = path + "_" + Path.GetFileNameWithoutExtension(target);
        Directory.CreateDirectory(outDir);
        IniWriter.OutDir = outDir;
        App.LogPath = Path.Combine(outDir, "launcher_shim_" + tag + ".log");
        var resultFile = Path.Combine(outDir, "result_" + tag + ".txt");
        Environment.SetEnvironmentVariable("SPIKE_OUT", outDir);
        Environment.SetEnvironmentVariable("SKYNET_LAUNCHER_DIR", AppContext.BaseDirectory.TrimEnd('\\'));
        if (child) Environment.SetEnvironmentVariable("SPIKE_CHILD", "1");
        var started = new List<int>();
        int rc = 1;
        try
        {
            R($"cell {tag}: target={target} path={path} waitModule={waitModule} seconds={seconds} child={child} driver bitness {IntPtr.Size * 8} baseDir={AppContext.BaseDirectory}");
            if (!File.Exists(target)) { R("FAIL: target missing"); return 3; }
            var workDir = Path.GetDirectoryName(target)!;
            if (path == "modules-probe") { rc = ModulesProbe(target, workDir, started); return rc; }
            if (path == "afterModule")
            {
                if (waitModule.Length == 0) { R("FAIL: --wait-module needed"); return 2; }
                Environment.SetEnvironmentVariable("SKYNET_INJECT_WAIT_MODULE", waitModule);
                Environment.SetEnvironmentVariable("SKYNET_INJECT_DELAY_MS", "300");
            }
            var game = new GameEntry { AppId = appId, ExecutablePath = target };
            var options = new LaunchOptions { Role = "client", LogSuffix = "", Hidden = path == "hidden" };
            var sw = Stopwatch.StartNew(); int pid;
            try { pid = HookInjector.Start(game, extraArgs, workDir, options); }
            catch (Exception ex) { R($"FAIL: HookInjector.Start threw after {sw.ElapsedMilliseconds} ms: {ex.GetType().Name}: {ex.Message}"); R(ex.ToString()); return 4; }
            started.Add(pid);
            R($"HookInjector.Start returned pid {pid} after {sw.ElapsedMilliseconds} ms (real launcher code)");
            using var p = Process.GetProcessById(pid);
            var t0 = Stopwatch.StartNew(); var modulesDone = false; var exited = false; var memKill = false; long peak = 0;
            while (t0.Elapsed.TotalSeconds < seconds)
            {
                Thread.Sleep(500);
                p.Refresh();
                if (p.HasExited) { exited = true; break; }
                peak = Math.Max(peak, p.PrivateMemorySize64);
                if (p.PrivateMemorySize64 > MemCap || p.WorkingSet64 > MemCap) { memKill = true; R("MEMORY CAP hit, killing own pid " + pid); break; }
                if (!modulesDone && t0.Elapsed.TotalSeconds > 3) { modulesDone = true; CompareModules(pid, "t+3s"); }
            }
            if (exited) R($"target exited by itself after {t0.Elapsed.TotalSeconds:F1} s, exit code 0x{p.ExitCode:X}");
            else R($"target alive after {t0.Elapsed.TotalSeconds:F1} s{(memKill ? " (memory cap)" : "")}; peak private {peak / 1048576} MB");
            if (!exited && !modulesDone) CompareModules(pid, "end");
            // children the hook / target started (own tree only: ids come from the logs)
            foreach (var c in ChildPidsFromLogs(outDir, pid)) started.Add(c);
            rc = exited ? 10 : 0;
        }
        finally
        {
            foreach (var pid in started.Distinct()) KillOwn(pid, target);
            File.AppendAllText(resultFile, Res.ToString());
            AppendLogs(resultFile, outDir);
        }
        return rc;
    }

    private static int ModulesProbe(string target, string workDir, List<int> started)
    {
        var pid = HiddenStart.StartSuspendedHidden(target, "", workDir, out var hThread, out var hProcess);
        started.Add(pid);
        try
        {
            R($"started suspended (real HiddenStart.StartSuspendedHidden) pid {pid}");
            CompareModules(pid, "suspended before any loader code");
            HiddenStart.Resume(hThread);
            Thread.Sleep(2000);
            CompareModules(pid, "resumed +2s");
            return 0;
        }
        finally { HiddenStart.Terminate(hProcess); HiddenStart.Close(hThread); HiddenStart.Close(hProcess); }
    }

    private static void CompareModules(int pid, string when)
    {
        var h = OpenProcess(0x0410, false, pid);
        bool wow = false; if (h != IntPtr.Zero) IsWow64Process(h, out wow);
        R($"modules @{when}: pid {pid} wow64={wow}");
        try
        {
            using var p = Process.GetProcessById(pid);
            var names = new List<string>(); foreach (ProcessModule m in p.Modules) names.Add(m.ModuleName);
            R($"  Process.Modules: {names.Count} modules: {string.Join(",", names.Take(40))}");
        }
        catch (Exception ex) { R($"  Process.Modules THREW {ex.GetType().Name}: {ex.Message}"); }
        var ml = ModuleList.Names(pid, out var mlErr);   // the launcher's own lister (what HookInjector.WaitForModules uses for a WOW64 target)
        R(ml == null ? $"  ModuleList.Names: failed, error {mlErr}{(mlErr == ModuleList.ErrPartialCopy ? " (loader has not run: retry)" : "")}" : $"  ModuleList.Names: {ml.Count} modules, kernel32.dll={(ml.Contains("kernel32.dll", StringComparer.OrdinalIgnoreCase) ? "yes" : "no")}: {string.Join(",", ml.Take(40))}");
        if (h == IntPtr.Zero) { R("  EnumProcessModulesEx: OpenProcess failed " + Marshal.GetLastWin32Error()); return; }
        try
        {
            foreach (var (filter, label) in new[] { (0u, "DEFAULT"), (1u, "32BIT"), (2u, "64BIT"), (3u, "ALL") })
            {
                var arr = new IntPtr[1024];
                if (!EnumProcessModulesEx(h, arr, arr.Length * IntPtr.Size, out var needed, filter)) { R($"  EnumProcessModulesEx {label}: failed err {Marshal.GetLastWin32Error()}"); continue; }
                var n = Math.Min(arr.Length, needed / IntPtr.Size); var names = new List<string>();
                for (int i = 0; i < n; i++) { var sb = new StringBuilder(260); names.Add(GetModuleFileNameExW(h, arr[i], sb, 260) > 0 ? Path.GetFileName(sb.ToString()) : "?"); }
                R($"  EnumProcessModulesEx {label}: {n} modules: {string.Join(",", names.Take(40))}");
            }
        }
        finally { CloseHandle(h); }
    }

    private static IEnumerable<int> ChildPidsFromLogs(string outDir, int pid)
    {
        var found = new List<int>();
        try
        {
            foreach (var f in Directory.GetFiles(outDir, "*.log"))
            {
                if (Path.GetFileName(f).StartsWith("launcher_shim")) continue;
                string text; using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) using (var sr = new StreamReader(fs)) text = sr.ReadToEnd();
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"(?:child started pid|CHILD created pid) (\d+)")) found.Add(int.Parse(m.Groups[1].Value));
            }
        }
        catch { }
        return found;
    }

    /// <summary>Kills exactly a pid this run started, after checking its image path is the target (or a copy of it under the same folder).</summary>
    private static void KillOwn(int pid, string target)
    {
        try
        {
            var h = OpenProcess(0x1001 | 0x0400, false, pid);
            if (h == IntPtr.Zero) return;
            try
            {
                var b = new char[1024]; var n = (uint)b.Length;
                var image = QueryFullProcessImageNameW(h, 0, b, ref n) ? new string(b, 0, (int)n) : "";
                if (!string.Equals(image, target, StringComparison.OrdinalIgnoreCase)) { Console.WriteLine($"not killing pid {pid}: image '{image}' is not the target"); return; }
            }
            finally { CloseHandle(h); }
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); Console.WriteLine("killed own pid " + pid); }
        }
        catch { }
    }

    private static void AppendLogs(string resultFile, string outDir)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var f in Directory.GetFiles(outDir, "*.log").OrderBy(x => x))
            {
                sb.AppendLine("--- " + Path.GetFileName(f));
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var sr = new StreamReader(fs);
                sb.AppendLine(sr.ReadToEnd());
            }
            File.AppendAllText(resultFile, sb.ToString());
        }
        catch { }
    }
}
