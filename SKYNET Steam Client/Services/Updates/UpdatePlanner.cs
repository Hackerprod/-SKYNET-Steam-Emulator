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
    private readonly Dictionary<string, (long Size, long Ticks, byte[] Chunks)> _items = new(StringComparer.OrdinalIgnoreCase);

    public int Count { get { lock (_items) return _items.Count; } }

    public bool TryGet(string path, long size, long ticks, out byte[] chunks)
    {
        lock (_items)
        {
            if (_items.TryGetValue(path, out var e) && e.Size == size && e.Ticks == ticks) { chunks = e.Chunks; return true; }
        }
        chunks = null!;
        return false;
    }

    public void Store(string path, long size, long ticks, byte[] chunks) { lock (_items) _items[path] = (size, ticks, chunks); }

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

    public static UpdatePlan? PlanByHash(ClientManifest manifest, string root, Action<long, long> progress, CancellationToken ct, HashCache? cache = null)
    {
        var plan = new UpdatePlan { Hashed = true };
        long total = manifest.TotalBytes, done = 0;
        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!ContentPathRules.TryResolve(root, file.Path, out var full)) return null;
            plan.Compared++;
            var size = LocalSize(full);
            if (size < 0) { plan.Missing++; plan.DownloadBytes += file.Size; plan.ChangedList.Add(new PlannedFile(file, size)); done += file.Size; progress?.Invoke(done, total); continue; }

            byte[]? local = null;
            if (size == file.Size)
            {
                // a cache hit counts as hashed now, but the stamp recorded for the Steam step stays the one taken when it was really hashed
                if (cache != null && TryStat(full, out var curSize, out var curTicks) && cache.TryGet(file.Path, curSize, curTicks, out var cached))
                {
                    local = cached;
                    done += file.Size; progress?.Invoke(done, total);
                    if (SameBytes(local, file.Chunks)) plan.Matched[file.Path] = (curSize, curTicks);
                }
                else
                {
                    try
                    {
                        System.Threading.Interlocked.Increment(ref FilesHashed);
                        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                        var stamp = File.GetLastWriteTimeUtc(full).Ticks;
                        local = ContentHasher.HashChunks(stream, size, n => { done += n; progress?.Invoke(done, total); }, () => ct.IsCancellationRequested);
                        if (SameBytes(local, file.Chunks)) plan.Matched[file.Path] = (size, stamp);
                        // stored only when the file did not change while it was read
                        if (cache != null && TryStat(full, out var afterSize, out var afterTicks) && afterSize == size && afterTicks == stamp) cache.Store(file.Path, size, stamp, local);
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
