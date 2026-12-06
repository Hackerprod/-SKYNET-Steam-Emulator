using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Client.Services;

/// <summary>
/// The modules of another process, as the injector needs them. Process.Modules from a 64-bit process lists only the 64-bit modules of a 32-bit (WOW64) target (7 of ~50, never kernel32.dll),
/// and throws while the target is still suspended before its loader ran; EnumProcessModulesEx(LIST_MODULES_ALL) sees every module, and answers ERROR_PARTIAL_COPY (299) until the loader has run.
/// </summary>
internal static class ModuleList
{
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, int cb, out int needed, uint filter);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int GetModuleFileNameExW(IntPtr h, IntPtr mod, StringBuilder name, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool IsWow64Process(IntPtr h, out bool wow);

    public const int ErrPartialCopy = 299;
    private const uint ProcessQueryInformation = 0x0400, ProcessVmRead = 0x0010, ListModulesAll = 3;

    /// <summary>True when the process is a 32-bit process on 64-bit Windows; null when it cannot be opened or queried (the caller must not guess: Process.Modules of a 64-bit launcher is blind to a 32-bit target).</summary>
    public static bool? IsWow64(int pid)
    {
        var h = OpenProcess(ProcessQueryInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try { return IsWow64Process(h, out var wow) ? wow : (bool?)null; }
        finally { CloseHandle(h); }
    }

    /// <summary>File names (without folder) of every module of the process, or null with <paramref name="error"/> set (299 = the loader has not run yet: ask again).</summary>
    public static List<string>? Names(int pid, out int error)
    {
        error = 0;
        var h = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (h == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return null; }
        try
        {
            var size = 1024;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var arr = new IntPtr[size];
                if (!EnumProcessModulesEx(h, arr, arr.Length * IntPtr.Size, out var needed, ListModulesAll)) { error = Marshal.GetLastWin32Error(); return null; }
                var n = needed / IntPtr.Size;
                if (n > arr.Length) { size = n + 64; continue; }
                var names = new List<string>(n);
                for (var i = 0; i < n; i++)
                {
                    var sb = new StringBuilder(520);
                    if (GetModuleFileNameExW(h, arr[i], sb, 520) > 0) { var p = sb.ToString(); var k = p.LastIndexOf('\\'); names.Add(k >= 0 ? p.Substring(k + 1) : p); }
                }
                return names;
            }
            error = ErrPartialCopy;
            return null;
        }
        finally { CloseHandle(h); }
    }
}
