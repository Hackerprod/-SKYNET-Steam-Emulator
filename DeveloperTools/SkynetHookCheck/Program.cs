using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using EasyHook;
using SKYNET.Iface;

using SKYNET.Hook;

namespace SKYNET.Hook.Check;

/// <summary>
/// SkynetHookCheck.exe
///   compare --mine friends_calls.jsonl --emu steam_api.log     equivalence of the ISteamFriends answers vs an emulator log
///   slots --baseline FILE --hits hits.tsv                       every baseline slot must be hit again, and still overridden when the baseline says OVERRIDE
///   selftest                                                    builds every spec'd interface object offline (embedded specs; meta\ beside the exe or SKYNET_HOOK_SPECS override them)
/// </summary>
internal static class Program
{
    private static string? Opt(string[] a, string n) { for (var i = 0; i < a.Length - 1; i++) if (string.Equals(a[i], n, StringComparison.OrdinalIgnoreCase)) return a[i + 1]; return null; }

    private static int Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.Length > 0 ? args[0] : "")
        {
            case "compare": return Compare(rest);
            case "slots": return Slots(rest);
            case "selftest": return SelfTest();
        }
        Console.Error.WriteLine("SkynetHookCheck.exe compare|slots|selftest ...");
        return 2;
    }

    /// <summary>Optional override folder: meta\ beside the exe when it exists; the specs are embedded in SKYNET.Hook.dll.</summary>
    private static string SpecDir { get { var d = Path.Combine(AppContext.BaseDirectory, "meta"); return Directory.Exists(d) ? d : ""; } }

    // ---- slots: regression gate. Baseline lines: "<interface>.<method>\tOVERRIDE|DEFAULT" (GS interfaces keep the "GS " prefix, as in hits.tsv). ----
    private static int Slots(string[] a)
    {
        var bf = Opt(a, "--baseline"); var hf = Opt(a, "--hits");
        if (bf == null || hf == null) { Console.Error.WriteLine("slots --baseline <baseline.txt> --hits <steam_api[.suffix].hits.tsv>"); return 2; }
        var baseline = new Dictionary<string, bool>(StringComparer.Ordinal);       // key -> must be overridden
        foreach (var raw in File.ReadAllLines(bf))
        {
            var l = raw.TrimEnd('\r', '\n'); if (l.Trim().Length == 0 || l[0] == '#') continue;
            var f = l.Split('\t');
            baseline[f[0].Trim()] = f.Length > 1 && string.Equals(f[1].Trim(), "OVERRIDE", StringComparison.OrdinalIgnoreCase);   // name-only legacy line = no override requirement
        }
        var hits = new Dictionary<string, bool>(StringComparer.Ordinal);           // key -> overridden now
        var lines = File.ReadAllLines(hf);
        for (var i = 1; i < lines.Length; i++)                                      // columns: interface, method, hits, override, first_caller
        {
            var f = lines[i].Split('\t'); if (f.Length < 4) continue;
            var k = f[0] + "." + f[1];
            hits[k] = (hits.TryGetValue(k, out var prev) && prev) || string.Equals(f[3], "yes", StringComparison.OrdinalIgnoreCase);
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
