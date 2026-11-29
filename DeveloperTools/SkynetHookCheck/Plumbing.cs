using System.Runtime.InteropServices;
using SKYNET.Hook;
using SKYNET.Iface;

namespace SKYNET.Hook.Check;

/// <summary>
/// Offline checks of the binding plumbing:
///  - bind matrix: for every spec'd interface (client and game-server object) which methods are bound to an override and with which delegate shape, diffed with
///    baseline\bindmatrix.tsv (a method that is not listed is a default slot). `bindmatrix --write FILE` regenerates it after an intended change.
///  - float shapes: the delegates the Factory picks for float arguments / returns, called through real function pointers by callers declared with the C signature.
/// </summary>
internal static class Plumbing
{
    public static List<string> Matrix()
    {
        var lines = new List<string>();
        foreach (var name in SpecStore.Names().OrderBy(x => x, StringComparer.Ordinal))
            foreach (var gs in new[] { false, true })
            {
                var o = Factory.ByPtr(Factory.Get(name, gs));
                if (o == null) continue;
                foreach (var s in o.Slots.Where(x => x != null && x.Impl != null))
                    lines.Add((gs ? "GS " : "") + name + "." + s.Row.Name + "\t" + s.Del.GetType().Name);
            }
        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    public static int Write(string path)
    {
        File.WriteAllLines(path, Matrix());
        Console.WriteLine("bindmatrix: wrote " + path);
        return 0;
    }

    public static int BindMatrix()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "baseline", "bindmatrix.tsv"))) { var up = Path.Combine(dir, "DeveloperTools", "SkynetHookCheck"); if (File.Exists(Path.Combine(up, "baseline", "bindmatrix.tsv"))) { dir = up; break; } dir = Path.GetDirectoryName(dir); }
        if (dir == null) { Console.WriteLine("selftest bindmatrix: skipped (no baseline\\bindmatrix.tsv found)"); return 0; }
        var want = File.ReadAllLines(Path.Combine(dir, "baseline", "bindmatrix.tsv")).Where(l => l.Trim().Length != 0).ToList();
        var got = Matrix();
        var bad = 0;
        foreach (var l in got.Except(want, StringComparer.Ordinal)) { bad++; Console.WriteLine("selftest bindmatrix: new or changed " + l.Replace("\t", " -> ")); }
        foreach (var l in want.Except(got, StringComparer.Ordinal)) { bad++; Console.WriteLine("selftest bindmatrix: lost or changed " + l.Replace("\t", " -> ")); }
        Console.WriteLine("selftest bindmatrix: " + got.Count + " bound slots" + (bad == 0 ? " ok" : " FAIL (rerun with: bindmatrix --write baseline\\bindmatrix.tsv after an intended change)"));
        return bad;
    }

    // Callers: a real unmanaged call (calli) of a function pointer with the C signature written out, the float in the XMM register of its position.
    // (GetDelegateForFunctionPointer hands back the original managed delegate for a pointer that came from one, so it would test nothing.)
    private delegate long CF1(IntPtr fn, long a, float f, int c, int d);               // (this, float, int, int)
    private delegate long CF2(IntPtr fn, long a, long b, float f);                      // (this, name, float)
    internal delegate long CF3(IntPtr fn, long a, long b, long c, float f);              // (this, steamid, name, float)
    internal delegate long CF3D(IntPtr fn, long a, long b, long c, float f, double d);   // (this, steamid, name, float, double on the stack)
    private delegate long CF2x(IntPtr fn, long a, long b, float f, long x, long y);     // (this, handle, float, x, y)
    private delegate float CRet(IntPtr fn, long a, long b);                             // float return

    internal static T Calli<T>(Type ret, params Type[] args) where T : class
    {
        var all = new[] { typeof(IntPtr) }.Concat(args).ToArray();
        var dm = new System.Reflection.Emit.DynamicMethod("calli", ret, all, typeof(Plumbing).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 1; i < all.Length; i++) il.Emit(System.Reflection.Emit.OpCodes.Ldarg, (short)i);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);   // the function pointer goes last
        il.EmitCalli(System.Reflection.Emit.OpCodes.Calli, CallingConvention.Winapi, ret, args);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (T)(object)dm.CreateDelegate(typeof(T));
    }

    private static IntPtr Pointer(string ret, string[] types, Func<long[], long> impl)
    {
        var row = new SpecRow { Name = "t", Ret = ret, ParamTypes = types, ParamNames = types.Select((x, i) => "p" + i).ToArray() };
        var s = new ObjSlot { Row = row, Plan = new Plan { Iface = "t", Row = row }, Name = "t.t", Impl = (o, r) => impl(r) };
        s.Owner = new IfaceObj();
        s.Del = Factory.Shape(s)!;
        Keep.Add(s);
        return Marshal.GetFunctionPointerForDelegate(s.Del);
    }

    private static readonly List<object> Keep = new List<object>();
    private static float F(long bits) => BitConverter.ToSingle(BitConverter.GetBytes((int)bits), 0);
    private static long Bits(float f) => BitConverter.ToInt32(BitConverter.GetBytes(f), 0);

    public static int FloatShapes()
    {
        var bad = 0;
        void Check(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("selftest floats: " + what); } }

        long[] got = null!;
        var f1 = Calli<CF1>(typeof(long), typeof(long), typeof(float), typeof(int), typeof(int));
        Check(f1(Pointer("void", new[] { "float", "int" }, r => { got = r; return 7; }), 11, 2.5f, 3, 4) == 7 && got[0] == 11 && F(got[1]) == 2.5f && got[2] == 3, "float at parameter 0");

        var f2 = Calli<CF2>(typeof(long), typeof(long), typeof(long), typeof(float));
        Check(f2(Pointer("bool", new[] { "const char *", "float" }, r => { got = r; return 1; }), 5, 6, -1.25f) == 1 && got[1] == 6 && F(got[2]) == -1.25f, "float at parameter 1");

        var f2x = Calli<CF2x>(typeof(long), typeof(long), typeof(long), typeof(float), typeof(long), typeof(long));
        Check(f2x(Pointer("void", new[] { "int", "float", "int", "int" }, r => { got = r; return 1; }), 5, 6, 0.75f, 8, 9) == 1 && got[1] == 6 && F(got[2]) == 0.75f && got[3] == 8 && got[4] == 9, "float at parameter 1 of 4 (the extra arguments arrive)");

        var f3 = Calli<CF3>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(float));
        Check(f3(Pointer("bool", new[] { "CSteamID", "const char *", "float" }, r => { got = r; return 1; }), 5, 0x1234, 0x5678, 9.5f) == 1 && got[1] == 0x1234 && got[2] == 0x5678 && F(got[3]) == 9.5f, "float at parameter 2 (server-side stat)");

        var f3d = Calli<CF3D>(typeof(long), typeof(long), typeof(long), typeof(long), typeof(float), typeof(double));
        Check(f3d(Pointer("bool", new[] { "CSteamID", "const char *", "float", "double" }, r => { got = r; return 1; }), 5, 0x1234, 0x5678, 10f, 4.0) == 1 && F(got[3]) == 10f && BitConverter.Int64BitsToDouble(got[4]) == 4.0, "float + double (avg rate with id)");

        var fr = Calli<CRet>(typeof(float), typeof(long), typeof(long));
        foreach (var v in new[] { 0.5f, 2.0f, -3.25f })
        {
            var ret = fr(Pointer("float", new string[0], r => Bits(v)), 1, 2);
            Check(ret == v, "float return " + v + " came back as " + ret);
        }
        Check(fr(Pointer("float", new[] { "SteamNetworkPingLocation_t &" }, r => { got = r; return Bits(2.0f); }), 1, 0x77) == 2.0f && got[1] == 0x77, "float return with an argument");

        Console.WriteLine("selftest floats: float arguments and returns through function pointers" + (bad == 0 ? " ok" : " FAIL"));
        return bad;
    }
}
