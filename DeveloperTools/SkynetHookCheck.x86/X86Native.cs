using System.Runtime.InteropServices;

namespace SKYNET.Hook.Check;

/// <summary>
/// A native thiscall CALLER, emitted at run time: copies N bytes of arguments to the stack, puts `this` in ECX, calls the function, records how far ESP is from where it must be when the callee popped exactly N bytes
/// (a stub with the wrong `ret N` shows as a non-zero delta), restores ESP and the x87 control word, and returns EDX:EAX (ST0 stays loaded for the float/double variants).
/// This is the check's stand-in for the C++ game: it calls vtable slots with the exact stack layout MSVC produces.
/// </summary>
internal static unsafe class X86Native
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long CallL(IntPtr fn, IntPtr self, IntPtr args, int n, int* delta, int cw);   // delta[0] = ESP error, delta[1] low word = control word right after the call
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate double CallD(IntPtr fn, IntPtr self, IntPtr args, int n, int* delta, int cw);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CwGet();

    private static readonly byte[] CallerCode =
    {
        0x55, 0x89, 0xE5, 0x56, 0x57,             // push ebp; mov ebp,esp; push esi; push edi
        0x83, 0xEC, 0x04, 0xD9, 0x7D, 0xF4,       // sub esp,4; fnstcw [ebp-12]            (the caller's control word)
        0x8B, 0x45, 0x1C, 0x85, 0xC0, 0x74, 0x07, // mov eax,[ebp+28]; test eax,eax; jz +7
        0x50, 0xD9, 0x2C, 0x24, 0x83, 0xC4, 0x04, // push eax; fldcw [esp]; add esp,4      (the control word the caller wants for the call)
        0x8B, 0x4D, 0x14, 0x29, 0xCC,             // mov ecx,[ebp+20]; sub esp,ecx          (n bytes of arguments)
        0x89, 0xE7, 0x8B, 0x75, 0x10,             // mov edi,esp; mov esi,[ebp+16]
        0xC1, 0xE9, 0x02, 0xFC, 0xF3, 0xA5,       // shr ecx,2; cld; rep movsd
        0x8B, 0x4D, 0x0C, 0x8B, 0x45, 0x08,       // mov ecx,[ebp+12] (this); mov eax,[ebp+8] (fn)
        0xFF, 0xD0,                               // call eax
        0x8D, 0x4D, 0xF4, 0x29, 0xE1,             // lea ecx,[ebp-12]; sub ecx,esp          (expected - actual ESP)
        0x8B, 0x75, 0x18, 0x89, 0x0E, 0xD9, 0x7E, 0x04, // mov esi,[ebp+24]; mov [esi],ecx; fnstcw [esi+4]  (the control word as the callee left it)
        0xD9, 0x6D, 0xF4,                         // fldcw [ebp-12]                          (back to the caller's control word)
        0x8D, 0x65, 0xF8, 0x5F, 0x5E, 0x5D, 0xC3, // lea esp,[ebp-8]; pop edi; pop esi; pop ebp; ret
    };

    private static readonly CallL CallLong = (CallL)Marshal.GetDelegateForFunctionPointer(Abi.EmitCode(CallerCode), typeof(CallL));
    private static readonly CallD CallDouble = (CallD)Marshal.GetDelegateForFunctionPointer(Abi.EmitCode(CallerCode), typeof(CallD));
    /// <summary>int GetCw(): the x87 control word of the calling thread (fnstcw through a stack slot).</summary>
    private static readonly CwGet CwGetD = (CwGet)Marshal.GetDelegateForFunctionPointer(Abi.EmitCode(new byte[] { 0x50, 0xD9, 0x3C, 0x24, 0x58, 0x0F, 0xB7, 0xC0, 0xC3 }), typeof(CwGet));
    public static int GetCw() => CwGetD() & 0xFFFF;

    /// <summary>Calls a slot: returns EDX:EAX, <paramref name="delta"/> = 0 when the callee popped exactly <paramref name="args"/>.Length bytes.</summary>
    public static long Call(IntPtr fn, IntPtr self, byte[] args, out int delta, int cw = 0) => Call(fn, self, args, out delta, out _, cw);

    public static long Call(IntPtr fn, IntPtr self, byte[] args, out int delta, out int cwAfter, int cw)
    {
        if (args.Length % 4 != 0) throw new ArgumentException("arguments are whole 4-byte slots");
        var buf = Marshal.AllocHGlobal(Math.Max(4, args.Length));
        try
        {
            Marshal.Copy(args, 0, buf, args.Length);
            var d = stackalloc int[2]; d[0] = 0; d[1] = 0;
            var r = CallLong(fn, self, buf, args.Length, d, cw);
            delta = d[0]; cwAfter = d[1] & 0xFFFF; return r;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>The same for a slot that returns a float or a double in ST0 (the result as a double).</summary>
    public static double CallFpu(IntPtr fn, IntPtr self, byte[] args, out int delta, int cw = 0) => CallFpu(fn, self, args, out delta, out _, cw);

    public static double CallFpu(IntPtr fn, IntPtr self, byte[] args, out int delta, out int cwAfter, int cw)
    {
        var buf = Marshal.AllocHGlobal(Math.Max(4, args.Length));
        try
        {
            Marshal.Copy(args, 0, buf, args.Length);
            var d = stackalloc int[2]; d[0] = 0; d[1] = 0;
            var r = CallDouble(fn, self, buf, args.Length, d, cw);
            delta = d[0]; cwAfter = d[1] & 0xFFFF; return r;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---- argument builders ----
    public sealed class Args
    {
        private readonly List<byte> _b = new List<byte>();
        public Args U32(uint v) { _b.AddRange(BitConverter.GetBytes(v)); return this; }
        public Args I32(int v) { _b.AddRange(BitConverter.GetBytes(v)); return this; }
        public Args U64(ulong v) { _b.AddRange(BitConverter.GetBytes(v)); return this; }
        public Args F32(float v) { _b.AddRange(BitConverter.GetBytes(v)); return this; }
        public Args F64(double v) { _b.AddRange(BitConverter.GetBytes(v)); return this; }
        public Args Raw(byte[] v) { _b.AddRange(v); return this; }
        public Args Pad(int n) { _b.AddRange(new byte[n]); return this; }
        public byte[] ToArray() => _b.ToArray();
    }
}
