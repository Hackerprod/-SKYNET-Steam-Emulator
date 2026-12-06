using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Hook;

/// <summary>Lists the modules of a process with EnumProcessModulesEx(LIST_MODULES_ALL) (the only call that sees 32-bit modules from a 64-bit process); retries on ERROR_PARTIAL_COPY (299) and when the buffer was too small.</summary>
internal static class ModuleScan
{
    [DllImport("psapi.dll", SetLastError = true)] private static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] mods, int cb, out int needed, uint filter);
    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int GetModuleFileNameExW(IntPtr h, IntPtr mod, StringBuilder name, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    public const uint ListModulesAll = 3;
    private const int ErrPartialCopy = 299;

    /// <summary>Module handles of a process (the current process when <paramref name="hProcess"/> is zero). Empty with <paramref name="err"/> set when the call kept failing.</summary>
    public static List<IntPtr> List(IntPtr hProcess, out int err, int retries = 20)
    {
        err = 0;
        var h = hProcess == IntPtr.Zero ? GetCurrentProcess() : hProcess;
        var size = 512;
        for (var attempt = 0; attempt < retries; attempt++)
        {
            var arr = new IntPtr[size];
            if (EnumProcessModulesEx(h, arr, arr.Length * IntPtr.Size, out var needed, ListModulesAll))
            {
                var n = needed / IntPtr.Size;
                if (n <= arr.Length) { var r = new List<IntPtr>(n); for (var i = 0; i < n; i++) r.Add(arr[i]); err = 0; return r; }
                size = n + 64; continue;                       // the module list grew between the two calls
            }
            err = Marshal.GetLastWin32Error();
            if (err != ErrPartialCopy) break;
            System.Threading.Thread.Sleep(10);                 // a process that is loading modules: the list is read again
        }
        return new List<IntPtr>();
    }

    public static string FileName(IntPtr hProcess, IntPtr module)
    {
        var sb = new StringBuilder(520);
        return GetModuleFileNameExW(hProcess == IntPtr.Zero ? GetCurrentProcess() : hProcess, module, sb, 520) > 0 ? sb.ToString() : "";
    }
}
