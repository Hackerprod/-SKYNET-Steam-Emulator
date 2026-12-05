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
    /// <summary>Copies a file, replacing the target (the cross-drive backup of a file about to be swapped).</summary>
    void Copy(string from, string to);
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

    public virtual void Copy(string from, string to) => File.Copy(from, to, true);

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
    /// <summary>Spare room asked for on top of one file's need (the self-check lowers it to work with tiny fixtures).</summary>
    public static long PerFileSlack = 64L * 1024 * 1024;

    public static bool IsDiskFull(Exception ex)
    {
        var code = ex.HResult & 0xFFFF;
        return code == 112 || code == 39; // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
    }

    /// <summary>
    /// The need when each file's backup is kept on another drive: growth + the biggest file + margin. Used only when <see cref="Required"/> does not fit
    /// but this does and another local drive can hold the biggest backup (see <see cref="AltBackup"/>).
    /// </summary>
    public static long RequiredCross(UpdatePlan plan, long existingPartBytes, long minMargin)
    {
        // in the order the files are applied (steam.inf last): while file i is staged the earlier files have already grown or shrunk
        long growth = 0, peak = 0, changed = 0;
        foreach (var p in InApplyOrder(plan.ChangedList))
        {
            peak = Math.Max(peak, growth + p.File.Size);
            growth += p.File.Size - Math.Max(0, p.LocalSize);
            changed += p.File.Size;
        }
        return Math.Max(0, peak - existingPartBytes) + Margin(changed, minMargin);
    }

    /// <summary>The order the applier swaps files in: by path, game\dota\steam.inf last (a cut leaves an install that still reads as old).</summary>
    public static List<PlannedFile> InApplyOrder(IEnumerable<PlannedFile> files) => files
        .OrderBy(p => string.Equals(p.File.Path, "game/dota/steam.inf", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
        .ThenBy(p => p.File.Path, StringComparer.Ordinal).ToList();

    /// <summary>The biggest local file the update replaces: the largest backup the other drive must hold.</summary>
    public static long LargestLocal(UpdatePlan plan)
    {
        long largest = 0;
        foreach (var p in plan.ChangedList) largest = Math.Max(largest, p.LocalSize);
        return largest;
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

/// <summary>
/// Where per-file backups go when the game's drive is tight: a folder on another local drive (the user's temp folder first, then the root of
/// another fixed drive). The backup is a copy, restored with a move; <c>File.Replace</c> is never given a backup on another volume. Nothing is chosen
/// on the game's own drive, and the folder is removed when the run ends.
/// </summary>
internal static class AltBackup
{
    public static IEnumerable<string> DefaultCandidates()
    {
        yield return Path.GetTempPath();
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch (Exception) { yield break; }
        foreach (var d in drives)
        {
            bool ok;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady; } catch (Exception) { ok = false; }
            if (ok) yield return Path.Combine(d.RootDirectory.FullName, "SKYNET-update-tmp");
        }
    }

    public static string? Find(string root, long needed, IUpdateFileOps ops, IEnumerable<string>? candidates = null)
    {
        string gameDrive;
        try { gameDrive = Path.GetPathRoot(Path.GetFullPath(root)) ?? ""; } catch (Exception) { return null; }
        string? best = null; long bestFree = -1;
        foreach (var c in candidates ?? DefaultCandidates())
        {
            try
            {
                var full = Path.GetFullPath(c);
                var drive = Path.GetPathRoot(full) ?? "";
                if (drive.Length == 0 || string.Equals(drive, gameDrive, StringComparison.OrdinalIgnoreCase) || drive.StartsWith(@"\\", StringComparison.Ordinal)) continue;
                var free = ops.FreeSpace(full);
                if (free < needed || free <= bestFree) continue;
                best = full; bestFree = free;
            }
            catch (Exception) { }
        }
        if (best == null) return null;
        try
        {
            var id = (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(root));
            var dir = Path.Combine(best, "skynet-update-backup", id.ToString("x8"));
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch (Exception) { return null; }
    }
}
