using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

internal static partial class Factory
{
    /// <summary>
    /// The 32-bit twin of the object builder: { vptr } -> a vtable of 4-byte entries, every entry the address of a native per-slot stub (thiscall, ret N) that calls the managed dispatcher.
    /// The x86 plan of each slot comes from the spec row and the type table; a gap or a version without a spec gets a stub that pops nothing and answers 0.
    /// </summary>
    private static IfaceObj? MakeX86(List<SpecRow> rows, string specName, bool generic, bool gs, int n)
    {
        var types = AbiTable.Default ?? throw new InvalidOperationException("abi/abi_types.txt is not embedded in this assembly");
        var obj = new IfaceObj { Spec = specName, Gs = gs, Slots = new ObjSlot[n] };
        obj.Vtable = Marshal.AllocHGlobal(n * 4);
        obj.Ptr = Marshal.AllocHGlobal(16);
        Marshal.WriteInt32(obj.Ptr, 0, (int)obj.Vtable); Marshal.WriteInt32(obj.Ptr, 4, 0);
        for (var i = 0; i < n; i++) Marshal.WriteInt32(obj.Vtable, i * 4, 0);
        foreach (var row in rows)
        {
            var s = new ObjSlot { Owner = obj, Row = row, Plan = generic ? new Plan { Iface = specName, Row = row } : Spec.Build(specName, row), Name = specName + "." + row.Name };
            s.Impl = generic ? null : Overrides.Find(specName, row, gs);
            var plan = generic ? new AbiPlan { Unknown = true, Why = "no spec file", Ret = RK.Eax } : AbiTable.Derive(row, types);
            s.Verified = !generic && AbiTable.IsVerified(specName, row.Index);
            Keep.Add(s);
            obj.Slots[row.Index] = s;
            Marshal.WriteInt32(obj.Vtable, row.Index * 4, (int)X86Abi.MakeStub(s, plan));
        }
        // Gaps (should not exist): a stub that returns 0 and pops nothing, so a call cannot jump to NULL.
        var gap = Abi.EmitCode(new byte[] { 0x31, 0xC0, 0xC3 });
        for (var i = 0; i < n; i++)
            if (Marshal.ReadInt32(obj.Vtable, i * 4) == 0) Marshal.WriteInt32(obj.Vtable, i * 4, (int)gap);
        return obj;
    }
}
