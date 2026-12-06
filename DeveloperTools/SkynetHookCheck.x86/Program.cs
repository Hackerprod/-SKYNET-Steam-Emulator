using System.Runtime.InteropServices;
using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// SkynetHookCheck.exe (x86): the offline selftest of SKYNET.Hook.x86.
///   selftest [--server URL]            builds every spec'd interface object with native thiscall stubs, then the abi / shim / stall / launch-guard suites; Valve's own x86 steam_api.dll is the third-party caller
///   bindmatrix --write FILE            regenerates baseline\bindmatrix_x86.tsv
/// A suite that the x64 selftest runs is either run here or listed as skipped with its reason; an unclassified suite is a failure, and fewer suites run than baseline\suites_x86.txt says is a failure.
/// </summary>
internal static class Program
{
    private static readonly string[] X64Suites =
    {
        "interfaces", "iat-real-dlls", "nospec", "struct-layouts", "netsockets", "matchmaking-servers", "small-ifaces", "content", "netfamilies", "childhook", "relay", "nettap", "capture-role",
        "capture-uploader", "gc-bridge", "stall", "baseline-bound", "bindmatrix", "float-shapes", "gc-tap", "entry-points", "attach-selftest",
    };

    private static readonly Dictionary<string, string> Skips = new Dictionary<string, string>
    {
        ["struct-layouts"] = "x64 DFD delegates; the x86 abi canaries cover struct returns and float/double arguments",
        ["netsockets"] = "x64 calli callers (the game-side socket flavours are covered by the relay suite)",
        ["matchmaking-servers"] = "x64 calli callers and the Winapi game vtable calls (thiscall port is slice 1c)",
        ["small-ifaces"] = "x64 calli callers (port is slice 1c)",
        ["content"] = "x64 calli callers (port is slice 1c)",
        ["netfamilies"] = "x64 calli callers",
        ["capture-role"] = "the capture role is x64 only",
        ["gc-bridge"] = "its harness installs the network tap, whose native thunks are x64 code (slice 5)",
        ["float-shapes"] = "x64 register-position float shapes do not exist on x86",
    };

    private static int Main(string[] args)
    {
        switch (args.Length > 0 ? args[0] : "")
        {
            case "selftest": return SelfTest(args.Skip(1).ToArray());
            case "bindmatrix": return args.Length == 3 && args[1] == "--write" ? WriteMatrix(args[2]) : 2;
        }
        Console.Error.WriteLine("SkynetHookCheck.exe (x86) selftest [--server URL] | bindmatrix --write FILE");
        return 2;
    }

