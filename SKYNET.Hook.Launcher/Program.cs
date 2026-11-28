using System.Diagnostics;
using System.Text;
using EasyHook;
using SKYNET.Iface;

using SKYNET.Hook;

namespace SKYNET.Hook.Launcher;

/// <summary>
/// skynet-hook.exe
///   run     [--out DIR] [--dota DIR] [--ini PATH] [--server URL] [--account N] [--persona S] [--instance S]
///           [--stage 1..4] [--seconds N] [--stage1-secs N] [--args "..."] [--role client|dedicated] [--log-suffix S] [--kill] [--allow-running]
///           Starts dota2.exe with NO emulator DLL (the original steam_api64.dll loads) and injects SKYNET.Hook.dll.
///   selftest                                                    builds every spec'd interface object offline
/// </summary>
internal static class Program
{
    private static string? Opt(string[] a, string n) { for (var i = 0; i < a.Length - 1; i++) if (string.Equals(a[i], n, StringComparison.OrdinalIgnoreCase)) return a[i + 1]; return null; }

    private static int Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.Length > 0 ? args[0] : "")
        {
            case "run": return Run(rest);
            case "selftest": return SelfTest();
        }
        Console.Error.WriteLine("skynet-hook.exe run|selftest ...");
        return 2;
    }

    /// <summary>Optional spec override folder: meta\ beside the exe when it exists (specs are embedded in SKYNET.Hook.dll otherwise).</summary>
    private static string SpecDir { get { var d = Path.Combine(AppContext.BaseDirectory, "meta"); return Directory.Exists(d) ? d : ""; } }

    private static int Run(string[] a)
    {
        var win64 = Opt(a, "--dota"); var dotaFrom = "--dota";
        if (win64 == null) win64 = DotaPath.Win64Dir(out dotaFrom);
        if (win64 == null) { Console.Error.WriteLine("dota2.exe not found (launcher library, Steam registry/libraries); pass --dota <...\\game\\bin\\win64>"); return 2; }
        if (!a.Contains("--allow-running") && Process.GetProcessesByName("dota2").Length > 0)
        { Console.Error.WriteLine("dota2.exe is already running; refusing to start a second one (pass --allow-running to override)."); return 3; }

        var gameArgs = ("-console -novid -condebug " + (Opt(a, "--args") ?? "")).Trim();
        var ini = Opt(a, "--ini") ?? HookConfig.DefaultIniPath(win64);
        // Explicit overrides only; the payload reads the ini itself (same HookConfig.Resolve, so the log shows exactly what it used).
        var server = Opt(a, "--server") ?? "";
        var account = Opt(a, "--account") ?? "";
        var persona = Opt(a, "--persona") ?? "";
        var instance = Opt(a, "--instance") ?? "";
        var role = HookConfig.ResolveRole(Opt(a, "--role") ?? "", gameArgs);          // env SKYNET_PROCESS_ROLE first, then -dedicated; passed explicitly, not left to env inheritance
        var logSuffix = HookConfig.SanitiseSuffix(Opt(a, "--log-suffix") ?? Environment.GetEnvironmentVariable("SKYNET_LOG_SUFFIX") ?? "");
        var cfg = HookConfig.Resolve(ini, server, account, persona, instance, role, logSuffix, gameArgs);
        var stage = int.TryParse(Opt(a, "--stage"), out var st) ? st : 4;
        var seconds = int.TryParse(Opt(a, "--seconds"), out var sc) ? sc : 150;
        var s1 = int.TryParse(Opt(a, "--stage1-secs"), out var s1s) ? s1s : 60;
        var outDir = Path.GetFullPath(Opt(a, "--out") ?? Path.Combine(AppContext.BaseDirectory, "out", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
        Directory.CreateDirectory(outDir);
        File.Delete(Path.Combine(outDir, "STOP"));

        var exe = Path.Combine(win64, "dota2.exe");
        var hook = typeof(HookEntryPoint).Assembly.Location;
        Environment.SetEnvironmentVariable("SteamAppId", cfg.ReportedAppId.ToString());
        Environment.SetEnvironmentVariable("SteamGameId", cfg.ReportedAppId.ToString());
        Directory.SetCurrentDirectory(win64);
        Console.WriteLine("starting " + exe + " " + gameArgs + " (original steam_api64.dll, no emulator DLL), out=" + outDir);
        Console.WriteLine("dota folder: " + win64 + " (" + dotaFrom + ")");
        Console.WriteLine("config: " + cfg);
        RemoteHooking.CreateAndInject(exe, gameArgs, 0, InjectionOptions.Default, hook, hook, out var pid, outDir, SpecDir, ini, server, account, persona, instance, stage, s1, 1, role, logSuffix);
        Console.WriteLine("{\"pid\":" + pid + ",\"dir\":" + Json.Str(outDir) + ",\"server\":" + Json.Str(cfg.ServerUrl) + ",\"account\":" + cfg.AccountId + ",\"stage\":" + stage + ",\"role\":" + Json.Str(cfg.Role) + "}");

        var sw = Stopwatch.StartNew();
        Process? p = null; try { p = Process.GetProcessById(pid); } catch { }
        var exited = false; var exitCode = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            if (p == null || p.HasExited) { exited = true; try { exitCode = p!.ExitCode; } catch { } break; }
            Thread.Sleep(500);
        }
        var aliveAtEnd = !exited;
        File.WriteAllText(Path.Combine(outDir, "STOP"), "");
        Thread.Sleep(1500);
        if (a.Contains("--kill") && p != null && !p.HasExited) { try { p.Kill(); } catch { } Console.WriteLine("killed our dota2.exe pid " + pid); }
        var stages = File.Exists(Path.Combine(outDir, "stages.json")) ? File.ReadAllText(Path.Combine(outDir, "stages.json")) : "null";
        File.WriteAllText(Path.Combine(outDir, "result.json"),
            "{\"pid\":" + pid + ",\"ranSeconds\":" + (int)sw.Elapsed.TotalSeconds + ",\"processExitedEarly\":" + (exited ? "true" : "false") + ",\"exitCode\":" + exitCode + ",\"aliveAtEnd\":" + (aliveAtEnd ? "true" : "false") + ",\"stages\":" + stages + "}");
        Console.WriteLine(exited ? "dota2.exe EXITED after " + (int)sw.Elapsed.TotalSeconds + " s, exit code 0x" + exitCode.ToString("X") : "dota2.exe alive after " + seconds + " s");
        Console.WriteLine(stages);
        return 0;
    }

    private static int SelfTest()
    {
        Factory.SpecDir = SpecDir; Factory.Stage = 1;
        Log.Open(Path.Combine(Path.GetTempPath(), "skynet-orig-selftest"));
        var bad = 0; var n = 0; var slots = 0;
        foreach (var name in SpecStore.Names())
        {
            var p = Factory.Get(name, false); n++;
            var o = Factory.ByPtr(p);
            if (o == null) { bad++; Console.WriteLine("no object for " + name); continue; }
            slots += o.Slots.Length;
            for (var i = 0; i < o.Slots.Length; i++)
                if (System.Runtime.InteropServices.Marshal.ReadIntPtr(o.Vtable, i * 8) == IntPtr.Zero) { bad++; Console.WriteLine(name + " slot " + i + " null"); }
        }
        Console.WriteLine("selftest: " + n + " interface objects, " + slots + " slots built, " + bad + " problems");
        return bad == 0 ? 0 : 1;
    }
}
