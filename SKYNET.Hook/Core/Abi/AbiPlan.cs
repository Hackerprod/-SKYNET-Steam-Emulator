using System.Reflection;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>How the callee reads one stack parameter of an interface method on x86 (every parameter takes a whole number of 4-byte slots).</summary>
internal enum PK : byte { S32, U32, Ptr, Bool, S8, U8, S16, U16, B64, Float, Double, ByValStruct, Unknown }

/// <summary>Where the result goes: EAX, EDX:EAX, x87 ST0 (float / double), a hidden pointer returned in EAX, a scalar-deleting destructor (EAX = this).</summary>
internal enum RK : byte { Void, Eax, EdxEax, St0Float, St0Double, Hidden, Dtor }

internal struct AbiParam { public PK Kind; public int Off; public int Size; }

/// <summary>The x86 call shape of one vtable slot, derived once from its spec row and the type table (SKYNET.Hook\abi\abi_types.txt).</summary>
internal sealed class AbiPlan
{
    public int N;                       // bytes the callee pops (ret N); `this` is ECX and not counted
    public RK Ret;
    public bool BoolRet;                // EAX is normalised to 0/1
    public bool Hidden;                 // a hidden return pointer is the first stack argument
    public int HiddenSize;              // bytes of the returned object (0 when unknown)
    public AbiParam[] P = new AbiParam[0];
    public bool Unknown;                // some type has no known width / the row has no real signature: N is a guess
    public string Why = "";
    public List<int> FloatOffs = new List<int>(), DoubleOffs = new List<int>();
}

/// <summary>One line of abi_types.txt: typeName|class|size32|size64|pod|source.</summary>
internal sealed class AbiType { public string Name = "", Class = ""; public int Size32, Size64; public bool Pod; public string Source = ""; }

internal static class AbiTable
{
    /// <summary>The embedded table (resource "abi/abi_types.txt"); null in an assembly that does not embed it (the x64 hook).</summary>
    public static Dictionary<string, AbiType>? Default
    {
        get
        {
            if (_def == null)
                lock (typeof(AbiTable))
                    if (_def == null)
                    {
                        var lines = ReadResource("abi/abi_types.txt");
                        if (lines != null) _def = Parse(lines);
                    }
            return _def;
        }
    }
    private static Dictionary<string, AbiType>? _def;

    /// <summary>Slots a flat-API wrapper of Valve's own x86 steam_api.dll confirmed (resource "abi/abi_verified.txt", lines "spec|idx,idx,..."); empty when absent.</summary>
    public static HashSet<string> Verified
    {
        get
        {
            if (_ver == null)
                lock (typeof(AbiTable))
                    if (_ver == null)
                    {
                        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var lines = ReadResource("abi/abi_verified.txt");
                        if (lines != null) set = ParseVerified(lines);
                        _ver = set;
                    }
            return _ver;
        }
    }
    private static HashSet<string>? _ver;

    private static List<string>? ReadResource(string name)
    {
        var asm = typeof(AbiTable).Assembly;
        using (var s = asm.GetManifestResourceStream(name))
        {
            if (s == null) return null;
            using (var sr = new StreamReader(s))
            {
                var l = new List<string>(); string? line;
                while ((line = sr.ReadLine()) != null) l.Add(line);
                return l;
            }
        }
    }