    private static List<string> Matrix()
    {
        var lines = new List<string>();
        foreach (var name in SpecStore.Names().OrderBy(x => x, StringComparer.Ordinal))
            foreach (var gs in new[] { false, true })
            {
                var o = Factory.ByPtr(Factory.Get(name, gs));
                if (o == null) continue;
                foreach (var s in o.Slots.Where(x => x != null && x.Impl != null))
                    lines.Add((gs ? "GS " : "") + name + "." + s.Row.Name + "\tN=" + s.Abi!.N + " ret=" + s.Abi.Ret + (s.Abi.Hidden ? " hidden" : ""));
        }
        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    private static int WriteMatrix(string path) { Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest-x86")); File.WriteAllLines(path, Matrix()); Console.WriteLine("bindmatrix: wrote " + path); return 0; }

    private static int BindMatrix()
    {
        var bad = 0;
        var basePath = AbiChecks.Repo(@"DeveloperTools\SkynetHookCheck.x86\baseline\bindmatrix_x86.tsv");
        var x64Path = AbiChecks.Repo(@"DeveloperTools\SkynetHookCheck\baseline\bindmatrix.tsv");
        if (basePath == null || x64Path == null) { Console.WriteLine("selftest bindmatrix: FAIL baselines not found"); return 1; }
        var got = Matrix(); var want = File.ReadAllLines(basePath).Where(l => l.Trim().Length != 0).ToList();
        foreach (var l in got.Except(want, StringComparer.Ordinal)) { bad++; Console.WriteLine("selftest bindmatrix: new or changed " + l.Replace("\t", " -> ")); }
        foreach (var l in want.Except(got, StringComparer.Ordinal)) { bad++; Console.WriteLine("selftest bindmatrix: lost or changed " + l.Replace("\t", " -> ")); }
        // the x86 build binds exactly the slots the x64 build binds (only the shape differs)
        var k86 = new HashSet<string>(got.Select(l => l.Split('\t')[0]), StringComparer.Ordinal); var k64 = new HashSet<string>(File.ReadAllLines(x64Path).Where(l => l.Trim().Length != 0).Select(l => l.Split('\t')[0]), StringComparer.Ordinal);
        foreach (var k in k86.Except(k64)) { bad++; Console.WriteLine("selftest bindmatrix: bound only on x86: " + k); }
        foreach (var k in k64.Except(k86)) { bad++; Console.WriteLine("selftest bindmatrix: bound only on x64: " + k); }
        Console.WriteLine("selftest bindmatrix: " + got.Count + " bound slots, same set as x64" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }

    private static int BaselineBound()
    {
        var dir = AbiChecks.Repo(@"DeveloperTools\SkynetHookCheck\baseline");
        if (dir == null) { Console.WriteLine("selftest baseline: FAIL no baseline folder"); return 1; }
        var bad = 0; var n = 0;
        foreach (var file in Directory.GetFiles(dir, "*.txt"))
            foreach (var raw in File.ReadAllLines(file))
            {
                var l = raw.TrimEnd('\r', '\n'); if (l.Trim().Length == 0 || l[0] == '#') continue;
                var f = l.Split('\t'); if (f.Length < 2 || !string.Equals(f[1].Trim(), "OVERRIDE", StringComparison.OrdinalIgnoreCase)) continue;
                var key = f[0].Trim(); var gs = key.StartsWith("GS ", StringComparison.Ordinal); if (gs) key = key.Substring(3);
                var dot = key.IndexOf('.'); var o = Factory.ByPtr(Factory.Get(key.Substring(0, dot), gs)); n++;
                var slot = o?.Slots.FirstOrDefault(x => x != null && x.Row.Name == key.Substring(dot + 1));
                if (slot == null || slot.Impl == null) { bad++; Console.WriteLine("selftest baseline: " + Path.GetFileName(file) + " " + f[0] + " is no longer an override"); }
            }
        Console.WriteLine("selftest baseline: " + n + " OVERRIDE slots still bound" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }

    private static int NoSpec()
    {
        var before = ShimStats.IfaceNoSpec;
        var p = Factory.Get("SteamSelfTestNoSpec001", false);
        var ok = p != IntPtr.Zero && ShimStats.IfaceNoSpec == before + 1 && Factory.Get("SteamSelfTestNoSpec001", false) == p && ShimStats.IfaceNoSpec == before + 1;
        if (ok)
        {
            var o = Factory.ByPtr(p)!; var fn = Marshal.ReadIntPtr(o.Vtable, 37 * 4);
            var r = X86Native.Call(fn, p, new byte[0], out var d);
            ok = r == 0 && d == 0 && o.Slots[37].Hits == 1;
        }
        Console.WriteLine("selftest nospec: generic table for an unknown interface version" + (ok ? " ok" : " FAIL"));
        return ok ? 0 : 1;
    }

    private static int SelfTest(string[] a)
    {
        Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest-x86"));
        string? server = null; for (var i = 0; i < a.Length - 1; i++) if (a[i] == "--server") server = a[i + 1];
        var bad = 0; var run = new List<string>(); var skipped = new List<string>(); var all = new HashSet<string>();
        var only = Environment.GetEnvironmentVariable("X86CHECK_ONLY")?.Split(',');   // development filter: run only these suites (the run is then partial and says so)
        int Suite(string name, Func<int> body) { all.Add(name); if (only != null && !only.Contains(name)) return 0; run.Add(name); int r; try { r = body(); } catch (Exception ex) { Console.WriteLine("selftest " + name + ": EXCEPTION " + ex); r = 1; } if (r != 0) Console.WriteLine("selftest " + name + ": " + r + " problem(s)"); return r; }
        void Skip(string name, string why) { all.Add(name); skipped.Add(name + ":" + why); }

        // the interface objects: every spec, one object, a native stub in every slot
        var n = 0; var slots = 0; var problems = 0;
        all.Add("interfaces"); run.Add("interfaces");
        foreach (var name in SpecStore.Names())
        {
            var p = Factory.Get(name, false); n++;
            var o = Factory.ByPtr(p);
            if (o == null) { problems++; Console.WriteLine("no object for " + name); continue; }
            slots += o.Slots.Length;
            for (var i = 0; i < o.Slots.Length; i++)
                if (Marshal.ReadInt32(o.Vtable, i * Abi.SlotSize) == 0) { problems++; Console.WriteLine(name + " slot " + i + " null"); }
        }
        bad += problems;

        // Valve's DLL and the three real x86 DLLs first: the saved originals of the shim are the first bound IAT values it sees (later suites attach other modules)
        // the three real x86 DLLs (read-only inputs) and Valve's DLL as the caller: skipped, by name, when the files are not on this PC
        var skippedDlls = 0;
        all.Add("iat-real-dlls");
        if (ShimChecks.DllPath("battlerite") == null && ShimChecks.DllPath("horsefarm") == null && ShimChecks.DllPath("swnet") == null) Skip("iat-real-dlls", "no x86 steam_api.dll on this PC");
        else { run.Add("iat-real-dlls"); bad += ShimChecks.RealDlls(out skippedDlls); if (skippedDlls > 0) { run.Remove("iat-real-dlls"); skipped.Add("iat-real-dlls:" + skippedDlls + " of 3 DLLs missing"); } }
        all.Add("valve-caller"); 
        var valveDir = Path.Combine(Path.GetTempPath(), "skynet-x86-valve");
        var armed = ShimChecks.ArmValveCopy(valveDir, out var module);
        if (armed < 0) skipped.Add("valve-caller:swnet steam_api.dll not on this PC");
        else
        {
            run.Add("valve-caller"); bad += armed;
            if (armed == 0) bad += ValveCaller.Run(valveDir, module, server);
        }
        bad += Suite("abi-ledger", AbiChecks.Ledger);
        bad += Suite("abi-stack-balance", AbiChecks.Sweep);
        bad += Suite("abi-canaries", AbiChecks.Canaries);
        bad += Suite("abi-callthis", AbiChecks.CallThis);
        bad += Suite("nospec", NoSpec);
        bad += Suite("baseline-bound", BaselineBound);
        bad += Suite("bindmatrix", BindMatrix);
        bad += Suite("thread-table", MiscChecks.ThreadTable);
        bad += Suite("stall", () => { StallChecks.Verbose = false; return StallChecks.Run(); });
        bad += Suite("capture-uploader", CaptureUploaderChecks.Run);
        bad += Suite("gc-tap", SKYNET.Gc.Capture.GcTapSelfTest.Run);
        bad += Suite("entry-points", () =>
        {
            var eps = typeof(HookEntryPoint).Assembly.GetTypes().Where(t => typeof(EasyHook.IEntryPoint).IsAssignableFrom(t) && !t.IsAbstract).Select(t => t.Name).ToList();
            if (eps.Count != 1 || eps[0] != nameof(HookEntryPoint)) { Console.WriteLine("selftest entry points: expected exactly HookEntryPoint, found " + string.Join(",", eps)); return 1; }
            return 0;
        });
        bad += Suite("netthunk-x86", MiscChecks.NetThunk);
        bad += Suite("relay", NetRelayChecks.Run);
        bad += Suite("nettap", NetTapChecks.Run);
        bad += Suite("childhook", ChildChecks.Run);
        bad += Suite("launch-guards", MiscChecks.Safety);
        bad += Suite("module-list", MiscChecks.Modules);
        bad += Suite("attach-selftest", () => { var pr = ShimImports.SelfTestAttach(out var what); foreach (var x in pr) Console.WriteLine("selftest attach: " + x); Console.WriteLine("selftest attach: " + what + (pr.Count == 0 ? " ok" : " FAIL")); return pr.Count; });

        foreach (var kv in Skips) Skip(kv.Key, kv.Value);

        // classification: every suite of the x64 selftest is run or named as skipped here; nothing is silently missing
        foreach (var s in X64Suites) if (!all.Contains(s)) { bad++; Console.WriteLine("selftest x86: suite '" + s + "' of the x64 selftest is neither run nor skipped"); }
        Console.WriteLine("selftest x86: suites run=" + run.Count + " skipped=" + skipped.Count + " (" + string.Join(", ", skipped) + ")");
        var exp = AbiChecks.Repo(@"DeveloperTools\SkynetHookCheck.x86\baseline\suites_x86.txt");
        if (exp == null) { bad++; Console.WriteLine("selftest x86: baseline\\suites_x86.txt not found"); }
        else
        {
            var want = File.ReadAllLines(exp).Where(l => l.StartsWith("run=", StringComparison.Ordinal)).Select(l => int.Parse(l.Substring(4))).FirstOrDefault();
            if (run.Count < want) { bad++; Console.WriteLine("selftest x86: FAIL " + run.Count + " suites ran, the baseline expects at least " + want); }
        }
        Console.WriteLine("selftest: " + n + " interface objects, " + slots + " slots built, " + bad + " problems");
        return bad == 0 ? 0 : 1;
    }
}
