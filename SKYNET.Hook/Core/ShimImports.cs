using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>The functions steam_api64.dll imports that the shim answers itself (everything else of kernel32/advapi32/shell32 stays real).</summary>
internal enum ShimFn
{
    None = -1,
    LoadLibraryExW, LoadLibraryExA, LoadLibraryW, LoadLibraryA,
    GetModuleHandleA, GetModuleHandleW, GetModuleHandleExW, GetModuleHandleExA,
    GetProcAddress, FreeLibrary, GetModuleFileNameW, GetModuleFileNameA,
    GetFileAttributesW, GetFileAttributesExW,
    RegOpenKeyExW, RegQueryValueExW, RegCloseKey, ShellExecuteW,
    Count
}

/// <summary>One import of a PE image: where its IAT slot is and what it currently holds.</summary>
internal sealed class ImportEntry
{
    public string Dll = "", Name = "";
    public ShimFn Fn = ShimFn.None;
    public bool Interest;            // printed by `iat` (the patched set plus OpenProcess/GetExitCodeProcess/CloseHandle)
    public IntPtr Slot;              // address of the 8-byte IAT slot (inside the image the walker was given)
    public long Value;               // slot content when read
    public long Rva;                 // slot RVA
}

/// <summary>
/// PE import-table walker for steam_api64.dll plus the IAT patcher (ShimImports.Attach): the only process modification of the shim is
/// the IAT slots of steam_api64.dll that point to the 14 kernel32/advapi32/shell32 functions below. This class touches no code of any system DLL.
/// </summary>
internal static unsafe partial class ShimImports
{
    private static readonly string[] FnNames =
    {
        "LoadLibraryExW", "LoadLibraryExA", "LoadLibraryW", "LoadLibraryA",
        "GetModuleHandleA", "GetModuleHandleW", "GetModuleHandleExW", "GetModuleHandleExA",
        "GetProcAddress", "FreeLibrary", "GetModuleFileNameW", "GetModuleFileNameA",
        "GetFileAttributesW", "GetFileAttributesExW",
        "RegOpenKeyExW", "RegQueryValueExW", "RegCloseKey", "ShellExecuteW",
    };
    private static readonly string[] InterestOnly = { "OpenProcess", "GetExitCodeProcess", "CloseHandle" };

    private static ShimFn Lookup(string name)
    {
        for (var i = 0; i < FnNames.Length; i++) if (string.Equals(FnNames[i], name, StringComparison.Ordinal)) return (ShimFn)i;
        return ShimFn.None;
    }

    /// <summary>The DLL names the patched functions are imported from (also through API sets, in case a future SDK imports that way).</summary>
    private static bool DllMatches(string dllLower) =>
        dllLower == "kernel32.dll" || dllLower == "kernelbase.dll" || dllLower == "advapi32.dll" || dllLower == "shell32.dll"
        || dllLower.StartsWith("api-ms-win-core-", StringComparison.Ordinal) || dllLower.StartsWith("ext-ms-win-", StringComparison.Ordinal);

    private static string Ascii(byte* p, int max = 260)
    {
        var n = 0; while (n < max && p[n] != 0) n++;
        return Encoding.ASCII.GetString(p, n);
    }

    /// <summary>
    /// Parses the import directory of a PE32+ image whose sections are laid out at their RVAs (a loaded module, or a file expanded by
    /// SkynetHookCheck `iat`). Returns null with <paramref name="err"/> when the image is not an x64 PE.
    /// </summary>
    public static List<ImportEntry>? Parse(IntPtr module, out string err, List<string>? warn = null)
    {
        if (Abi.Is32) return Parse32(module, out err, warn);
        err = "";
        var b = (byte*)module;
        if (b == null || *(ushort*)b != 0x5A4D) { err = "no MZ"; return null; }
        var lfanew = *(int*)(b + 0x3C);
        if (lfanew < 0x40 || lfanew > 0x1000) { err = "bad e_lfanew"; return null; }
        var pe = b + lfanew;
        if (*(uint*)pe != 0x00004550) { err = "no PE signature"; return null; }
        if (*(ushort*)(pe + 4) != 0x8664) { err = "not x64"; return null; }
        var opt = pe + 24;
        if (*(ushort*)opt != 0x20B) { err = "not PE32+"; return null; }
        var sizeOfImage = *(uint*)(opt + 56);
        if (sizeOfImage < 0x1000 || (uint)lfanew + 24 + 112 + 8 * 14 > sizeOfImage) { err = "bad SizeOfImage"; return null; }
        if (*(uint*)(opt + 108) < 14) { err = "fewer than 14 data directories"; return null; }
        var dirs = opt + 112;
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
            var intp = (ulong*)(b + intRva); var iat = (long*)(b + ft);
            for (var i = 0; ; i++)
            {
                if (i > 16384 || (ulong)intRva + 8UL * (ulong)(i + 1) > sizeOfImage || (ulong)ft + 8UL * (ulong)(i + 1) > sizeOfImage) { err = "import table runs outside the image"; return null; }
                if (intp[i] == 0) break;
                var v = intp[i];
                if ((v & 0x8000000000000000UL) != 0) continue;   // by ordinal: never one of ours
                var hn = (uint)v;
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

    /// <summary>True when the module's export name table contains <paramref name="export"/>.</summary>
    public static bool HasExport(IntPtr module, string export)
    {
        if (Abi.Is32) return HasExport32(module, export);
        var b = (byte*)module;
        if (b == null || *(ushort*)b != 0x5A4D) return false;
        var lfanew = *(int*)(b + 0x3C);
        if (lfanew < 0x40 || lfanew > 0x1000) return false;
        var pe = b + lfanew;
        if (*(uint*)pe != 0x00004550 || *(ushort*)(pe + 24) != 0x20B) return false;
        var size = *(uint*)(pe + 24 + 56);
        var dirs = pe + 24 + 112;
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

    /// <summary>The text `SkynetHookCheck iat` and the log print for one image: patched set first, then the three unpatched imports of interest.</summary>
    public static List<string> Describe(List<ImportEntry> list, List<string> warn)
    {
        var lines = new List<string>();
        foreach (var e in list.Where(x => x.Interest)) lines.Add((e.Fn != ShimFn.None ? "PATCH " : "real  ") + e.Dll + "!" + e.Name + " slot=rva 0x" + e.Rva.ToString("X") + " value=0x" + e.Value.ToString("X"));
        lines.AddRange(warn);
        return lines;
    }

    public static int PatchedCount(List<ImportEntry> list) => list.Count(e => e.Fn != ShimFn.None);
}
