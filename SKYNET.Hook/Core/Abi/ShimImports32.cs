using System.Runtime.InteropServices;

namespace SKYNET.Hook;

/// <summary>The PE32 (32-bit) side of the import walker: 4-byte IAT slots, 32-bit ordinal flag, optional header at a different layout. Also callable from the x64 process on an expanded file image.</summary>
internal static unsafe partial class ShimImports
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemInfo32 { public uint Base, AllocBase, AllocProt, Size, State, Protect, Type; }

    [DllImport("kernel32.dll", EntryPoint = "VirtualQuery")] private static extern UIntPtr VirtualQuery32(IntPtr addr, out MemInfo32 info, UIntPtr size);

    /// <summary>The memory region that contains <paramref name="addr"/>: its base, size and protection (MEMORY_BASIC_INFORMATION of the running process's bitness).</summary>
    private static bool QueryRegion(IntPtr addr, out long baseAddr, out long size, out uint protect)
    {
        baseAddr = size = 0; protect = 0;
        if (Abi.Is32)
        {
            if (VirtualQuery32(addr, out var m, (UIntPtr)(uint)Marshal.SizeOf(typeof(MemInfo32))) == UIntPtr.Zero) return false;
            baseAddr = m.Base; size = m.Size; protect = m.Protect; return true;
        }
        if (K.VirtualQuery(addr, out var mi, (UIntPtr)Marshal.SizeOf(typeof(MemInfo))) == UIntPtr.Zero) return false;
        baseAddr = (long)mi.Base; size = (long)mi.Size; protect = mi.Protect; return true;
    }

    /// <summary>
    /// Parses the import directory of a PE32 image whose sections are laid out at their RVAs (a loaded module, or a file expanded by the check). Returns null with <paramref name="err"/> when the image is not an x86 PE.
    /// </summary>
    public static List<ImportEntry>? Parse32(IntPtr module, out string err, List<string>? warn = null)
    {
        err = "";
        var b = (byte*)module;
        if (b == null || *(ushort*)b != 0x5A4D) { err = "no MZ"; return null; }
        var lfanew = *(int*)(b + 0x3C);
        if (lfanew < 0x40 || lfanew > 0x1000) { err = "bad e_lfanew"; return null; }
        var pe = b + lfanew;
        if (*(uint*)pe != 0x00004550) { err = "no PE signature"; return null; }
        if (*(ushort*)(pe + 4) != 0x14C) { err = "not x86"; return null; }
        var opt = pe + 24;
        if (*(ushort*)opt != 0x10B) { err = "not PE32"; return null; }
        var sizeOfImage = *(uint*)(opt + 56);
        if (sizeOfImage < 0x1000 || (uint)lfanew + 24 + 96 + 8 * 14 > sizeOfImage) { err = "bad SizeOfImage"; return null; }
        if (*(uint*)(opt + 92) < 14) { err = "fewer than 14 data directories"; return null; }
        var dirs = opt + 96;
        var impRva = *(uint*)(dirs + 8);
        var delayRva = *(uint*)(dirs + 8 * 13);
        var list = new List<ImportEntry>();
        if (delayRva != 0) warn?.Add(DiagMarkers.ShimWarn + " delay-import directory present (rva 0x" + delayRva.ToString("X") + "): not walked");
        if (impRva == 0) return list;
        if (impRva >= sizeOfImage) { err = "import directory outside the image"; return null; }
        for (var di = 0; ; di++)
        {
            var dOff = (ulong)impRva + (ulong)di * 20;
            if (di > 4096 || dOff + 20 > sizeOfImage) { err = "import directory not terminated inside the image"; return null; }
            var d = b + dOff;
            var oft = *(uint*)d; var nameRva = *(uint*)(d + 12); var ft = *(uint*)(d + 16);
            if (nameRva == 0 && ft == 0) break;
            if (nameRva == 0 || nameRva >= sizeOfImage || ft == 0 || ft >= sizeOfImage || oft >= sizeOfImage) { err = "bad import descriptor"; return null; }
            var dll = Ascii(b + nameRva, (int)Math.Min(260u, sizeOfImage - nameRva)); var dllLower = dll.ToLowerInvariant();
            var match = DllMatches(dllLower);
            var intRva = oft != 0 ? oft : ft;
            var intp = (uint*)(b + intRva); var iat = (uint*)(b + ft);
            for (var i = 0; ; i++)
            {
                if (i > 16384 || (ulong)intRva + 4UL * (ulong)(i + 1) > sizeOfImage || (ulong)ft + 4UL * (ulong)(i + 1) > sizeOfImage) { err = "import table runs outside the image"; return null; }
                if (intp[i] == 0) break;
                var v = intp[i];
                if ((v & 0x80000000u) != 0) continue;   // by ordinal: never one of ours
                var hn = v;
                if (hn == 0 || hn + 2 >= sizeOfImage) { err = "bad hint/name"; return null; }
                var name = Ascii(b + hn + 2, (int)Math.Min(260u, sizeOfImage - hn - 2));
                var e = new ImportEntry { Dll = dll, Name = name, Slot = (IntPtr)(iat + i), Value = iat[i], Rva = (long)((byte*)(iat + i) - b) };
                if (match)
                {
                    e.Fn = Lookup(name);
                    e.Interest = e.Fn != ShimFn.None || Array.IndexOf(InterestOnly, name) >= 0;
                    if (e.Fn == ShimFn.None && warn != null && (name.StartsWith("Reg", StringComparison.Ordinal) || name.StartsWith("Nt", StringComparison.Ordinal) || name.StartsWith("Zw", StringComparison.Ordinal)))
                        warn.Add(DiagMarkers.ShimWarn + " unhandled import " + dll + "!" + name);
                }
                list.Add(e);
            }
        }
        return list;
    }

    /// <summary>PE32 twin of HasExport.</summary>
    public static bool HasExport32(IntPtr module, string export)
    {
        var b = (byte*)module;
        if (b == null || *(ushort*)b != 0x5A4D) return false;
        var lfanew = *(int*)(b + 0x3C);
        if (lfanew < 0x40 || lfanew > 0x1000) return false;
        var pe = b + lfanew;
        if (*(uint*)pe != 0x00004550 || *(ushort*)(pe + 24) != 0x10B) return false;
        var size = *(uint*)(pe + 24 + 56);
        var dirs = pe + 24 + 96;
        var rva = *(uint*)dirs; if (rva == 0 || (ulong)rva + 40 > size) return false;
        var ed = b + rva;
        var n = *(uint*)(ed + 24); var namesRva = *(uint*)(ed + 32);
        if (n > 65535 || (ulong)namesRva + 4UL * n > size) return false;
        var names = (uint*)(b + namesRva);
        for (uint i = 0; i < n; i++)
        {
            if (names[i] == 0 || names[i] >= size) continue;
            if (string.Equals(Ascii(b + names[i], (int)Math.Min(260u, size - names[i])), export, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
