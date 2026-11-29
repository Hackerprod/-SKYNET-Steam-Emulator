using System.Diagnostics;
using EasyHook;
using SKYNET.Gc;

namespace SKYNET.Iface;

/// <summary>
/// Entry point of skynet-iface-hook.exe (net472; EasyHook needs .NET Framework to inject, like skynet-gc-hook.exe).
///   start  [--out DIR] [--args "..."] [--dota DIR] [--interfaces LIST] [--methods LIST]   launch Dota on the real Steam, tracer injected
///   attach --pid N [--out DIR] [--interfaces LIST] [--methods LIST]                        inject into a running dota2.exe that is not hooked by the launcher (a second EasyHook
///                                                                                          injection into a game started by "SKYNET Steam Client.exe" fails with Code 15)
///   selftest [--spec-dir DIR]                                                              offline checks of the decoders and the interposers
/// LIST for --interfaces: spec file names or interface:version, e.g. SteamFriends017,ISteamUser:023 (any file of
/// InterfaceLayoutCheck\header-spec). Default: SteamFriends017 with its 11 preset methods. --methods: names (default when
/// --interfaces is given: every method whose signature the type tables support; the others get a skip record).
/// Both inject verbs print {"dir":...,"pid":N,...} first. Normally run through `skynet-gc iface ...`.
/// </summary>
internal static class IfaceHookMain
{
    private static int Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.Length > 0 ? args[0] : "")
        {
            case "start": return Start(rest);
            case "attach": return Attach(rest);
            case "selftest": return SelfTest.Run(rest);
        }
        Console.Error.WriteLine("skynet-iface-hook.exe start|attach|selftest ...   (use: skynet-gc iface ...)");
        return 2;
    }

    private static string? Opt(string[] a, string name)
    {
        for (var i = 0; i < a.Length - 1; i++)
            if (string.Equals(a[i], name, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
        return null;
    }

    private static string SpecDir => Path.Combine(AppContext.BaseDirectory, "meta");

    private static string OutDir(string[] a) =>
        Path.GetFullPath(Opt(a, "--out") ?? Path.Combine(Path.GetTempPath(), "skynet-iface", DateTime.Now.ToString("yyyyMMdd-HHmmss")));

    // Resolves --interfaces/--methods against the committed specs; prints why and returns false on a bad name.
    internal static bool Targets(string specDir, string? interfaces, string? methodsOpt, out string ifaces, out string methods, out string json)
    {
        ifaces = methods = json = "";
        var names = new List<string>();
        var defaulted = interfaces == null;
        if (defaulted)
        {
            names.Add(Spec.DefaultIface);
            Console.WriteLine("no --interfaces given: defaulting to " + Spec.DefaultIface + " (ISteamFriends v017) with its " + Spec.DefaultMethods.Length + " preset methods");
        }
        else
        {
            foreach (var tok in interfaces!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var r = Spec.Resolve(specDir, tok, out var err);
                if (r == null) { Console.Error.WriteLine(err); return false; }
                names.Add(r);
            }
        }
        var list = methodsOpt == null || methodsOpt == "all"
            ? (defaulted && methodsOpt == null ? Spec.DefaultMethods : new string[0])
            : methodsOpt.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var m in list)
            if (!names.Any(n => Spec.Load(Path.Combine(specDir, n + ".txt")).Any(r => r.Name == m)))
            {
                Console.Error.WriteLine("method " + m + " is not in " + string.Join(", ", names));
                return false;
            }
        ifaces = string.Join(",", names);
        methods = string.Join(",", list);
        json = ",\"interfaces\":" + Json.Arr(names) + ",\"methods\":" + Json.Str(list.Length == 0 ? "all supported" : methods) + ",\"defaulted\":" + (defaulted ? "true" : "false");
        return true;
    }

    private static int Start(string[] a)
    {
        var outDir = OutDir(a);
        var win64 = Opt(a, "--dota") ?? DotaLocator.Win64Dir();
        if (win64 == null) { Console.Error.WriteLine("dota2.exe not found; pass --dota <...\\game\\bin\\win64>"); return 2; }
        if (Process.GetProcessesByName("steam").Length == 0) { Console.Error.WriteLine("Steam is not running. Start and log in to Steam first."); return 2; }
        if (!Targets(SpecDir, Opt(a, "--interfaces"), Opt(a, "--methods"), out var ifaces, out var methods, out var tj)) return 2;

        Directory.CreateDirectory(outDir);
        File.Delete(Path.Combine(outDir, "STOP"));
        var exe = Path.Combine(win64, "dota2.exe");
        var hook = typeof(IfaceHookMain).Assembly.Location;

        // What Steam itself provides when it starts a game (same as `capture start`).
        Environment.SetEnvironmentVariable("SteamAppId", "570");
        Environment.SetEnvironmentVariable("SteamGameId", "570");
        var steam = DotaLocator.SteamPath();
        if (steam != null) Environment.SetEnvironmentVariable("SteamPath", steam);

        Console.WriteLine("Launching Dota against the real Steam client with an injected DLL carries VAC risk; use it with an account you accept that risk for, and stop the capture if a VAC popup appears.");
        RemoteHooking.CreateAndInject(exe, ("-steam -console -novid " + (Opt(a, "--args") ?? "")).Trim(), 0, InjectionOptions.Default,
            hook, hook, out var pid, outDir, "launch", SpecDir, ifaces, methods);
        Console.WriteLine("{\"dir\":" + Json.Str(outDir) + ",\"pid\":" + pid + tj + "}");

        try { Process.GetProcessById(pid).WaitForExit(); } catch { }
        Console.WriteLine("game exited");
        return 0;
    }

    private static int Attach(string[] a)
    {
        if (!int.TryParse(Opt(a, "--pid"), out var pid)) { Console.Error.WriteLine("attach needs --pid N"); return 2; }
        var outDir = OutDir(a);
        if (!Targets(SpecDir, Opt(a, "--interfaces"), Opt(a, "--methods"), out var ifaces, out var methods, out var tj)) return 2;
        Directory.CreateDirectory(outDir);
        File.Delete(Path.Combine(outDir, "STOP"));
        var hook = typeof(IfaceHookMain).Assembly.Location;
        try
        {
            RemoteHooking.Inject(pid, InjectionOptions.Default, hook, hook, outDir, "attach", SpecDir, ifaces, methods);
        }
        catch (Exception ex)
        {
            // Stop-and-report: no fallback is built (a failed late injection is a finding, not something to work around).
            Console.Error.WriteLine("injection failed: " + ex.Message);
            return 2;
        }
        Console.WriteLine("{\"dir\":" + Json.Str(outDir) + ",\"pid\":" + pid + tj + "}");
        return 0;
    }
}
