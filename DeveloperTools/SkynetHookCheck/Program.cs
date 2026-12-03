using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// SkynetHookCheck.exe
///   slots --baseline FILE --hits hits.tsv [--hits more.tsv ...]   every baseline slot must be hit again (in the union of the hits files:
///                                           a client run and a dedicated run), and still overridden when the baseline says OVERRIDE
///   selftest                                builds every spec'd interface object offline from the embedded specs; walks the import table of the
///                                           two real steam_api64.dll files when they are on this PC (expected: 14 patched imports each)
///                                           (also: the childhook and libwatch checks, the two system hooks of the hook assembly, against copies of system files)
///   stall                                   the hook's log writer, stall detector and RemoteStorage write lane against a stalled log device / save write (also part of selftest); relative thresholds;
///                                           a PASS measures the hook's own cost and mechanics, NOT that the game's freeze is fixed
///   bindmatrix --write FILE                 regenerates baselineindmatrix.tsv (spec.method -> delegate shape of every bound slot); selftest diffs against it
///   iat FILE                                prints the imports of a PE file (expanded by its section table, no LoadLibrary) the shim would patch
/// </summary>
internal static class Program
{
    private static List<string> Opts(string[] a, string n) { var r = new List<string>(); for (var i = 0; i < a.Length - 1; i++) if (string.Equals(a[i], n, StringComparison.OrdinalIgnoreCase)) r.Add(a[i + 1]); return r; }
    private static string? Opt(string[] a, string n) => Opts(a, n).FirstOrDefault();

