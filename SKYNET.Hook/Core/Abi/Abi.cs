using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// Pointer-size dependent primitives of the hook. The x64 hook never calls the x86 branches; the x86 hook compiles the same source and takes them when IntPtr.Size is 4.
/// (Both assemblies contain both branches, so the x64 selftest can exercise the x86 byte emitters and PE decoders as pure functions.)
/// </summary>
internal static unsafe class Abi
{
    public static readonly bool Is32 = IntPtr.Size == 4;
    public static int SlotSize => IntPtr.Size;

    /// <summary>An address as a non-negative long (a 32-bit pointer above 2 GB must never become negative).</summary>
    public static long Addr(IntPtr p) => (long)(ulong)(UIntPtr)(void*)p;

    /// <summary>A non-negative long as a pointer (IntPtr(long) throws on a 32-bit process for an address above 2 GB).</summary>
    public static IntPtr Ptr(long v) => Is32 ? new IntPtr(unchecked((int)(uint)v)) : new IntPtr(v);

    /// <summary>Reads one pointer-sized slot (an IAT entry, a vtable entry) as a non-negative long.</summary>
    public static long ReadSlot(IntPtr at) => Is32 ? *(uint*)at : *(long*)at;

    public static void WriteSlot(IntPtr at, long value)
    {
        if (Is32) *(uint*)at = (uint)value; else *(long*)at = value;
    }

    /// <summary>Same as ReadSlot/WriteSlot for a slot width chosen by the caller (the offline PE32 walker also runs in the x64 process).</summary>
    public static long ReadSlot(IntPtr at, int width) => width == 4 ? *(uint*)at : *(long*)at;

    public static void WriteSlot(IntPtr at, long value, int width)
    {
        if (width == 4) *(uint*)at = (uint)value; else *(long*)at = value;
    }

    // ---------------------------------------------------------------- calling INTO game code (thiscall)

    /// <summary>
    /// A delegate of type T (its first parameter is "this") that calls the native function <paramref name="fn"/> with the x86 thiscall convention (this in ECX, the rest on the stack, callee pops).
    /// Built with DynamicMethod + calli, so no delegate-marshalling of the game's function pointer is involved. Only meaningful in a 32-bit process.
    /// </summary>
    public static T MakeThisCall<T>(IntPtr fn) where T : class
    {
        var inv = typeof(T).GetMethod("Invoke")!;
        var ps = inv.GetParameters().Select(p => p.ParameterType).ToArray();
        var dm = new DynamicMethod("thiscall_" + typeof(T).Name, inv.ReturnType, ps, typeof(Abi).Module, true);
        var il = dm.GetILGenerator();
        for (var i = 0; i < ps.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
        if (Is32) il.Emit(OpCodes.Ldc_I4, fn.ToInt32()); else il.Emit(OpCodes.Ldc_I8, fn.ToInt64()); il.Emit(OpCodes.Conv_I);
        il.EmitCalli(OpCodes.Calli, CallingConvention.ThisCall, inv.ReturnType, ps);
        il.Emit(OpCodes.Ret);
        return (T)(object)dm.CreateDelegate(typeof(T));
    }

    // ---------------------------------------------------------------- executable memory for emitted stubs

    [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr a, UIntPtr s, uint t, uint p);
    [DllImport("kernel32.dll")] private static extern bool FlushInstructionCache(IntPtr proc, IntPtr addr, UIntPtr size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    private const int Chunk = 64 * 1024;
    private static readonly object CodeLock = new object();
    private static IntPtr _chunk; private static int _used = Chunk;

    /// <summary>Copies code into executable memory (64 KiB chunks, 16-byte aligned) and returns its address. Thread safe; never frees (stubs live until process exit).</summary>
    public static IntPtr EmitCode(byte[] code)
    {
        if (code.Length > Chunk) throw new ArgumentException("stub larger than a chunk");
        lock (CodeLock)
        {
            if (_used + code.Length > Chunk)
            {
                _chunk = VirtualAlloc(IntPtr.Zero, (UIntPtr)Chunk, 0x3000, 0x40);
                if (_chunk == IntPtr.Zero) throw new InvalidOperationException("VirtualAlloc for stubs failed " + Marshal.GetLastWin32Error());
                _used = 0;
            }
            var at = _chunk + _used;
            Marshal.Copy(code, 0, at, code.Length);
            _used += (code.Length + 15) & ~15;
            FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)code.Length);
            return at;
        }
    }
}
