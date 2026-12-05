using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

internal sealed class PlannedFile
{
    public PlannedFile(ManifestFile file, long localSize) { File = file; LocalSize = localSize; }
    public ManifestFile File { get; }
    /// <summary>Bytes of the current local file; -1 when it does not exist.</summary>
    public long LocalSize { get; }
}

internal sealed class UpdatePlan
{
    /// <summary>The files that differ, in manifest order (filled by both passes).</summary>
    public List<PlannedFile> ChangedList { get; } = new();
    public int Missing { get; set; }
    public int Different { get; set; }
    public int Compared { get; set; }
    /// <summary>Upper bound of what a download would take: whole files by size, or only the differing 1 MiB chunks after a full check.</summary>
    public long DownloadBytes { get; set; }
    public bool Hashed { get; set; }
    /// <summary>The plan came from the record of the last verified state (size and write time against fingerprints), not from reading the files.</summary>
    public bool ByRecord { get; set; }
    /// <summary>Files not read because the record vouches for them (the same size and write time as when they were verified, and the same content fingerprint as the server's).</summary>
    public int Trusted { get; set; }
    /// <summary>Files really read and hashed by this plan.</summary>
    public int Read { get; set; }
    /// <summary>Record plan only: files that cannot be judged without reading them (no row, or their size or write time is not what was recorded).</summary>
    public int Unverified { get; set; }
    /// <summary>Record plan only: of the unverified files, those whose recorded content is not the server's, so they most likely differ.</summary>
    public int ProbablyDiffers { get; set; }
    /// <summary>Record plan only: files unchanged since they were verified and equal to the server's.</summary>
    public int Unchanged { get; set; }
    /// <summary>When (clock ticks, taken before the read) each matched file was verified; <see cref="long.MaxValue"/> for a file vouched for by an earlier record. Decides which rows may be written.</summary>
    public Dictionary<string, long> VerifiedAt { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Length and last-write ticks of every file that matched when it was hashed (path -> stat); the Steam step looks at these again before it writes.</summary>
    public Dictionary<string, (long Size, long Ticks)> Matched { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Changed => Missing + Different;
}

/// <summary>
/// Chunk hashes of local files, kept for the life of one update run so that a replan does not read the same files again. An entry is used only while the
/// file's length and last-write time are exactly what they were when it was hashed; it is never written to disk. Limit: a tool that rewrites a file with
/// the same length and a preserved last-write time is not noticed (the Steam step has the same limit).
/// </summary>
internal sealed class HashCache
{
    private readonly Dictionary<string, (long Size, long Ticks, byte[] Chunks, long At)> _items = new(StringComparer.OrdinalIgnoreCase);

    public int Count { get { lock (_items) return _items.Count; } }

    public bool TryGet(string path, long size, long ticks, out byte[] chunks, out long verifiedAt)
    {
        lock (_items)
        {
            if (_items.TryGetValue(path, out var e) && e.Size == size && e.Ticks == ticks) { chunks = e.Chunks; verifiedAt = e.At; return true; }
        }
        chunks = null!;
        verifiedAt = 0;
        return false;
    }

    public void Store(string path, long size, long ticks, byte[] chunks, long verifiedAt) { lock (_items) _items[path] = (size, ticks, chunks, verifiedAt); }

    public void Remove(string path) { lock (_items) _items.Remove(path); }
}

/// <summary>Manifest against the local folder, read-only. The size pass is cheap; the hash pass reads every file and is cancelable.</summary>
internal static class UpdatePlanner
{
    /// <summary>How many files were really read and hashed by <see cref="PlanByHash"/> (the self-check compares it between runs).</summary>
    internal static int FilesHashed;

    /// <summary>Returns null when a manifest path does not resolve inside the root (the caller treats the manifest as invalid).</summary>
    public static UpdatePlan? PlanBySize(ClientManifest manifest, string root, CancellationToken ct)
    {
        var plan = new UpdatePlan();
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!ContentPathRules.TryResolve(root, file.Path, out var full)) return null;
            plan.Compared++;
            var size = LocalSize(full);
            if (size < 0) { plan.Missing++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); }
            else if (size != file.Size) { plan.Different++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); }
        }
        return plan;
    }

    /// <summary>The clock the verification times come from (the self-check replaces it).</summary>
    internal static Func<long> NowTicks = () => DateTime.UtcNow.Ticks;

    /// <summary>A row is written only for a file whose write time is at least this much older than the moment it was read (FAT keeps 2 s).</summary>
    internal const long RacyTicks = 3 * TimeSpan.TicksPerSecond;

    /// <summary>May a file verified at <paramref name="verifiedAt"/> with this write time be vouched for later? A write time near or after the read could hide a later write that keeps it.</summary>
    internal static bool Recordable(long mtimeTicks, long verifiedAt) => verifiedAt == long.MaxValue || mtimeTicks <= verifiedAt - RacyTicks;

    /// <summary>
    /// The hash pass. With a <paramref name="record"/>, a file whose size and write time are exactly what the record holds for it and whose recorded fingerprint is the
    /// server's is not read ("trusted"); everything else is read. <paramref name="decided"/> gets (trusted files, files, bytes that will be read) before reading starts.
    /// </summary>
    public static UpdatePlan? PlanByHash(ClientManifest manifest, string root, Action<long, long> progress, CancellationToken ct, HashCache? cache = null,
        IReadOnlyDictionary<string, InstallRecord.RecordRow>? record = null, Action<int, int, long>? decided = null)
    {
        var plan = new UpdatePlan { Hashed = true };
        var count = manifest.Files.Count;
        var fulls = new string[count];
        for (var i = 0; i < count; i++)
            if (!ContentPathRules.TryResolve(root, manifest.Files[i].Path, out fulls[i])) return null;

        var trusted = new bool[count];
        var trustedStat = new (long Size, long Ticks)[count];
        long total = manifest.TotalBytes;
        var trustedCount = 0;
        if (record != null)
        {
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = manifest.Files[i];
                if (!record.TryGetValue(file.Path, out var row) || row.Fp == null || !TryStat(fulls[i], out var sz, out var tk)) continue;
                if (sz != file.Size || row.Size != sz || row.Ticks != tk || !string.Equals(row.Fp, file.Fingerprint, StringComparison.OrdinalIgnoreCase)) continue;
                trusted[i] = true; trustedStat[i] = (sz, tk); trustedCount++; total -= file.Size;
            }
        }
        decided?.Invoke(trustedCount, count, total);

        long done = 0;
        for (var i = 0; i < count; i++)
        {
            var file = manifest.Files[i];
            var full = fulls[i];
            ct.ThrowIfCancellationRequested();
            plan.Compared++;
            if (trusted[i])
            {
                plan.Matched[file.Path] = trustedStat[i];
                plan.VerifiedAt[file.Path] = long.MaxValue;
                plan.Trusted++;
                continue;
            }
            var size = LocalSize(full);
            if (size < 0) { plan.Missing++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); done += file.Size; progress?.Invoke(done, total); continue; }

            byte[]? local = null;
            if (size == file.Size)
            {
                // a cache hit counts as hashed now, but the stamp recorded for the Steam step stays the one taken when it was really hashed
                if (cache != null && TryStat(full, out var curSize, out var curTicks) && cache.TryGet(file.Path, curSize, curTicks, out var cached, out var cachedAt))
                {
                    local = cached;
                    done += file.Size; progress?.Invoke(done, total);
                    if (SameBytes(local, file.Chunks)) { plan.Matched[file.Path] = (curSize, curTicks); plan.VerifiedAt[file.Path] = cachedAt; }
                }
                else
                {
                    try
                    {
                        System.Threading.Interlocked.Increment(ref FilesHashed);
                        plan.Read++;
                        var at = NowTicks();
                        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                        var stamp = File.GetLastWriteTimeUtc(full).Ticks;
                        local = ContentHasher.HashChunks(stream, size, n => { done += n; progress?.Invoke(done, total); }, () => ct.IsCancellationRequested);
                        // used (stored, stamped, recorded) only when the file did not change while it was read
                        var stable = TryStat(full, out var afterSize, out var afterTicks) && afterSize == size && afterTicks == stamp;
                        if (stable && SameBytes(local, file.Chunks)) { plan.Matched[file.Path] = (size, stamp); plan.VerifiedAt[file.Path] = at; }
                        if (cache != null && stable) cache.Store(file.Path, size, stamp, local, at);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception) { local = null; done += file.Size; }
                }
            }
            else done += file.Size;

            if (local != null && SameBytes(local, file.Chunks)) continue;
            plan.Different++;
            plan.ChangedList.Add(new PlannedFile(file, size));
            plan.DownloadBytes += local == null ? file.Size : DifferingBytes(file, local);
        }
        return plan;
    }

    /// <summary>
    /// The exact quick pass: no file is read. A file that still has the size and write time the record holds is judged by its recorded fingerprint against the
    /// server's (equal: same, different: changed). A file whose size or write time is not what was recorded, or that has no row, is counted as unverified
    /// (and as "probably differs" when its recorded content is not the server's). Excluded paths are skipped.
    /// </summary>
    public static UpdatePlan? PlanByRecord(ClientManifest manifest, string root, IReadOnlyDictionary<string, InstallRecord.RecordRow> record, CancellationToken ct)
    {
        var plan = new UpdatePlan { ByRecord = true };
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (ContentExclusions.IsExcluded(file.Path)) continue;
            if (!ContentPathRules.TryResolve(root, file.Path, out var full)) return null;
            plan.Compared++;
            if (!TryStat(full, out var size, out var ticks)) { plan.Missing++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, -1)); continue; }
            if (size != file.Size) { plan.Different++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); continue; }
            record.TryGetValue(file.Path, out var row);
            var sameFp = row.Fp != null && string.Equals(row.Fp, file.Fingerprint, StringComparison.OrdinalIgnoreCase);
            if (row.Fp != null && row.Size == size && row.Ticks == ticks)
            {
                if (sameFp) plan.Unchanged++;
                else { plan.Different++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); }
            }
            else
            {
                plan.Unverified++;
                if (row.Fp != null && !sameFp) plan.ProbablyDiffers++;
            }
        }
        return plan;
    }

    public static long DifferingBytes(ManifestFile file, byte[] local)
    {
        long bytes = 0;
        var count = ContentHasher.ChunkCount(file.Size);
        for (var i = 0; i < count; i++)
        {
            var same = i * ContentHasher.HashSize + ContentHasher.HashSize <= local.Length;
            for (var b = 0; same && b < ContentHasher.HashSize; b++) same = local[i * ContentHasher.HashSize + b] == file.Chunks[i * ContentHasher.HashSize + b];
            if (!same) bytes += Math.Min(ContentHasher.ChunkSize, file.Size - (long)i * ContentHasher.ChunkSize);
        }
        return bytes;
    }

    private static bool SameBytes(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static bool TryStat(string full, out long size, out long ticks)
    {
        size = 0; ticks = 0;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists) return false;
            size = info.Length; ticks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static long LocalSize(string full)
    {
        try
        {
            var info = new FileInfo(full);
            return info.Exists ? info.Length : -1;
        }
        catch (Exception) { return -1; }
    }
}
