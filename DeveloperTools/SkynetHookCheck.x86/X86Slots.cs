using System.Runtime.InteropServices;

namespace SKYNET.Hook.Check;

/// <summary>Calls a vtable entry of an interface object the way the x64 checks do (this + long arguments), laying the arguments out on the stack from the slot's own x86 plan.</summary>
internal static class X86Slots
{
    private static readonly Dictionary<IntPtr, ObjSlot> Cache = new Dictionary<IntPtr, ObjSlot>();
    private static ObjSlot Owner(IntPtr fn)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(fn, out var c)) return c;
            var s = Factory.All.SelectMany(o => o.Slots).FirstOrDefault(x => x != null && x.Stub == fn) ?? throw new InvalidOperationException("no slot owns stub 0x" + Abi.Addr(fn).ToString("X"));
            Cache[fn] = s; return s;
        }
    }

    public static long Call(IntPtr fn, long self, long[] a)
    {
        var s = Owner(fn);
        var p = s.Abi!; var args = new byte[p.N]; var hidden = IntPtr.Zero;
        if (p.Hidden) { hidden = Marshal.AllocHGlobal(64); BitConverter.GetBytes((int)hidden).CopyTo(args, 0); }
        for (var i = 0; i < p.P.Length && i < a.Length; i++)
        {
            var q = p.P[i]; var v = a[i];
            if (q.Kind == PK.B64 || q.Kind == PK.Double) BitConverter.GetBytes(v).CopyTo(args, q.Off);
            else if (q.Kind != PK.ByValStruct) BitConverter.GetBytes((int)v).CopyTo(args, q.Off);
        }
        try
        {
            long r;
            if (p.Ret == RK.St0Float || p.Ret == RK.St0Double) { r = (long)X86Native.CallFpu(fn, (IntPtr)(int)self, args, out var d0); if (d0 != 0) throw new InvalidOperationException(s.Name + ": stack imbalance " + d0); return r; }
            r = X86Native.Call(fn, (IntPtr)(int)self, args, out var d);
            if (d != 0) throw new InvalidOperationException(s.Name + ": stack imbalance " + d);
            switch (p.Ret) { case RK.Eax: case RK.Hidden: case RK.Dtor: return p.BoolRet ? (r & 0xFF) : (long)(int)r; default: return r; }
        }
        finally { if (hidden != IntPtr.Zero) Marshal.FreeHGlobal(hidden); }
    }
}
