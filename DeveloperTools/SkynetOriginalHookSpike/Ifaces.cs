using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.OrigSpike;

internal sealed class ObjSlot
{
    public IfaceObj Owner = null!;
    public SpecRow Row = null!;
    public Plan Plan = null!;
    public string Name = "";
    public long Hits;
    public string? Caller;
    public Func<IfaceObj, long[], long>? Impl;
    public Delegate Del = null!;
}

internal sealed class IfaceObj
{
    public string Spec = "";
    public bool Gs;
    public IntPtr Ptr, Vtable;
    public ObjSlot[] Slots = new ObjSlot[0];
}

/// <summary>
/// Builds the interface objects the game gets from the patched SteamInternal_FindOrCreate*Interface: { vptr } -> native
/// vtable sized from InterfaceLayoutCheck\header-spec\&lt;version&gt;.txt, every slot a logging default (returns 0; "" for
/// const char*; zeroed buffer for CSteamID returns) unless an override binds it by method name. Same job as
/// steam_api\Managers\MemoryManager.CreateInterface, spec-driven instead of class-driven.
/// </summary>
internal static class Factory
{
    public static string SpecDir = "";
    public static int Stage = 1;                      // overrides are enabled by stage
    private static readonly ConcurrentDictionary<string, IfaceObj?> Objs = new ConcurrentDictionary<string, IfaceObj?>();
    private static readonly object Build = new object();
    private static readonly List<object> Keep = new List<object>();
    public static readonly List<string> Requested = new List<string>();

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
                Requested.Add((gs ? "GS " : "") + version + " -> " + (o == null ? "NULL (no spec file)" : "0x" + ((long)o.Ptr).ToString("X") + " slots=" + o.Slots.Length));
                Log.W("interface requested: " + Requested[Requested.Count - 1]);
            }
            return o == null ? IntPtr.Zero : o.Ptr;
        }
    }

    public static IfaceObj? ByPtr(IntPtr p) => All.FirstOrDefault(o => o.Ptr == p);

    private static IfaceObj? Make(string version, bool gs)
    {
        var file = Directory.GetFiles(SpecDir, "*.txt").FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), version, StringComparison.OrdinalIgnoreCase));
        if (file == null) return null;
        var specName = Path.GetFileNameWithoutExtension(file);
        var rows = Spec.Load(file);
        if (rows.Count == 0) return null;
        var n = rows.Max(r => r.Index) + 1;
        var obj = new IfaceObj { Spec = specName, Gs = gs, Slots = new ObjSlot[n] };
        obj.Vtable = Marshal.AllocHGlobal(n * 8);
        obj.Ptr = Marshal.AllocHGlobal(16);
        Marshal.WriteInt64(obj.Ptr, 0, (long)obj.Vtable); Marshal.WriteInt64(obj.Ptr, 8, 0);
        for (var i = 0; i < n; i++) Marshal.WriteInt64(obj.Vtable, i * 8, 0);
        foreach (var row in rows)
        {
            var s = new ObjSlot { Owner = obj, Row = row, Plan = Spec.Build(specName, row), Name = specName + "." + row.Name };
            s.Impl = Overrides.Find(specName, row, gs);
            if (s.Plan.Arity <= 4) s.Del = new D4((a, b, c, d) => Dispatch(s, new[] { a, b, c, d }));
            else s.Del = new D8((a, b, c, d, e, f, g, h) => Dispatch(s, new[] { a, b, c, d, e, f, g, h }));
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

    public static int Faults;

    private static long Dispatch(ObjSlot s, long[] r)
    {
        var n = Interlocked.Increment(ref s.Hits);
        if (s.Impl != null)
        {
            try { return s.Impl(s.Owner, r); }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref Faults) < 50) Log.W("override fault " + s.Name + ": " + ex);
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

    /// <summary>Per-slot hit table for the report ("which slots does Dota actually call").</summary>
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
