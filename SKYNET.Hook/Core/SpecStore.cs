using System.Reflection;
using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// The header-spec files (InterfaceLayoutCheck\header-spec\*.txt) the Factory builds interface objects from. They are embedded in
/// SKYNET.Hook.dll (resource "specs/&lt;name&gt;.txt"), so the hook needs no files beside it. An optional folder overrides them:
/// a file with the same name in <see cref="OverrideDir"/> replaces the embedded one and extra files add interfaces
/// (SKYNET_HOOK_SPECS env var, else a meta\ folder beside the exe; "" / missing folder = embedded only).
/// </summary>
internal static class SpecStore
{
    /// <summary>Override folder, set once at startup; empty or non-existent = embedded only.</summary>
    public static string OverrideDir = "";

    private const string Prefix = "specs/";
    private static readonly Assembly Asm = typeof(SpecStore).Assembly;

    private static string? Dir()
    {
        var env = Environment.GetEnvironmentVariable("SKYNET_HOOK_SPECS");
        var d = !string.IsNullOrWhiteSpace(env) ? env! : OverrideDir;
        return !string.IsNullOrWhiteSpace(d) && Directory.Exists(d) ? d : null;
    }

    /// <summary>Spec names (file names without .txt) available: embedded plus override folder.</summary>
    public static List<string> Names()
    {
        var set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Asm.GetManifestResourceNames())
            if (r.StartsWith(Prefix, StringComparison.Ordinal) && r.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            { var n = r.Substring(Prefix.Length, r.Length - Prefix.Length - 4); set[n] = n; }
        var dir = Dir();
        if (dir != null)
            foreach (var f in Directory.GetFiles(dir, "*.txt")) { var n = Path.GetFileNameWithoutExtension(f); set[n] = n; }
        return set.Values.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The spec rows of a version (case-insensitive name) or null when there is no spec; <paramref name="exactName"/> is the stored spelling.</summary>
    public static List<SpecRow>? Load(string version, out string exactName, out string source)
    {
        exactName = version; source = "";
        var dir = Dir();
        if (dir != null)
        {
            var file = Directory.GetFiles(dir, "*.txt").FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), version, StringComparison.OrdinalIgnoreCase));
            if (file != null) { exactName = Path.GetFileNameWithoutExtension(file); source = file; return Parse(File.ReadAllLines(file)); }
        }
        var res = Asm.GetManifestResourceNames().FirstOrDefault(r => r.StartsWith(Prefix, StringComparison.Ordinal) && r.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Substring(Prefix.Length, r.Length - Prefix.Length - 4), version, StringComparison.OrdinalIgnoreCase));
        if (res == null) return null;
        exactName = res.Substring(Prefix.Length, res.Length - Prefix.Length - 4); source = "embedded";
        using (var s = Asm.GetManifestResourceStream(res)!) using (var sr = new StreamReader(s))
        {
            var lines = new List<string>(); string? l;
            while ((l = sr.ReadLine()) != null) lines.Add(l);
            return Parse(lines);
        }
    }

    /// <summary>Same grammar as SKYNET.Iface.Spec.Load (idx|Name|paramCount|returnType|"type name, type name"), over lines instead of a path.</summary>
    internal static List<SpecRow> Parse(IEnumerable<string> lines)
    {
        var rows = new List<SpecRow>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var f = line.Split('|');
            if (f.Length < 4 || !int.TryParse(f[0], out var idx)) continue;
            var row = new SpecRow { Index = idx, Name = f[1], Ret = f[3].Trim() };
            var types = new List<string>(); var names = new List<string>();
            var ps = f.Length > 4 ? f[4].Trim() : "";
            if (ps.Length > 0)
                foreach (var p in ps.Split(','))
                {
                    var m = Regex.Match(p.Trim(), @"^(.*?)([A-Za-z_]\w*)$");
                    types.Add(m.Groups[1].Value.Trim()); names.Add(m.Groups[2].Value);
                }
            row.ParamTypes = types.ToArray(); row.ParamNames = names.ToArray();
            rows.Add(row);
        }
        return rows;
    }
}
