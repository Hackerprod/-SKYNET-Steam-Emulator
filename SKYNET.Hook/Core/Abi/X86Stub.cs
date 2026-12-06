using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SKYNET.Iface;

namespace SKYNET.Hook;

/// <summary>
/// The native per-slot stub of an interface object on x86 (MSVC thiscall: this in ECX, arguments on the stack, the callee pops N bytes with `ret N`) and the one managed stdcall
/// dispatcher all stubs call. The stub saves `this`, saves the caller's x87 control word and sets 0x027F (53-bit, round to nearest, exceptions masked: what the CLR expects),
/// calls Dispatch(slotId, this, address of the first stack argument, saved control word), restores the caller's control word before any float load, puts the result where the
/// caller expects it (EAX / EDX:EAX / ST0; a hidden return pointer is re-read from the incoming stack slot and returned in EAX whatever the override returned; a destructor returns this),
/// and returns with `ret N`.
/// </summary>
internal static class X86Stub
{
    /// <summary>The machine code of the stub of one slot. Pure function (bytes only), so it can be unit-tested without a process.</summary>
    public static byte[] Build(int slotId, int n, RK ret, int dispatchAddress)
    {
        var c = new List<byte>(96);
        void B(params byte[] b) => c.AddRange(b);
        void I32(int v) => c.AddRange(BitConverter.GetBytes(v));
        B(0x51);                          // push ecx                       ; keep this
        B(0x83, 0xEC, 0x04);              // sub esp,4
        B(0xD9, 0x3C, 0x24);              // fnstcw word [esp]              ; the caller's control word
        B(0x68); I32(0x027F);             // push 0x027F
        B(0xD9, 0x2C, 0x24);              // fldcw word [esp]               ; CLR default
        B(0x83, 0xC4, 0x04);              // add esp,4
        B(0x0F, 0xB7, 0x14, 0x24);        // movzx edx, word [esp]          ; saved control word
        B(0x8D, 0x44, 0x24, 0x0C);        // lea eax,[esp+12]               ; first stack argument ([esp]=cw [esp+4]=this [esp+8]=ret)
        B(0x52);                          // push edx                       ; savedCw
        B(0x50);                          // push eax                       ; args
        B(0xFF, 0x74, 0x24, 0x0C);        // push dword [esp+12]            ; this (the saved copy)
        B(0x68); I32(slotId);             // push slotId
        B(0xB8); I32(dispatchAddress);    // mov eax, Dispatch
        B(0xFF, 0xD0);                    // call eax                       ; stdcall: pops 16; result EDX:EAX
        B(0xD9, 0x2C, 0x24);              // fldcw word [esp]               ; the caller's control word, BEFORE any fld
        switch (ret)
        {
            case RK.Hidden: B(0x8B, 0x44, 0x24, 0x0C); break;                          // mov eax,[esp+12]      ; the hidden pointer
            case RK.Dtor: B(0x8B, 0x44, 0x24, 0x04); break;                            // mov eax,[esp+4]       ; this
            case RK.St0Float: B(0x50, 0xD9, 0x04, 0x24, 0x83, 0xC4, 0x04); break;     // push eax; fld dword [esp]; add esp,4
            case RK.St0Double: B(0x52, 0x50, 0xDD, 0x04, 0x24, 0x83, 0xC4, 0x08); break; // push edx; push eax; fld qword [esp]; add esp,8
        }
        B(0x83, 0xC4, 0x08);              // add esp,8                      ; the control-word slot and the saved this
        if (n == 0) B(0xC3); else { B(0xC2); c.Add((byte)(n & 0xFF)); c.Add((byte)(n >> 8)); }   // ret N
        return c.ToArray();
    }
}

