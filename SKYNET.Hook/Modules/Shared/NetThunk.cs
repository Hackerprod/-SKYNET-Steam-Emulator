using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>
/// Hooks whose detours are managed code and that must hand a Win32/Winsock error back to the game (connect's WSAEWOULDBLOCK, send's WSAEWOULDBLOCK, ...).
/// A managed detour cannot: the CLR clears the thread's last error when the detour returns to native code (measured on Windows 10 and 11: a managed detour that called
/// WSASetLastError(10035) returns to its caller with last error 0, so a non-blocking connect looked like a failed connect, curl reported "Could not connect", and the relay
/// never got its preamble). So the hook points at a small native stub that forwards the arguments to the managed detour and, as the very last thing before returning, sets the
/// last error the detour left with <see cref="Error"/> (an unset value leaves the error alone). The stub keeps the arguments (up to 10, x64 only) and the result.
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
        var code = Build(n, target, _slot, GetProcAddress(k32, "TlsGetValue"), GetProcAddress(k32, "TlsSetValue"), GetProcAddress(k32, "SetLastError"));
        if (code.Length > StubSize) throw new InvalidOperationException("stub too long");
        Marshal.Copy(code, 0, stub, code.Length);
        return Marshal.GetDelegateForFunctionPointer<T>(stub);
    }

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
