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
/// PE import-table walker for steam_api64.dll (S1a) plus the IAT patcher (S1b, ShimImports.Attach): the only process modification of the shim is
/// the IAT slots of steam_api64.dll that point to the 14 kernel32/advapi32/shell32 functions below. No code of any system DLL is touched.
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

    public static string NameOf(ShimFn f) => f >= 0 && f < ShimFn.Count ? FnNames[(int)f] : "?";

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
        err = "";
        var b = (byte*)module;
        if (b == null || *(ushort*)b != 0x5A4D) { err = "no MZ"; return null; }
        var pe = b + *(int*)(b + 0x3C);
        if (*(uint*)pe != 0x00004550) { err = "no PE signature"; return null; }
        if (*(ushort*)(pe + 4) != 0x8664) { err = "not x64"; return null; }
        var opt = pe + 24;
        if (*(ushort*)opt != 0x20B) { err = "not PE32+"; return null; }
        var sizeOfImage = *(uint*)(opt + 56);
        var dirs = opt + 112;
        var impRva = *(uint*)(dirs + 8); var impSize = *(uint*)(dirs + 12);
        var delayRva = *(uint*)(dirs + 8 * 13);
        var list = new List<ImportEntry>();
        if (delayRva != 0) warn?.Add("SHIM-WARN delay-import directory present (rva 0x" + delayRva.ToString("X") + "): not walked");
        if (impRva == 0) return list;
        if (impRva >= sizeOfImage) { err = "import directory outside the image"; return null; }
        for (var d = b + impRva; ; d += 20)
        {
            var oft = *(uint*)d; var nameRva = *(uint*)(d + 12); var ft = *(uint*)(d + 16);
            if (nameRva == 0 && ft == 0) break;
            if (nameRva == 0 || nameRva >= sizeOfImage || ft == 0 || ft >= sizeOfImage) { err = "bad import descriptor"; return null; }
            var dll = Ascii(b + nameRva); var dllLower = dll.ToLowerInvariant();
            var match = DllMatches(dllLower);
            var intp = (ulong*)(b + (oft != 0 ? oft : ft)); var iat = (long*)(b + ft);
            for (var i = 0; intp[i] != 0; i++)
            {
                var v = intp[i];
                if ((v & 0x8000000000000000UL) != 0) continue;   // by ordinal: never one of ours
                var hn = (uint)v;
                if (hn == 0 || hn + 2 >= sizeOfImage) { err = "bad hint/name"; return null; }
                var name = Ascii(b + hn + 2);
                var e = new ImportEntry { Dll = dll, Name = name, Slot = (IntPtr)(iat + i), Value = iat[i], Rva = (long)((byte*)(iat + i) - b) };
                if (match)
                {
                    e.Fn = Lookup(name);
                    e.Interest = e.Fn != ShimFn.None || Array.IndexOf(InterestOnly, name) >= 0;
                    if (e.Fn == ShimFn.None && warn != null && (name.StartsWith("Reg", StringComparison.Ordinal) || name.StartsWith("Nt", StringComparison.Ordinal) || name.StartsWith("Zw", StringComparison.Ordinal)))
                        warn.Add("SHIM-WARN unhandled import " + dll + "!" + name);
                }
                list.Add(e);
            }
        }
        return list;
    }

    /// <summary>True when the module's export name table contains <paramref name="export"/>.</summary>
    public static bool HasExport(IntPtr module, string export)
    {
        var b = (byte*)module;
        var pe = b + *(int*)(b + 0x3C);
        var dirs = pe + 24 + 112;
        var rva = *(uint*)dirs; if (rva == 0) return false;
        var ed = b + rva;
        var n = *(uint*)(ed + 24); var names = (uint*)(b + *(uint*)(ed + 32));
        for (uint i = 0; i < n; i++) if (string.Equals(Ascii(b + names[i]), export, StringComparison.Ordinal)) return true;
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
