using System.Runtime.InteropServices;
using System.Text;

namespace SKYNET.Client.Services;

/// <summary>
/// EasyHook fails with STATUS_INTERNAL_ERROR (Code 15) when a path it uses is in 8.3 short form
/// (for example a %TEMP% like C:\Users\NAME~1\AppData\Local\Temp). Every path handed to it goes through <see cref="Normalize"/>.
/// </summary>
internal static class LongPath
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string shortPath, StringBuilder longPath, int bufferLength);

    /// <summary>Returns the long form of an existing file or folder path; any other path is returned as given.</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        try
        {
            var sb = new StringBuilder(path.Length + 260);
            var n = GetLongPathName(path, sb, sb.Capacity);
            if (n > sb.Capacity)
            {
                sb = new StringBuilder(n + 1);
                n = GetLongPathName(path, sb, sb.Capacity);
            }
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }
        catch { return path; }
    }

    /// <summary>Long form of a folder that may not exist yet: creates it first.</summary>
    public static string NormalizeFolder(string path)
    {
        try { Directory.CreateDirectory(path); } catch { }
        return Normalize(path);
    }
}