    private static int Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.Length > 0 ? args[0] : "")
        {
            case "slots": return Slots(rest);
            case "selftest": return SelfTest(rest);
            case "iat": return Iat(rest);
            case "e2e": return ContentChecks.E2E(rest);
            case "netsockets": return NetSockets.Run();
            case "mms": return MatchmakingServers.Run();
            case "smallifaces": Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest")); return SmallIfaces.Run() == 0 ? 0 : 1;
            case "netfamilies": return NetFamilies.Run();
            case "stall": Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest")); StallChecks.Verbose = true; return StallChecks.Run();
            case "bindmatrix": return rest.Length == 2 && rest[0] == "--write" ? Plumbing.Write(rest[1]) : 2;
        }
        Console.Error.WriteLine("SkynetHookCheck.exe slots|selftest|stall|netsockets|mms|smallifaces|bindmatrix --write FILE|iat ...");
        return 2;
    }

    // ---- slots: regression gate. Baseline lines: "<interface>.<method>\tOVERRIDE|DEFAULT" (GS interfaces keep the "GS " prefix, as in hits.tsv). ----
    private static int Slots(string[] a)
    {
        var bf = Opt(a, "--baseline"); var hfs = Opts(a, "--hits");
        if (bf == null || hfs.Count == 0) { Console.Error.WriteLine("slots --baseline <baseline.txt> --hits <steam_api[.suffix].hits.tsv> [--hits <another>]"); return 2; }
        var baseline = new Dictionary<string, bool>(StringComparer.Ordinal);       // key -> must be overridden
        foreach (var raw in File.ReadAllLines(bf))
        {
            var l = raw.TrimEnd('\r', '\n'); if (l.Trim().Length == 0 || l[0] == '#') continue;
            var f = l.Split('\t');
            baseline[f[0].Trim()] = f.Length > 1 && string.Equals(f[1].Trim(), "OVERRIDE", StringComparison.OrdinalIgnoreCase);   // a name-only line = no override requirement
        }
        var hits = new Dictionary<string, bool>(StringComparer.Ordinal);           // key -> overridden now
        foreach (var hf in hfs)
        {
            var lines = File.ReadAllLines(hf);
            for (var i = 1; i < lines.Length; i++)                                  // columns: interface, method, hits, override, first_caller
            {
                var f = lines[i].Split('\t'); if (f.Length < 4) continue;
                var k = f[0] + "." + f[1];
                hits[k] = (hits.TryGetValue(k, out var prev) && prev) || string.Equals(f[3], "yes", StringComparison.OrdinalIgnoreCase);
            }
        }
        var missing = baseline.Keys.Where(k => !hits.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var lost = baseline.Where(kv => kv.Value && hits.TryGetValue(kv.Key, out var o) && !o).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var extra = hits.Keys.Where(k => !baseline.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        foreach (var k in missing) Console.WriteLine("MISSING " + k + " (baseline " + (baseline[k] ? "OVERRIDE" : "DEFAULT") + ", not hit)");
        foreach (var k in lost) Console.WriteLine("LOST-OVERRIDE " + k + " (baseline OVERRIDE, now DEFAULT)");
        foreach (var k in extra) Console.WriteLine("extra " + k + " (" + (hits[k] ? "OVERRIDE" : "DEFAULT") + ")");
        var ok = missing.Count == 0 && lost.Count == 0;
        Console.WriteLine("slots: baseline " + baseline.Count + " (" + baseline.Count(kv => kv.Value) + " override), hits " + hits.Count + ", missing " + missing.Count + ", lost-override " + lost.Count + ", extra " + extra.Count + " => " + (ok ? "PASS" : "FAIL"));
        return ok ? 0 : 1;
    }

    /// <summary>Expands a PE file into a heap image laid out at the section RVAs (what the loader would map), so the walker reads a file without loading it.</summary>
    private static unsafe IntPtr Expand(string path)
    {
        var f = File.ReadAllBytes(path);
        fixed (byte* fp = f)
        {
            var pe = fp + *(int*)(fp + 0x3C);
            var nsec = *(ushort*)(pe + 6); var optSize = *(ushort*)(pe + 20);
            var opt = pe + 24;
            var sizeOfImage = *(uint*)(opt + 56); var sizeOfHeaders = *(uint*)(opt + 60);
            var img = System.Runtime.InteropServices.Marshal.AllocHGlobal((int)sizeOfImage);
            for (var z = 0; z < (int)sizeOfImage; z++) ((byte*)img)[z] = 0;
            Buffer.MemoryCopy(fp, (void*)img, sizeOfImage, Math.Min(sizeOfHeaders, (uint)f.Length));
            var sec = opt + optSize;
            for (var i = 0; i < nsec; i++)
            {
                var s = sec + i * 40;
                uint vsz = *(uint*)(s + 8), va = *(uint*)(s + 12), rsz = *(uint*)(s + 16), raw = *(uint*)(s + 20);
                var n = Math.Min(rsz, vsz == 0 ? rsz : vsz);
                if (raw + n > f.Length) n = (uint)Math.Max(0, f.Length - (long)raw);
                if (va + n <= sizeOfImage) Buffer.MemoryCopy(fp + raw, (byte*)img + va, n, n);
            }
            return img;
        }
    }

    private static int Iat(string[] a)
    {
        if (a.Length < 1) { Console.Error.WriteLine("iat <file.dll>"); return 2; }
        var img = Expand(a[0]);
        var warn = new List<string>();
        var list = ShimImports.Parse(img, out var err, warn);
        if (list == null) { Console.WriteLine("iat: " + err); return 1; }
        foreach (var l in ShimImports.Describe(list, warn)) Console.WriteLine(l);
        Console.WriteLine("iat: " + list.Count + " imports, " + ShimImports.PatchedCount(list) + " patched, " + warn.Count + " warnings");
        return 0;
    }

    private static readonly string[] CommonPatched = { "LoadLibraryExW", "LoadLibraryExA", "GetModuleHandleA", "GetModuleHandleW", "GetModuleHandleExW", "GetProcAddress", "FreeLibrary", "GetModuleFileNameW", "GetFileAttributesW", "RegOpenKeyExW", "RegQueryValueExW", "RegCloseKey", "ShellExecuteW" };

    /// <summary>Walks one real steam_api64.dll: exactly the expected 14 patched imports, the three unpatched ones present, no warnings. Missing file = skipped.</summary>
    private static int CheckDll(string label, string path, string[] extra)
    {
        if (path.Length == 0 || !File.Exists(path)) { Console.WriteLine("selftest iat " + label + ": skipped (no steam_api64.dll found on this PC)"); return 0; }
        var bad = 0;
        var warn = new List<string>();
        var list = ShimImports.Parse(Expand(path), out var err, warn);
        if (list == null) { Console.WriteLine("selftest iat " + label + ": " + err); return 1; }
        var got = list.Where(e => e.Fn != ShimFn.None).Select(e => e.Name).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var want = CommonPatched.Concat(extra).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!got.SequenceEqual(want)) { bad++; Console.WriteLine("selftest iat " + label + ": patched set differs: got [" + string.Join(",", got) + "] want [" + string.Join(",", want) + "]"); }
        foreach (var n in new[] { "OpenProcess", "GetExitCodeProcess", "CloseHandle" })
            if (!list.Any(e => e.Name == n && e.Fn == ShimFn.None)) { bad++; Console.WriteLine("selftest iat " + label + ": " + n + " import missing"); }
        if (warn.Count != 0) { bad++; foreach (var w in warn) Console.WriteLine("selftest iat " + label + ": " + w); }
        Console.WriteLine("selftest iat " + label + ": " + got.Count + " patched imports, " + warn.Count + " warnings" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }

    /// <summary>The file given by --name or the env var; else the relative path under every fixed drive's SteamLibrary / Steam / Program Files (x86)\Steam folder; "" (skipped) when none exists.</summary>
    private static string DllArg(string[] a, string opt, string env, string rel)
    {
        var v = Opt(a, opt) ?? Environment.GetEnvironmentVariable(env);
        if (!string.IsNullOrEmpty(v)) return v;
        foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed && x.IsReady))
            foreach (var root in new[] { "SteamLibrary", "Steam", @"Program Files (x86)\Steam" })
            {
                var p = Path.Combine(d.RootDirectory.FullName, root, rel);
                if (File.Exists(p)) return p;
            }
        return "";
    }

    /// <summary>Struct-return and float-argument layouts of the Spacewar slice: the zeroed input structs (2 and 13 bytes, nothing around them touched) and UpdateAvgRateStat's float+double arguments through the real vtable slot.</summary>
    private static int StructChecks()
    {
        var bad = 0;
        var p = System.Runtime.InteropServices.Marshal.AllocHGlobal(32);
        foreach (var size in new[] { 2, 13 })
        {
            for (var i = 0; i < 32; i++) System.Runtime.InteropServices.Marshal.WriteByte(p, i, 0xFF);
            var ret = N.Zeroed((long)p, size);
            var ok = ret == (long)p;
            for (var i = 0; i < 32; i++) ok &= System.Runtime.InteropServices.Marshal.ReadByte(p, i) == (i < size ? 0 : 0xFF);
            if (!ok) { bad++; Console.WriteLine("selftest struct: zeroed " + size + " bytes wrong"); }
        }
        if (N.Zeroed(0, 2) != 0) { bad++; Console.WriteLine("selftest struct: zeroed(null) must answer 0"); }
        System.Runtime.InteropServices.Marshal.FreeHGlobal(p);

        var us = Factory.ByPtr(Factory.Get("STEAMUSERSTATS_INTERFACE_VERSION013", false));
        if (us == null) { bad++; Console.WriteLine("selftest struct: no STEAMUSERSTATS_INTERFACE_VERSION013"); }
        else
        {
            var avg = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<DFD>(System.Runtime.InteropServices.Marshal.ReadIntPtr(us.Vtable, 4 * 8));
            var get = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<SKYNET.Iface.D4>(System.Runtime.InteropServices.Marshal.ReadIntPtr(us.Vtable, 0 * 8));
            var name = System.Runtime.InteropServices.Marshal.StringToHGlobalAnsi("SelftestAvg");
            var outp = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            bool r1 = avg((long)us.Ptr, (long)name, 10f, 4.0) != 0, r2 = avg((long)us.Ptr, (long)name, 5f, 1.0) != 0, r3 = avg((long)us.Ptr, (long)name, 1f, 0.0) != 0;
            var got = get((long)us.Ptr, (long)name, (long)outp, 0) != 0;
            var v = BitConverter.ToSingle(BitConverter.GetBytes(System.Runtime.InteropServices.Marshal.ReadInt32(outp)), 0);
            if (!(r1 && r2 && !r3 && got && Math.Abs(v - 3.0f) < 1e-5)) { bad++; Console.WriteLine("selftest struct: UpdateAvgRateStat gave " + v + " (want 3, 15 over 5 s; zero length refused)"); }
        }
        Console.WriteLine("selftest struct layouts: " + (bad == 0 ? "ok" : "FAIL"));
        return bad;
    }

    /// <summary>Offline half of the slots gate: every baseline slot recorded as OVERRIDE (baseline\*.txt next to the sources, found by walking up from the exe) is still bound to an override in the objects the Factory builds.</summary>
    private static int BaselineBound()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "baseline"))) { var up = Path.Combine(dir, "DeveloperTools", "SkynetHookCheck", "baseline"); if (Directory.Exists(up)) { dir = Path.GetDirectoryName(up); break; } dir = Path.GetDirectoryName(dir); }
        if (dir == null) { Console.WriteLine("selftest baseline: skipped (no baseline folder found)"); return 0; }
        var bad = 0; var n = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(dir, "baseline"), "*.txt"))
            foreach (var raw in File.ReadAllLines(file))
            {
                var l = raw.TrimEnd((char)13, (char)10); if (l.Trim().Length == 0 || l[0] == '#') continue;
                var f = l.Split((char)9); if (f.Length < 2 || !string.Equals(f[1].Trim(), "OVERRIDE", StringComparison.OrdinalIgnoreCase)) continue;
                var key = f[0].Trim(); var gs = key.StartsWith("GS ", StringComparison.Ordinal); if (gs) key = key.Substring(3);
                var dot = key.IndexOf('.'); var o = Factory.ByPtr(Factory.Get(key.Substring(0, dot), gs)); n++;
                var slot = o?.Slots.FirstOrDefault(x => x != null && x.Row.Name == key.Substring(dot + 1));
                if (slot == null || slot.Impl == null) { bad++; Console.WriteLine("selftest baseline: " + Path.GetFileName(file) + " " + f[0] + " is no longer an override"); }
            }
        Console.WriteLine("selftest baseline: " + n + " OVERRIDE slots still bound" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }

    /// <summary>A version with no spec file gets a generic table of default slots (not NULL): calling a slot returns 0 and is counted.</summary>
    private static int NoSpecCheck()
    {
        var before = ShimStats.IfaceNoSpec;
        var p = Factory.Get("SteamSelfTestNoSpec001", false);
        var ok = p != IntPtr.Zero && ShimStats.IfaceNoSpec == before + 1 && Factory.Get("SteamSelfTestNoSpec001", false) == p && ShimStats.IfaceNoSpec == before + 1;
        if (ok)
        {
            var vt = System.Runtime.InteropServices.Marshal.ReadIntPtr(p);
            var f = (SKYNET.Iface.D4)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(System.Runtime.InteropServices.Marshal.ReadIntPtr(vt, 37 * 8), typeof(SKYNET.Iface.D4));
            ok = f((long)p, 1, 2, 3) == 0 && Factory.ByPtr(p)!.Slots[37].Hits == 1;
        }
        Console.WriteLine("selftest nospec: generic table for an unknown interface version" + (ok ? " ok" : " FAIL"));
        return ok ? 0 : 1;
    }

    private static int SelfTest(string[] a)
    {
        Log.Open(Path.Combine(Path.GetTempPath(), "skynet-hook-selftest"));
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
        // the real DLLs are optional: --dota2 FILE / --farm FILE (or env SKYNET_CHECK_DOTA2_API / SKYNET_CHECK_FARM_API), else the Steam library folders of the PC; absent = skipped
        bad += CheckDll("dota2", DllArg(a, "--dota2", "SKYNET_CHECK_DOTA2_API", @"steamapps\common\dota 2 beta\game\bin\win64\steam_api64.dll"), new[] { "GetFileAttributesExW" });
        bad += CheckDll("farm", DllArg(a, "--farm", "SKYNET_CHECK_FARM_API", @"steamapps\common\FarmTogether\steam_api64.dll"), new[] { "GetModuleFileNameA" });
        bad += NoSpecCheck();
        bad += StructChecks();
        bad += NetSockets.Run();
        bad += MatchmakingServers.Run();
        bad += SmallIfaces.Run();
        bad += ContentChecks.Run();
        bad += NetFamilies.Run();
        bad += ChildChecks.Run();
        bad += NetRelayChecks.Run();
        bad += NetTapChecks.Run();
        bad += CaptureRoleChecks.Run();
        bad += CaptureUploaderChecks.Run();
        bad += GcBridgeChecks.Run();
        bad += StallChecks.Run();
        bad += BaselineBound();
        bad += Plumbing.BindMatrix();
        bad += Plumbing.FloatShapes();
        bad += SKYNET.Gc.Capture.GcTapSelfTest.Run();
        var entryPoints = typeof(HookEntryPoint).Assembly.GetTypes().Where(t => typeof(EasyHook.IEntryPoint).IsAssignableFrom(t) && !t.IsAbstract).Select(t => t.Name).ToList();
        if (entryPoints.Count != 1 || entryPoints[0] != nameof(HookEntryPoint)) { bad++; Console.WriteLine("selftest entry points: expected exactly HookEntryPoint, found " + string.Join(",", entryPoints)); }
        var pr = ShimImports.SelfTestAttach(out var what);
        foreach (var x in pr) Console.WriteLine("selftest attach: " + x);
        Console.WriteLine("selftest attach: " + what + (pr.Count == 0 ? " ok" : " FAIL"));
        bad += pr.Count;
        Console.WriteLine("selftest: " + n + " interface objects, " + slots + " slots built, " + bad + " problems");
        return bad == 0 ? 0 : 1;
    }
}
