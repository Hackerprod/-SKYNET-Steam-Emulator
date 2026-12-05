using System.Runtime.InteropServices;

namespace SKYNET.Client.Services.Updates;

/// <summary>The file-system calls the applier makes that can fail for outside reasons; the self-check replaces them to inject full disks, locks and antivirus.</summary>
internal interface IUpdateFileOps
{
    long FreeSpace(string path);
    /// <summary>Creates or opens a staging file exclusively and gives it the final length (fails early when it does not fit).</summary>
    FileStream OpenPart(string path, long length);
    void Write(FileStream part, long offset, byte[] buffer, int count);
    /// <summary>Opens the destination for exclusive read/write and closes it: throws while anything else holds it.</summary>
    void ProbeExclusive(string dest);
    void Replace(string part, string dest, string backup);
    void Move(string from, string to);
    void Delete(string path);
}

internal class RealFileOps : IUpdateFileOps
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

    public virtual long FreeSpace(string path)
    {
        var dir = path;
        while (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
        if (string.IsNullOrEmpty(dir)) return 0;
        return GetDiskFreeSpaceEx(dir, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : 0;
    }

    public virtual FileStream OpenPart(string path, long length)
    {
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16);
        try
        {
            if (fs.Length != length) fs.SetLength(length);
            return fs;
        }
        catch (Exception) { fs.Dispose(); throw; }
    }

    public virtual void Write(FileStream part, long offset, byte[] buffer, int count)
    {
        part.Seek(offset, SeekOrigin.Begin);
        part.Write(buffer, 0, count);
    }

    public virtual void ProbeExclusive(string dest)
    {
        if (!File.Exists(dest)) return;
        using (new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    public virtual void Replace(string part, string dest, string backup) => File.Replace(part, dest, backup, true);

    public virtual void Move(string from, string to) => File.Move(from, to);

    public virtual void Delete(string path)
    {
        try { File.SetAttributes(path, FileAttributes.Normal); } catch (Exception) { }
        File.Delete(path);
    }
}

/// <summary>Space arithmetic of an update: growth + twice the biggest changed file + a margin.</summary>
internal static class DiskSpace
{
    public const long DefaultMinMargin = 512L * 1024 * 1024;
    public const long PerFileSlack = 64L * 1024 * 1024;

    public static bool IsDiskFull(Exception ex)
    {
        var code = ex.HResult & 0xFFFF;
        return code == 112 || code == 39; // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
    }

    public static long Margin(long changedBytes, long minMargin) => Math.Max(minMargin, changedBytes / 50);

    /// <summary>Free space the whole update needs on top of what staging files already occupy.</summary>
    public static long Required(UpdatePlan plan, long existingPartBytes, long minMargin)
    {
        long growth = 0, largest = 0, changed = 0;
        foreach (var p in plan.ChangedList)
        {
            growth += p.File.Size - Math.Max(0, p.LocalSize);
            largest = Math.Max(largest, p.File.Size);
            changed += p.File.Size;
        }
        var need = Math.Max(0, growth) + 2 * largest - existingPartBytes;
        return Math.Max(0, need) + Margin(changed, minMargin);
    }
}
