using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// Hooks whose detours are managed code and that must hand a Win32/Winsock error back to the game (connect's WSAEWOULDBLOCK, send's WSAEWOULDBLOCK, ...).
/// A managed detour cannot: the CLR clears the thread's last error when the detour returns to native code (measured on Windows 10 and 11: a managed detour that called
/// WSASetLastError(10035) returns to its caller with last error 0, so a non-blocking connect looked like a failed connect, curl reported "Could not connect", and the relay
/// never got its preamble). So the hook points at a small native stub that forwards the arguments to the managed detour and, as the very last thing before returning, sets the
/// last error the detour left with <see cref="Error"/> (a detour that sets none leaves the error at 0: TlsGetValue clears it; every detour sets one through Keep or Error). The stub keeps the arguments (up to 10) and the result. x86 twin: a stdcall stub (arguments pushed again right to left, the callee pops them, `ret 4*N`), which also saves and restores MXCSR and switches the x87 control word to the CLR's 0x027F for the managed call and restores the caller's before returning.
/// Detours read the error of a real call with Marshal.GetLastWin32Error (their delegate types are SetLastError = true) and return through <see cref="Keep"/> or <see cref="Error"/>.
/// </summary>
internal static class NetThunk
{
    [DllImport("kernel32.dll")] private static extern uint TlsAlloc();
    [DllImport("kernel32.dll")] private static extern bool TlsSetValue(uint index, IntPtr value);
    [DllImport("kernel32.dll")] private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);

    private static readonly object Gate = new object();
    private static uint _slot = uint.MaxValue;
    private static IntPtr _arena;
    private static int _used;
    private const int ArenaSize = 16384, StubSize = 160;

    /// <summary>Sets the last error the stub of the current detour gives back to the game.</summary>
    public static void Error(int err) { TlsSetValue(_slot, (IntPtr)(err + 1)); }

    /// <summary>Returns <paramref name="rc"/> with the last error of the call that produced it (Marshal.GetLastWin32Error: read right after a SetLastError = true call).</summary>
    public static int Keep(int rc) { Error(Marshal.GetLastWin32Error()); return rc; }

    /// <summary>
    /// A delegate of type <typeparamref name="T"/> that points at a native stub calling <paramref name="managed"/>; pass it to LocalHook.Create as the detour.
    /// The arguments are all integer-class values (IntPtr, int, uint), at most 10.
    /// </summary>
    public static T Wrap<T>(T managed) where T : Delegate
    {
        var n = typeof(T).GetMethod("Invoke")!.GetParameters().Length;
        if (n > 10) throw new ArgumentException("too many arguments for the stub: " + n);
        var target = Marshal.GetFunctionPointerForDelegate(managed);
        IntPtr stub;
        lock (Gate)
        {
            if (_slot == uint.MaxValue) _slot = TlsAlloc();
            if (_slot == uint.MaxValue) throw new InvalidOperationException("TlsAlloc failed");
            if (_arena == IntPtr.Zero) { _arena = VirtualAlloc(IntPtr.Zero, (UIntPtr)ArenaSize, 0x3000, 0x40); if (_arena == IntPtr.Zero) throw new InvalidOperationException("VirtualAlloc failed"); }
            if (_used + StubSize > ArenaSize) throw new InvalidOperationException("stub arena full");
            stub = _arena + _used; _used += StubSize;
        }
        var k32 = GetModuleHandleW("kernel32.dll");
#if SKYNET_X86
        var code = Build32(n, target, _slot, GetProcAddress(k32, "TlsGetValue"), GetProcAddress(k32, "TlsSetValue"), GetProcAddress(k32, "SetLastError"));
#else
        var code = Build(n, target, _slot, GetProcAddress(k32, "TlsGetValue"), GetProcAddress(k32, "TlsSetValue"), GetProcAddress(k32, "SetLastError"));
#endif
        if (code.Length > StubSize) throw new InvalidOperationException("stub too long");
        Marshal.Copy(code, 0, stub, code.Length);
        return Marshal.GetDelegateForFunctionPointer<T>(stub);
    }

