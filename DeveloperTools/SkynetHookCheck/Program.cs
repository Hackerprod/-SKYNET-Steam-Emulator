using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// SkynetHookCheck.exe
///   slots --baseline FILE --hits hits.tsv [--hits more.tsv ...]   every baseline slot must be hit again (in the union of the hits files:
///                                           a client run and a dedicated run), and still overridden when the baseline says OVERRIDE
///   selftest                                builds every spec'd interface object offline from the embedded specs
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
            case "selftest": return SelfTest();
        }
        Console.Error.WriteLine("SkynetHookCheck.exe slots|selftest ...");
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

    private static int SelfTest()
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
        Console.WriteLine("selftest: " + n + " interface objects, " + slots + " slots built, " + bad + " problems");
        return bad == 0 ? 0 : 1;
    }
}
