using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EasyHook;
using SKYNET.Gc;
using SKYNET.Iface;

namespace SKYNET.OrigSpike;

/// <summary>
/// skynet-orig-hook.exe
///   run     [--out DIR] [--dota DIR] [--ini PATH] [--server URL] [--account N] [--persona S] [--instance S]
///           [--stage 1..4] [--seconds N] [--stage1-secs N] [--args "..."] [--kill] [--allow-running]
///           Starts dota2.exe with NO emulator DLL (the original steam_api64.dll loads) and injects the payload.
///   compare --mine friends_calls.jsonl --emu steam_api.log     equivalence of the ISteamFriends answers vs an emulator log
///   selftest                                                    builds every spec'd interface object offline
/// The same file is the injected payload assembly (SpikeEntryPoint).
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
            case "compare": return Compare(rest);
            case "selftest": return SelfTest();
        }
        Console.Error.WriteLine("skynet-orig-hook.exe run|compare|selftest ...");
        return 2;
    }

    private static string SpecDir => Path.Combine(AppContext.BaseDirectory, "meta");

    private static int Run(string[] a)
    {
        var win64 = Opt(a, "--dota") ?? DotaLocator.Win64Dir();
        if (win64 == null) { Console.Error.WriteLine("dota2.exe not found; pass --dota <...\\game\\bin\\win64>"); return 2; }
        if (!a.Contains("--allow-running") && Process.GetProcessesByName("dota2").Length > 0)
        { Console.Error.WriteLine("dota2.exe is already running; refusing to start a second one (pass --allow-running to override)."); return 3; }

        var ini = Opt(a, "--ini") ?? Path.Combine(win64, "SKYNET", "steam_api.ini");
        string IniVal(string k) { try { foreach (var l in File.ReadAllLines(ini)) { var m = Regex.Match(l, @"^\s*" + k + @"\s*=\s*(.*?)\s*$"); if (m.Success) return m.Groups[1].Value; } } catch { } return ""; }
        var server = Opt(a, "--server") ?? (IniVal("ServerUrl") is { Length: > 0 } su ? su : "http://10.0.0.1:27080/");
        var account = uint.TryParse(Opt(a, "--account") ?? IniVal("FallbackAccountId"), out var ac) ? ac : 0u;
        var persona = Opt(a, "--persona") ?? IniVal("FallbackPersonaName");
        var instance = Opt(a, "--instance") ?? "spike" + Guid.NewGuid().ToString("N").Substring(0, 24);
        var stage = int.TryParse(Opt(a, "--stage"), out var st) ? st : 4;
        var seconds = int.TryParse(Opt(a, "--seconds"), out var sc) ? sc : 150;
        var s1 = int.TryParse(Opt(a, "--stage1-secs"), out var s1s) ? s1s : 60;
        var outDir = Path.GetFullPath(Opt(a, "--out") ?? Path.Combine(AppContext.BaseDirectory, "out", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
        Directory.CreateDirectory(outDir);
        File.Delete(Path.Combine(outDir, "STOP"));

        var exe = Path.Combine(win64, "dota2.exe");
        var hook = typeof(Program).Assembly.Location;
        Environment.SetEnvironmentVariable("SteamAppId", "570");
        Environment.SetEnvironmentVariable("SteamGameId", "570");
        Directory.SetCurrentDirectory(win64);
        var gameArgs = ("-console -novid -condebug " + (Opt(a, "--args") ?? "")).Trim();
        Console.WriteLine("starting " + exe + " " + gameArgs + " (original steam_api64.dll, no emulator DLL), out=" + outDir);
        RemoteHooking.CreateAndInject(exe, gameArgs, 0, InjectionOptions.Default, hook, hook, out var pid, outDir, SpecDir, server, account, persona, instance, stage, s1, 1);
        Console.WriteLine("{\"pid\":" + pid + ",\"dir\":" + Json.Str(outDir) + ",\"server\":" + Json.Str(server) + ",\"account\":" + account + ",\"stage\":" + stage + "}");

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

    // ---- compare: our recorded ISteamFriends answers vs the emulator's log lines (same regexes as skynet-gc iface diff Rules) ----

    private static readonly (string Method, Regex Rx, Func<Match, (string[] a, string r)> F)[] EmuRules =
    {
        ("GetFriendCount", new Regex(@"^GetFriendCount \(FriendFlags = (0x[0-9A-Fa-f]+|\d+)\) = (-?\d+)$"), m => (new[] { Num(m.Groups[1].Value) }, m.Groups[2].Value)),
        ("GetFriendByIndex", new Regex(@"^GetFriendByIndex \(Index = (-?\d+), FriendFlags = (0x[0-9A-Fa-f]+|\d+)\) = (invalid|\[U:\d+:\d+\] \((\d+)\))$"), m => (new[] { m.Groups[1].Value, Num(m.Groups[2].Value) }, m.Groups[3].Value == "invalid" ? "0" : m.Groups[4].Value)),
        ("GetFriendRelationship", new Regex(@"^GetFriendRelationship \(SteamID = (\d+)\) = (\S+?)(?: \(real \S+\))?$"), m => (new[] { m.Groups[1].Value }, EnumNum("EFriendRelationship", m.Groups[2].Value))),
        ("GetFriendPersonaState", new Regex(@"^GetFriendPersonaState (\d+) = (\S+)$"), m => (new[] { m.Groups[1].Value }, EnumNum("EPersonaState", m.Groups[2].Value))),
        ("GetFriendPersonaName", new Regex(@"^GetFriendPersonaName \(SteamID = \[U:\d+:\d+\] \((\d+)\)\) = (.*)$"), m => (new[] { m.Groups[1].Value }, m.Groups[2].Value)),
        ("GetFriendGamePlayed", new Regex(@"^GetFriendGamePlayed \(SteamID = (\d+)\) = (True|False)$"), m => (new[] { m.Groups[1].Value }, m.Groups[2].Value.ToLowerInvariant())),
    };

    private static string Num(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(s.Substring(2), 16).ToString() : s;
    private static string EnumNum(string type, string name) { var arr = Types.Enums[type]; var i = Array.IndexOf(arr, name); return i >= 0 ? i.ToString() : name; }

    private static int Compare(string[] a)
    {
        var mine = Opt(a, "--mine"); var emu = Opt(a, "--emu");
        if (mine == null || emu == null) { Console.Error.WriteLine("compare --mine friends_calls.jsonl --emu steam_api.log"); return 2; }
        var M = new Dictionary<string, HashSet<string>>(); var E = new Dictionary<string, HashSet<string>>();
        void Add(Dictionary<string, HashSet<string>> d, string m, string[] args, string r) { var k = m + "(" + string.Join(",", args.Select(Num)) + ")"; if (!d.TryGetValue(k, out var s)) d[k] = s = new HashSet<string>(); s.Add(r); }
        foreach (var l in File.ReadAllLines(mine))
        {
            var o = J.Parse(l); if (o == null) continue;
            var m = J.S(o, "m"); if (!EmuRules.Any(r => r.Method == m)) continue;
            Add(M, m, J.L(o, "a").Select(x => x.ToString()!).ToArray(), J.S(o, "r"));
        }
        foreach (var raw in File.ReadAllLines(emu))
        {
            var line = raw.TrimStart(); const string pre = "SteamFriends017: ";
            if (!line.StartsWith(pre, StringComparison.Ordinal)) continue;
            var text = line.Substring(pre.Length);
            foreach (var r in EmuRules) { var m = r.Rx.Match(text); if (m.Success) { var (args, res) = r.F(m); Add(E, r.Method, args, res); break; } }
        }
        int common = 0, equal = 0; var diffs = new List<string>();
        foreach (var k in M.Keys.Intersect(E.Keys))
        {
            common++;
            if (M[k].Overlaps(E[k])) equal++; else diffs.Add(k + ": mine={" + string.Join("|", M[k]) + "} emu={" + string.Join("|", E[k]) + "}");
        }
        var onlyMine = M.Keys.Except(E.Keys).OrderBy(x => x).ToList(); var onlyEmu = E.Keys.Except(M.Keys).OrderBy(x => x).ToList();
        Console.WriteLine("keys mine=" + M.Count + " emulator=" + E.Count + " common=" + common + " equal=" + equal + " different=" + diffs.Count);
        foreach (var d in diffs) Console.WriteLine("DIFF " + d);
        foreach (var k in onlyMine.Take(15)) Console.WriteLine("only-mine " + k + " -> " + string.Join("|", M[k]));
        foreach (var k in onlyEmu.Take(15)) Console.WriteLine("only-emulator " + k + " -> " + string.Join("|", E[k]));
        var clean = common > 0 && diffs.Count == 0;
        Console.WriteLine(clean ? "RESULT: CLEAN (every common call/arg tuple has the same answer; " + onlyMine.Count + " mine-only and " + onlyEmu.Count + " emulator-only tuples are calls only one side made)" : common == 0 ? "RESULT: INCONCLUSIVE (no common tuples)" : "RESULT: DIFFERENT");
        return clean ? 0 : 1;
    }

    private static int SelfTest()
    {
        Factory.SpecDir = SpecDir; Factory.Stage = 1;
        Log.Open(Path.Combine(Path.GetTempPath(), "skynet-orig-selftest"));
        var bad = 0; var n = 0; var slots = 0;
        foreach (var f in Directory.GetFiles(SpecDir, "*.txt"))
        {
            var name = Path.GetFileNameWithoutExtension(f);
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