    public static Dictionary<string, AbiType> Parse(IEnumerable<string> lines)
    {
        var t = new Dictionary<string, AbiType>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var l = raw.TrimEnd('\r', '\n');
            if (l.Length == 0 || l[0] == '#') continue;
            var f = l.Split('|');
            if (f.Length < 6) continue;
            t[f[0]] = new AbiType { Name = f[0], Class = f[1], Size32 = int.Parse(f[2]), Size64 = int.Parse(f[3]), Pod = f[4] == "1", Source = f[5] };
        }
        return t;
    }

    public static HashSet<string> ParseVerified(IEnumerable<string> lines)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] == '#') continue;
            var f = l.Split('|');
            if (f.Length < 2) continue;
            foreach (var i in f[1].Split(',')) if (i.Length > 0) set.Add(f[0] + ":" + i);
        }
        return set;
    }

    public static bool IsVerified(string spec, int idx) => Verified.Contains(spec + ":" + idx);

    // ------------------------------------------------------------------ derivation (the rules of the plan, section 2.2; the python twin is derive_n.py)

    private static string NormType(string t)
    {
        var n = t.Replace(" ", "");
        return n.StartsWith("const", StringComparison.Ordinal) ? n.Substring(5) : n;
    }

    private static int R4(int n) => (n + 3) / 4 * 4;

    /// <summary>One parameter text ("type name", "type", "const char *name") to (type name, isPointer).</summary>
    private static (string Type, bool Ptr) ParseParam(string raw, Dictionary<string, AbiType> types)
    {
        var t = raw.Trim();
        var n = NormType(t);
        if (types.ContainsKey(n)) return (n, false);
        if (t.EndsWith("]", StringComparison.Ordinal) || t.IndexOf('*') >= 0 || t.IndexOf('&') >= 0) return ("*", true);
        var toks = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        return toks.Length >= 2 ? (NormType(string.Join(" ", toks.Take(toks.Length - 1))), false) : (n, false);
    }

    private static PK KindOf(AbiType t)
    {
        switch (t.Class)
        {
            case "u32": return PK.U32;
            case "i32": case "enum": return PK.S32;
            case "bool": return PK.Bool;
            case "i8": return PK.S8;
            case "u8": return PK.U8;
            case "i16": return PK.S16;
            case "u16": return PK.U16;
            case "u64": case "i64": case "class": return PK.B64;
            case "ptr": case "fnptr": return PK.Ptr;
            case "float": return PK.Float;
            case "double": return PK.Double;
            case "struct": return PK.ByValStruct;
            default: return PK.Unknown;
        }
    }

    /// <summary>The x86 plan of one spec row. Pure function of the row and the type table.</summary>
    public static AbiPlan Derive(SpecRow row, Dictionary<string, AbiType> types)
    {
        var p = new AbiPlan();
        var name = row.Name; var rt = row.Ret.Trim();
        if (name.StartsWith("~", StringComparison.Ordinal)) { p.N = 4; p.Ret = RK.Dtor; p.Why = "destructor (scalar deleting, flag argument)"; return p; }
        if (name.StartsWith("unknown_ret", StringComparison.Ordinal) || NormType(rt) == "unknown_ret") { p.N = 0; p.Ret = RK.Eax; p.Unknown = true; p.Why = "unknown_ret row: no real signature"; return p; }

        var rn = NormType(rt);
        if (rn.Length == 0 || rn == "void") p.Ret = RK.Void;
        else if (rn.EndsWith("*", StringComparison.Ordinal) || rn.EndsWith("&", StringComparison.Ordinal)) p.Ret = RK.Eax;
        else if (!types.TryGetValue(rn, out var rt2)) { p.Ret = RK.Eax; p.Unknown = true; p.Why = "return type " + rn + " not in the table"; }
        else if (rn == "float") p.Ret = RK.St0Float;
        else if (rn == "double") p.Ret = RK.St0Double;
        else if (rt2.Class == "class") { p.Ret = RK.Hidden; p.Hidden = true; p.HiddenSize = rt2.Size32; }
        else if (rt2.Class == "struct")
        {
            if (!rt2.Pod || rt2.Size32 > 8 || (rt2.Size32 != 1 && rt2.Size32 != 2 && rt2.Size32 != 4 && rt2.Size32 != 8)) { p.Ret = RK.Hidden; p.Hidden = true; p.HiddenSize = rt2.Size32; }
            else p.Ret = rt2.Size32 == 8 ? RK.EdxEax : RK.Eax;
        }
        else if (rt2.Class == "ABI-UNKNOWN") { p.Ret = RK.Hidden; p.Hidden = true; p.Unknown = true; p.Why = "return type " + rn + " has no confirmed layout (assumed hidden)"; }
        else if (rt2.Class == "u64" || rt2.Class == "i64") p.Ret = RK.EdxEax;
        else { p.Ret = RK.Eax; p.BoolRet = rt2.Class == "bool"; }

        var n = p.Hidden ? 4 : 0;
        var ps = new AbiParam[row.ParamTypes.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            var raw = i < row.ParamRaw.Length ? row.ParamRaw[i] : (row.ParamTypes[i] + " " + row.ParamNames[i]).Trim();
            var (tn, ptr) = ParseParam(raw, types);
            int w; PK k; var size = 4;
            if (ptr) { w = 4; k = PK.Ptr; }
            else if (!types.TryGetValue(tn, out var t) || t.Class == "ABI-UNKNOWN") { w = 4; k = PK.Unknown; p.Unknown = true; p.Why += (p.Why.Length > 0 ? "; " : "") + "parameter type " + tn + " has no known width"; }
            else { w = R4(t.Size32); k = KindOf(t); size = t.Size32; }
            if (k == PK.Float) p.FloatOffs.Add(n);
            if (k == PK.Double) p.DoubleOffs.Add(n);
            ps[i] = new AbiParam { Kind = k, Off = n, Size = size };
            n += w;
        }
        p.P = ps; p.N = n;
        return p;
    }
}
