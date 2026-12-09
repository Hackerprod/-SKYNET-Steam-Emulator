namespace SKYNET.Client.Diag;

/// <summary>
/// The opt-in memory dump of a hung game (second checkbox, default off). Local only, never uploaded (a dump can hold secrets). Counted APART from the bundle rule: at most ONE dump per game
/// (`diagnostics\dumps\&lt;gameId&gt;\hang.dmp`; a new one replaces the old; deleted with the game), 64 MB cap. MiniDumpWriteDump cannot enforce a cap while it writes, so the dump is skipped when the
/// target drive has under 256 MB free and deleted right after writing when it is over the cap. Needs PROCESS_QUERY_INFORMATION|PROCESS_VM_READ: fine for a non-elevated game of the same user,
/// access denied (dump skipped, noted) for an elevated one.
/// </summary>
public static class DiagDump
{
    public const long CapBytes = 64L * 1024 * 1024;
    public const long MinFreeBytes = 256L * 1024 * 1024;

    /// <summary>Self-check seams.</summary>
    public static long CapOverride = -1;
    public static Func<string, long>? FreeBytesProbe;
    public static Func<int, string, int>? WriterOverride;

    /// <summary>
    /// The dump folder of a game: <c>&lt;diagnostics&gt;\dumps\&lt;gameId&gt;</c>, or null when the id is not a plain folder name. An id is accepted only when the resolved folder sits
    /// directly in the dumps folder AND its name equals the id (ordinal), which rejects empty or over-long (255) ids, ".", "..", rooted or separated ids, alternate streams, and ids that Windows would
    /// normalise to another name (a trailing dot or space). Every dump path goes through here, so no id can reach a folder outside <c>dumps</c> or another game's dump.
    /// </summary>
    public static string? FolderFor(string? gameId)
    {
        if (gameId == null || gameId.Length == 0 || gameId.Length > 255 || gameId == "." || gameId == ".." || gameId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        try
        {
            var dumps = Path.GetFullPath(Path.Combine(DiagBundles.RootDir, DiagBundles.DumpFolder)).TrimEnd('\\', '/');
            var full = Path.GetFullPath(Path.Combine(dumps, gameId));
            var parent = Path.GetDirectoryName(full);
            if (parent == null || !string.Equals(parent.TrimEnd('\\', '/'), dumps, StringComparison.OrdinalIgnoreCase)) return null;
            return string.Equals(Path.GetFileName(full), gameId, StringComparison.Ordinal) ? full : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The dump file of a game, or null for an id <see cref="FolderFor"/> rejects.</summary>
    public static string? PathFor(string? gameId) => FolderFor(gameId) is { } folder ? Path.Combine(folder, "hang.dmp") : null;

    /// <summary>Writes the dump; returns the note that goes into the bundle (what happened, in a few words).</summary>
    public static string Write(int pid, string gameId)
    {
        var final = PathFor(gameId);
        if (final == null) return "skipped, invalid game id";
        var dir = Path.GetDirectoryName(final)!;
        Directory.CreateDirectory(dir);
        long free;
        try { free = FreeBytesProbe != null ? FreeBytesProbe(dir) : new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { free = long.MaxValue; }
        if (free < MinFreeBytes) return "skipped, under 256 MB free on the target drive";
        var tmp = final + ".tmp";
        var err = WriterOverride != null ? WriterOverride(pid, tmp) : DiagNative.WriteDump(pid, tmp);
        if (err != 0)
        {
            try { File.Delete(tmp); } catch { }
            return err == 5 ? "skipped, access denied (the game runs elevated)" : "failed, Win32 error " + err;
        }
        var cap = CapOverride >= 0 ? CapOverride : CapBytes;
        var size = new FileInfo(tmp).Length;
        if (size > cap)
        {
            try { File.Delete(tmp); } catch { }
            return "deleted, " + size / (1024 * 1024) + " MB is over the " + cap / (1024 * 1024) + " MB cap";
        }
        if (File.Exists(final)) File.Delete(final);
        File.Move(tmp, final);
        return "saved " + (size / 1024) + " KB, local only: " + final;
    }

    public static void DeleteFor(string gameId)
    {
        try { var d = FolderFor(gameId); if (d != null && Directory.Exists(d)) Directory.Delete(d, true); } catch { }
    }
}
