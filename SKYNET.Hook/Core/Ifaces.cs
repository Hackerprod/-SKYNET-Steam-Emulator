using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

internal sealed class ObjSlot
{
    public IfaceObj Owner = null!;
    public SpecRow Row = null!;
    public Plan Plan = null!;
    public string Name = "";
    public long Hits;
    public string? Caller;
    public byte Traced;   // UgcTrace: 0 = not decided yet (decided at the first call while the trace is on), 1 = followed, 2 = not
    public Func<IfaceObj, long[], long>? Impl;
    public Delegate Del = null!;
    // x86 only (the native stub of the slot and its call shape; see Core/Abi)
    public AbiPlan? Abi;
    public IntPtr Stub;
    public int AbiId;
    public bool Verified;       // a Valve flat-API wrapper confirmed N and the return class of this slot
    public int GuessLogged;
}

// On x64 an argument travels in RCX,RDX,R8,R9 when integer and in XMM0..3 when float, chosen by its POSITION (this = 0); from position 4 on everything is on the
// stack, where a float arrives correctly in the low 32 bits of a long slot. The shapes below put the float where the machine expects it; the rest of the slots
// stay long. Dispatch gets the float as its IEEE bits in the low 32 bits of the long (BitConverter.ToSingle(BitConverter.GetBytes((int)r[i]), 0) reads it back).
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long DF(long a, long b, float c);                    // float at parameter 1 (position 2, xmm2): UpdateStat-style (this, name, float), SetPageScaleFactor(handle, float, ...)
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long DFx(long a, long b, float c, long d, long e);   // the same with two more parameters (this, handle, float, x, y): x in r9, y on the stack
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long DFD(long a, long b, float c, double d);          // (this, name, float, double): ISteamUserStats::UpdateAvgRateStat, the float in xmm2 and the double in xmm3
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long DF1(long a, float b, long c, long d);            // float at parameter 0 (position 1, xmm1), up to 3 parameters: SetVolume(float)
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long DF3(long a, long b, long c, float d, long e);    // float at parameter 2 (position 3, xmm3): SetUserStatFloat(id, name, float); with a 4th parameter that is a double, it is the stack slot e: UpdateUserAvgRateStat(id, name, float, double)
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate float DRF(long a, long b, long c, long d);            // float return (xmm0) up to arity 4: the override returns the float's bits in a long and Dispatch converts it; a default slot answers in RAX so a float return must be an override
[UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate long D12(long a1, long a2, long a3, long a4, long a5, long a6, long a7, long a8, long a9, long a10, long a11, long a12);   // arity 9..12 (ISteamUser::GetVoice): the extra arguments are read from the stack

internal sealed class IfaceObj
{
    public string Spec = "";
    public bool Gs;
    public IntPtr Ptr, Vtable;
    public ObjSlot[] Slots = new ObjSlot[0];
}

/// <summary>
/// Builds the interface objects the game gets from CreateInterface of the fake steamclient (the original steam_api64.dll asks for them): { vptr } -> native
/// vtable sized from SKYNET.Hook\specs\&lt;version&gt;.txt, every slot a logging default (returns 0; "" for
/// const char*; zeroed buffer for CSteamID returns) unless an override binds it by method name.
/// </summary>
internal static partial class Factory
{
    private static readonly ConcurrentDictionary<string, IfaceObj?> Objs = new ConcurrentDictionary<string, IfaceObj?>();
    private static readonly object Build = new object();
    private const int GenericSlots = 256;   // slots of the table for a version with no spec; the game only calls the ones its SDK version has
    private static readonly List<object> Keep = new List<object>();

    public static IEnumerable<IfaceObj> All => Objs.Values.Where(o => o != null)!;

    public static IntPtr Get(string version, bool gs)
    {
        if (string.IsNullOrEmpty(version)) return IntPtr.Zero;
        var key = (gs ? "GS:" : "U:") + version.ToLowerInvariant();
        lock (Build)
        {
            if (!Objs.TryGetValue(key, out var o))
            {
                o = Make(version, gs);
                Objs[key] = o;
                Log.W("interface requested: " + (gs ? "GS " : "") + version + " -> " + (o == null ? "NULL" : "0x" + ((long)o.Ptr).ToString("X") + " slots=" + o.Slots.Length));
                if (UgcTrace.On) UgcTrace.Interface(version, gs);
            }
            return o == null ? IntPtr.Zero : o.Ptr;
        }
    }

    public static IfaceObj? ByPtr(IntPtr p) => All.FirstOrDefault(o => o.Ptr == p);

    private static IfaceObj? Make(string version, bool gs)
    {
        var rows = SpecStore.Load(version, out var specName);
        var generic = rows == null || rows.Count == 0;
        if (generic)
        {
            // A version without a spec file (a newer SDK than the committed specs): a table of default slots (return 0) instead of NULL, so the game
            // starts and degrades; the log and the nospec counter name the version, and each called slot is logged as <version>.slot<N>.
            Interlocked.Increment(ref ShimStats.IfaceNoSpec);
            Log.W("interface " + (gs ? "GS " : "") + version + " has no spec file: generic table of " + GenericSlots + " default slots");
            specName = version;
            rows = Enumerable.Range(0, GenericSlots).Select(i => new SpecRow { Index = i, Name = "slot" + i }).ToList();
        }
        var n = rows!.Max(r => r.Index) + 1;
        if (Abi.Is32) return MakeX86(rows!, specName, generic, gs, n);
        var obj = new IfaceObj { Spec = specName, Gs = gs, Slots = new ObjSlot[n] };
        obj.Vtable = Marshal.AllocHGlobal(n * 8);
        obj.Ptr = Marshal.AllocHGlobal(16);
        Marshal.WriteInt64(obj.Ptr, 0, (long)obj.Vtable); Marshal.WriteInt64(obj.Ptr, 8, 0);
        for (var i = 0; i < n; i++) Marshal.WriteInt64(obj.Vtable, i * 8, 0);
        foreach (var row in rows)
        {
            var s = new ObjSlot { Owner = obj, Row = row, Plan = generic ? new Plan { Iface = specName, Row = row } : Spec.Build(specName, row), Name = specName + "." + row.Name };
            s.Impl = generic ? null : Overrides.Find(specName, row, gs);
            s.Del = Shape(s) ?? Plain(s);
            Keep.Add(s);
            obj.Slots[row.Index] = s;
            Marshal.WriteIntPtr(obj.Vtable, row.Index * 8, Marshal.GetFunctionPointerForDelegate(s.Del));
        }
        // Gaps (should not exist): point them at a stub that returns 0 so a call cannot jump to NULL.
        for (var i = 0; i < n; i++)
            if (Marshal.ReadIntPtr(obj.Vtable, i * 8) == IntPtr.Zero)
            {
                var d = new D4((a, b, c, d2) => 0);
                Keep.Add(d);
                Marshal.WriteIntPtr(obj.Vtable, i * 8, Marshal.GetFunctionPointerForDelegate(d));
            }
        return obj;
    }


    /// <summary>All-long delegate by arity: D4 up to 4 (this included), D8 up to 8, D12 beyond; the extra arguments of D8/D12 come from the stack.</summary>
    private static Delegate Plain(ObjSlot s)
    {
        if (s.Plan.Arity <= 4) return new D4((a, b, c, d) => Dispatch(s, new[] { a, b, c, d }));
        if (s.Plan.Arity > 8) return new D12((a, b, c, d, e, f, g, h, i, j, k, l) => Dispatch(s, new[] { a, b, c, d, e, f, g, h, i, j, k, l }));
        return new D8((a, b, c, d, e, f, g, h) => Dispatch(s, new[] { a, b, c, d, e, f, g, h }));
    }

    private static int Bits(float f) => BitConverter.ToInt32(BitConverter.GetBytes(f), 0);

    /// <summary>The delegate for a slot with a float argument or return, chosen from the spec row; null when plain long registers/stack slots are right (D4/D8/D12). Only slots with an override need it.</summary>
    internal static Delegate? Shape(ObjSlot s)
    {
        if (s.Impl == null) return null;
        var t = s.Row.ParamTypes.Select(x => x.Trim()).ToArray();
        string T(int i) => i < t.Length ? t[i] : "";
        if (s.Row.Ret.Trim() == "float" && s.Plan.Arity <= 4)
            return new DRF((a, b, c, d) => BitConverter.ToSingle(BitConverter.GetBytes((int)Dispatch(s, new[] { a, b, c, d })), 0));
        if (t.Length == 4 && T(1) == "float")
            return new DFx((a, b, f, d, e) => Dispatch(s, new[] { a, b, (long)Bits(f), d, e }));
        if (t.Length == 2 && T(1) == "float")
            return new DF((a, b, f) => Dispatch(s, new[] { a, b, (long)Bits(f), 0L }));
        if (t.Length == 3 && T(1) == "float" && T(2) == "double")
            return new DFD((a, b, f, d) => Dispatch(s, new[] { a, b, (long)Bits(f), BitConverter.DoubleToInt64Bits(d) }));
        if (t.Length <= 3 && T(0) == "float")
            return new DF1((a, f, c, d) => Dispatch(s, new[] { a, (long)Bits(f), c, d }));
        if ((t.Length == 3 || t.Length == 4) && T(2) == "float")
            return new DF3((a, b, c, f, e) => Dispatch(s, new[] { a, b, c, (long)Bits(f), e }));
        return null;
    }

    private static int _faults;

    /// <summary>Every game call into an interface object lands here; the handler timer (StallWatch) brackets it.</summary>
    internal static long Dispatch(ObjSlot s, long[] r)
    {
        var tok = StallWatch.Enter(s.Name);
        try { return Invoke(s, r); }
        finally { StallWatch.Leave(tok); }
    }

    private static long Invoke(ObjSlot s, long[] r)
    {
        if (!UgcTrace.On) return Invoke0(s, r);
        var v = Invoke0(s, r);
        UgcTrace.Call(s, r, v);   // after the call, never throws, never changes the answer
        return v;
    }

    private static long Invoke0(ObjSlot s, long[] r)
    {
        var n = Interlocked.Increment(ref s.Hits);
        if (s.Impl != null)
        {
            try { return s.Impl(s.Owner, r); }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref _faults) < 50) Log.W("override fault " + s.Name + ": " + ex);
                return 0;
            }
        }
        try
        {
            if (n == 1) s.Caller = SKYNET.Iface.Caller.Find();
            if (n <= 2 || (n & (n - 1)) == 0)
                Log.W("DEFAULT " + s.Name + " #" + n + " args=" + string.Join(",", r.Select(x => "0x" + x.ToString("X")).Take(Math.Min(r.Length, s.Plan.Arity))) + (n == 1 ? " caller=" + (s.Caller ?? "?") : ""));
            return DefaultReturn(s, r);
        }
        catch { return 0; }
    }

    private static long DefaultReturn(ObjSlot s, long[] r)
    {
        var ret = s.Row.Ret.Replace(" ", "");
        if (ret == "CSteamID") { Marshal.WriteInt64((IntPtr)r[1], 0); return r[1]; }
        if (ret == "constchar*") return (long)N.Str("");
        return 0;
    }

    /// <summary>Per-slot hit table for the report ("which slots does the game actually call").</summary>
    public static string HitsTsv()
    {
        var sb = new System.Text.StringBuilder("interface\tmethod\thits\toverride\tfirst_caller\n");
        foreach (var o in All)
            foreach (var s in o.Slots)
                if (s != null && s.Hits > 0)
                    sb.Append(o.Gs ? "GS " : "").Append(o.Spec).Append('\t').Append(s.Row.Name).Append('\t').Append(s.Hits).Append('\t').Append(s.Impl != null ? "yes" : "default").Append('\t').Append(s.Caller ?? "").Append('\n');
        return sb.ToString();
    }
}
