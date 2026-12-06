using System.Reflection;
using System.Text.RegularExpressions;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// The spec files (SKYNET.Hook\specs\*.txt) the Factory builds interface objects from. They are embedded in
/// SKYNET.Hook.dll (resource "specs/&lt;name&gt;.txt"), so the hook needs no files beside it.
/// </summary>
internal static class SpecStore
{
    private const string Prefix = "specs/";
    private static readonly Assembly Asm = typeof(SpecStore).Assembly;

    /// <summary>Spec names (file names without .txt), sorted.</summary>
    public static List<string> Names() =>
        Asm.GetManifestResourceNames()
            .Where(r => r.StartsWith(Prefix, StringComparison.Ordinal) && r.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Substring(Prefix.Length, r.Length - Prefix.Length - 4))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The spec rows of a version (case-insensitive name) or null when there is no spec; <paramref name="exactName"/> is the stored spelling.</summary>
    public static List<SpecRow>? Load(string version, out string exactName)
    {
        exactName = version;
        var res = Asm.GetManifestResourceNames().FirstOrDefault(r => r.StartsWith(Prefix, StringComparison.Ordinal) && r.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Substring(Prefix.Length, r.Length - Prefix.Length - 4), version, StringComparison.OrdinalIgnoreCase));
        if (res == null) return null;
        exactName = res.Substring(Prefix.Length, res.Length - Prefix.Length - 4);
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
            var types = new List<string>(); var names = new List<string>(); var raws = new List<string>();
            var ps = f.Length > 4 ? f[4].Trim() : "";
            if (ps.Length > 0)
                foreach (var p in ps.Split(','))
                {
                    var m = Regex.Match(p.Trim(), @"^(.*?)([A-Za-z_]\w*)$");
                    types.Add(m.Groups[1].Value.Trim()); names.Add(m.Groups[2].Value); raws.Add(p.Trim());
                }
            row.ParamTypes = types.ToArray(); row.ParamNames = names.ToArray(); row.ParamRaw = raws.ToArray();
            rows.Add(row);
        }
        return rows;
    }
}