#if SKYNET_X86
    /// <summary>
    /// x86 stdcall stub for a detour of <paramref name="n"/> 32-bit arguments (4 bytes each). Frame: [ebp-4] result, [ebp-8] the caller's x87 control word, [ebp-12] pending error, [ebp-16] the CLR control word, [ebp-20] the caller's MXCSR.
    /// The managed delegate is stdcall too (the callee pops what the stub pushed); the stub itself returns with `ret 4*n`.
    /// </summary>
    internal static byte[] Build32(int n, IntPtr target, uint slot, IntPtr tlsGet, IntPtr tlsSet, IntPtr setLastError)
    {
        var c = new List<byte>();
        void B(params byte[] b) => c.AddRange(b);
        void Imm32(int v) { c.AddRange(BitConverter.GetBytes(v)); }
        B(0x55);                                                   // push ebp
        B(0x89, 0xE5);                                             // mov ebp, esp
        B(0x83, 0xEC, 0x14);                                       // sub esp, 20
        B(0x0F, 0xAE, 0x5D, 0xEC);                                 // stmxcsr [ebp-20]   (the caller's SSE control/status word)
        B(0xD9, 0x7D, 0xF8);                                       // fnstcw [ebp-8]
        B(0xC7, 0x45, 0xF0); Imm32(0x027F);                        // mov dword [ebp-16], 0x027F
        B(0xD9, 0x6D, 0xF0);                                       // fldcw [ebp-16]
        for (var i = n - 1; i >= 0; i--) B(0xFF, 0x75, (byte)(8 + 4 * i));   // push dword [ebp + 8 + 4i]
        B(0xB8); Imm32(target.ToInt32());                          // mov eax, managed
        B(0xFF, 0xD0);                                             // call eax        (stdcall: pops the arguments)
        B(0x89, 0x45, 0xFC);                                       // mov [ebp-4], eax
        B(0xD9, 0x6D, 0xF8);                                       // fldcw [ebp-8]   (the game's control word again before anything else)
        B(0x0F, 0xAE, 0x55, 0xEC);                                 // ldmxcsr [ebp-20]
        B(0x68); Imm32((int)slot);                                 // push slot
        B(0xB8); Imm32(tlsGet.ToInt32());                          // mov eax, TlsGetValue
        B(0xFF, 0xD0);                                             // call eax
        B(0x85, 0xC0);                                             // test eax, eax
        var jz = c.Count; B(0x74, 0x00);                           // jz done
        B(0x89, 0x45, 0xF4);                                       // mov [ebp-12], eax
        B(0x6A, 0x00);                                             // push 0
        B(0x68); Imm32((int)slot);                                 // push slot
        B(0xB8); Imm32(tlsSet.ToInt32());                          // mov eax, TlsSetValue
        B(0xFF, 0xD0);                                             // call eax
        B(0x8B, 0x45, 0xF4);                                       // mov eax, [ebp-12]
        B(0x48);                                                   // dec eax
        B(0x50);                                                   // push eax
        B(0xB8); Imm32(setLastError.ToInt32());                    // mov eax, SetLastError
        B(0xFF, 0xD0);                                             // call eax
        c[jz + 1] = (byte)(c.Count - (jz + 2));
        B(0x8B, 0x45, 0xFC);                                       // done: mov eax, [ebp-4]
        B(0xC9);                                                   // leave
        if (n == 0) B(0xC3); else { B(0xC2); c.AddRange(BitConverter.GetBytes((ushort)(4 * n))); }   // ret 4n
        return c.ToArray();
    }
#endif

    private static byte[] Build(int n, IntPtr target, uint slot, IntPtr tlsGet, IntPtr tlsSet, IntPtr setLastError)
    {
        var stackArgs = Math.Max(0, n - 4);
        var area = (stackArgs * 8 + 15) & ~15;
        var local1 = 32 + area;          // result of the detour
        var local2 = local1 + 8;         // pending error
        var frame = local2 + 8;          // local1 and local2 are 16 bytes: keeps rsp 16-aligned
        var c = new List<byte>();
        void B(params byte[] b) => c.AddRange(b);
        void Imm64(IntPtr v) { c.AddRange(BitConverter.GetBytes((long)v)); }
        B(0x55);                                                   // push rbp
        B(0x48, 0x89, 0xE5);                                       // mov rbp, rsp
        B(0x48, 0x81, 0xEC); c.AddRange(BitConverter.GetBytes(frame));   // sub rsp, frame
        for (var i = 0; i < stackArgs; i++)
        {
            B(0x48, 0x8B, 0x45, (byte)(48 + 8 * i));               // mov rax, [rbp + 48 + 8i]   (argument 5 + i)
            B(0x48, 0x89, 0x44, 0x24, (byte)(32 + 8 * i));         // mov [rsp + 32 + 8i], rax
        }
        B(0x48, 0xB8); Imm64(target);                              // mov rax, managed
        B(0xFF, 0xD0);                                             // call rax
        B(0x48, 0x89, 0x44, 0x24, (byte)local1);                   // mov [rsp + local1], rax
        B(0xB9); c.AddRange(BitConverter.GetBytes(slot));          // mov ecx, slot
        B(0x48, 0xB8); Imm64(tlsGet);                              // mov rax, TlsGetValue
        B(0xFF, 0xD0);                                             // call rax
        B(0x48, 0x85, 0xC0);                                       // test rax, rax
        var jz = c.Count; B(0x74, 0x00);                           // jz done
        B(0x48, 0x89, 0x44, 0x24, (byte)local2);                   // mov [rsp + local2], rax
        B(0xB9); c.AddRange(BitConverter.GetBytes(slot));          // mov ecx, slot
        B(0x31, 0xD2);                                             // xor edx, edx
        B(0x48, 0xB8); Imm64(tlsSet);                              // mov rax, TlsSetValue
        B(0xFF, 0xD0);                                             // call rax
        B(0x48, 0x8B, 0x44, 0x24, (byte)local2);                   // mov rax, [rsp + local2]
        B(0xFF, 0xC8);                                             // dec eax
        B(0x89, 0xC1);                                             // mov ecx, eax
        B(0x48, 0xB8); Imm64(setLastError);                        // mov rax, SetLastError
        B(0xFF, 0xD0);                                             // call rax
        c[jz + 1] = (byte)(c.Count - (jz + 2));
        B(0x48, 0x8B, 0x44, 0x24, (byte)local1);                   // done: mov rax, [rsp + local1]
        B(0xC9);                                                   // leave
        B(0xC3);                                                   // ret
        return c.ToArray();
    }
}