/// <summary>The managed side of the x86 stubs: decodes the stack arguments of a slot into the long[] the overrides take (one long per parameter, as on x64) and maps the result back.</summary>
internal static unsafe class X86Abi
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate long DispatchD(int slot, int self, int args, int savedCw);

    private static readonly object Gate = new object();
    private static ObjSlot[] _slots = new ObjSlot[1024];
    private static int _count;
    private static readonly DispatchD DispatchDelegate = Dispatch;     // static: the stubs call it until process exit
    private static IntPtr _dispatchPtr;
    private static readonly ConcurrentDictionary<int, byte> SeenCw = new ConcurrentDictionary<int, byte>();
    public static long GuessCalled, CwDistinct;

    /// <summary>When set, Dispatch decodes the arguments and returns without calling the slot (the stack-balance sweep of the selftest).</summary>
    public static volatile bool DecodeOnly;
    public static long DecodeOnlyCalls;

    public static IntPtr DispatchPointer
    {
        get
        {
            if (_dispatchPtr == IntPtr.Zero) lock (Gate) if (_dispatchPtr == IntPtr.Zero) _dispatchPtr = Marshal.GetFunctionPointerForDelegate(DispatchDelegate);
            return _dispatchPtr;
        }
    }

    /// <summary>Registers a slot and emits its stub; returns the stub's address.</summary>
    public static IntPtr MakeStub(ObjSlot s, AbiPlan plan)
    {
        int id;
        lock (Gate)
        {
            if (_count == _slots.Length) Array.Resize(ref _slots, _slots.Length * 2);
            id = _count; _slots[_count++] = s;
        }
        s.AbiId = id; s.Abi = plan;
        var code = X86Stub.Build(id, plan.N, plan.Ret, DispatchPointer.ToInt32());
        s.Stub = Abi.EmitCode(code);
        return s.Stub;
    }

    private static long Dispatch(int slot, int self, int args, int savedCw)
    {
        try { return Dispatch_I(slot, self, args, savedCw); }
        catch (Exception ex)
        {
            try { Log.W("x86 dispatch fault slot " + slot + ": " + ex.Message); } catch { }
            return 0;
        }
    }

    private static long Dispatch_I(int slot, int self, int args, int savedCw)
    {
        if (SeenCw.TryAdd(savedCw & 0xFFFF, 0)) { Interlocked.Increment(ref CwDistinct); if (!DecodeOnly) Log.W("FPU-CW 0x" + (savedCw & 0xFFFF).ToString("X4") + " at the first call of a thread with that control word (slot " + _slots[slot].Name + ")"); }
        var s = _slots[slot];
        var p = s.Abi!;
        if (DecodeOnly) { Interlocked.Increment(ref DecodeOnlyCalls); Decode(s, p, self, args, out _); return 0; }
        if (!s.Verified && Interlocked.CompareExchange(ref s.GuessLogged, 1, 0) == 0)
        {
            Interlocked.Increment(ref GuessCalled);
            Log.W("ABI-GUESS-CALLED " + s.Name + " N=" + p.N + (p.Unknown ? " (type with no known width)" : "") + " first call; not confirmed by a Valve flat-API wrapper");
        }
        var r = Decode(s, p, self, args, out var hidden);
        if (hidden != 0 && p.HiddenSize > 0 && p.HiddenSize <= 64) { var b = (byte*)hidden; for (var i = 0; i < p.HiddenSize; i++) b[i] = 0; }   // a default or partial answer leaves zeros, never garbage
        var v = Factory.Dispatch(s, r);
        switch (p.Ret)
        {
            case RK.Eax: return p.BoolRet ? ((v & 0xFF) != 0 ? 1 : 0) : (long)(int)v;
            case RK.St0Float: return (long)(int)v;
            default: return v;   // EdxEax and St0Double carry all 64 bits; Void, Hidden and Dtor are overwritten by the stub
        }
    }

    private const int RLen = 12;

    /// <summary>The overrides' view of the call (raw argument positions, as on x64): r[0] = this, r[1] = the hidden return pointer when the method returns through one (CSteamID and the large structs), then one long per parameter.</summary>
    internal static long[] Decode(ObjSlot s, AbiPlan p, int self, int args, out long hiddenPtr)
    {
        var r = new long[RLen];
        var a = (byte*)args;
        r[0] = self;                                          // sign-extended: (IntPtr)long throws OverflowException above 2 GB on a 32-bit CLR, (long)IntPtr agrees
        hiddenPtr = p.Hidden ? *(uint*)a : 0;
        var k = 1;
        if (p.Hidden) r[k++] = (int)hiddenPtr;                    // raw argument positions, as on x64: this, the hidden pointer of any struct return, then the parameters
        for (var i = 0; i < p.P.Length && k < RLen; i++, k++)
        {
            var q = a + p.P[i].Off;
            long v;
            switch (p.P[i].Kind)
            {
                case PK.S32: v = *(int*)q; break;
                case PK.U32: case PK.Unknown: v = *(uint*)q; break;
                case PK.Ptr: v = *(int*)q; break;                   // sign-extended so (IntPtr)r[n] never overflows on a 32-bit CLR
                case PK.Bool: case PK.U8: v = *q; break;
                case PK.S8: v = *(sbyte*)q; break;
                case PK.S16: v = *(short*)q; break;
                case PK.U16: v = *(ushort*)q; break;
                case PK.B64: case PK.Double: v = *(long*)q; break;
                case PK.Float: v = *(int*)q; break;                 // the IEEE bits, sign-extended exactly as the x64 float shapes hand them over
                case PK.ByValStruct: v = (long)(int)q; break;       // the address of the inline bytes (what an x64 caller passes)
                default: v = *(uint*)q; break;
            }
            r[k] = v;
        }
        return r;
    }
}
