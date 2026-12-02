using System.Runtime.InteropServices;

namespace SKYNET.Client.Services;

/// <summary>
/// Removes the "downloaded from the internet" mark (the Zone.Identifier alternate data stream) Windows puts on files extracted from a downloaded archive.
/// A launcher folder with that mark makes the injection of the hook fail with EasyHook Code 15, so the launcher clears it from its own files before injecting.
/// </summary>
internal static class FileUnblocker
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteFileW(string path);

    /// <summary>Clears the mark from every file directly inside <paramref name="folder"/>; a file without the mark or one that cannot be changed is skipped.</summary>
    public static void UnblockFolder(string folder)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
                DeleteFileW(file + ":Zone.Identifier");
        }
        catch { }
    }
}
