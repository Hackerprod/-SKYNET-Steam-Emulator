using System.Security.Cryptography;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

public sealed class ContentIndexException : Exception
{
    public ContentIndexException(string message) : base(message) { }
}

/// <summary>What the indexer reports while it runs. Counts only: no absolute paths.</summary>
public sealed record ContentIndexProgress(string Stage, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, long ReusedBytes = 0, long ReadBytes = 0);

/// <summary>
/// Walks a game folder and builds a manifest. Pure with respect to the service: it knows the root, the exclusions, the previous manifest
/// (a cache keyed by path, size and mtime), a progress sink and a cancel flag. Reparse points are never followed; names the shared path
/// rules refuse are skipped. A reader thread feeds 4 MiB blocks to the hasher (the disk is the limit), and archives of the game's VPK directory reuse the hashes of chunks whose checksum did not change. Each file is stamped before and after reading, and a file
/// that changed meanwhile is read once more before the index gives up on it.
/// </summary>
public static class ContentIndexer
{
    private sealed record Candidate(string Rel, string Full, long Size, long Mtime);

    /// <summary>
    /// Reused and Hashed count files. BytesHashed is what the hashing read from the disk; ReusedBytes what was taken from the VPK checksums
    /// without reading; ReadBytes everything read (hashing, spot-check, the VPK directory). Cache is the VPK cache to store once this index is
    /// published (null: leave the stored one alone). Note names why the VPK checksums were not used when they could have been.
    /// </summary>
    public sealed record Result(ContentManifest Manifest, int Reused, int Hashed, long BytesHashed, int SkippedUnsafe,
        long ReusedBytes = 0, long ReadBytes = 0, VpkCache? Cache = null, string Note = "");

    public const string NoteDirectory = "directory";
    public const string NoteSpotCheck = "spot";

    private const string VpkDirRel = "game/dota/pak01_dir.vpk";
    private static readonly System.Text.RegularExpressions.Regex ArchiveName = new(@"^game/dota/pak01_(\d{3,5})\.vpk$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The spot-check re-reads 1% of the reused chunks, between a floor and a ceiling (a chunk is 1 MiB).</summary>
    internal static int SpotMin = 16;
    internal static int SpotMax = 256;

    private sealed class Plan
    {
        public long Size;
        public bool[] Reuse = Array.Empty<bool>();
        public byte[] Sha = Array.Empty<byte>();
        public byte[] Md5 = Array.Empty<byte>();
        public int Count;
    }

    public static Result Run(uint appId, string root, ContentManifest? previous, Func<(string BuildId, uint ClientVersion, string VersionDate)> version,
        Action<ContentIndexProgress> progress, Func<bool> cancelled, DateTime? now = null, VpkCache? vpkCache = null)
    {
        var candidates = Walk(root, out var skipped, progress, cancelled);
        var cache = previous?.ByPath;
        bool Unchanged(Candidate c, out ContentFile old)
        {
            old = null!;
            return cache != null && cache.TryGetValue(c.Rel, out old!) && old.Size == c.Size && old.MtimeTicks == c.Mtime;
        }

        long toHash = 0;
        foreach (var c in candidates)
        {
            if (!Unchanged(c, out _))
            {
                toHash += c.Size;
            }
        }

        var files = new List<ContentFile>(candidates.Count);
        var reused = 0;
        var hashed = 0;
        long bytesDone = 0;
        long bytesHashed = 0;
        long reusedBytes = 0;
        long readBytes = 0;
        var lastReport = Environment.TickCount64;
        void Report(string stage, int done)
        {
            progress(new ContentIndexProgress(stage, done, candidates.Count, bytesDone, toHash, reusedBytes, readBytes));
        }

        // The game's own checksums: valid only when the directory file parses and verifies. Without it the archives are read like any file.
        VpkDirectory? directory = null;
        var note = string.Empty;
        var dirCandidate = candidates.Find(c => c.Rel == VpkDirRel);
        if (dirCandidate != null)
        {
            try
            {
                if (dirCandidate.Size <= VpkDirectory.MaxDirectoryBytes)
                {
                    using var stream = new FileStream(dirCandidate.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                    var data = new byte[dirCandidate.Size];
                    var filled = 0;
                    while (filled < data.Length)
                    {
                        var n = stream.Read(data, filled, data.Length - filled);
                        if (n <= 0)
                        {
                            break;
                        }

                        filled += n;
                    }

                    readBytes += filled;
                    if (filled != data.Length || !VpkDirectory.TryParse(data, out directory, out _))
                    {
                        directory = null;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                directory = null;
            }

            if (directory == null && vpkCache != null)
            {
                note = NoteDirectory;
            }
        }

        // Plans: which chunks of which archives come from the cache. Every archive that has to be read gets one when the cache knows it.
        var plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        if (directory != null && vpkCache != null)
        {
            foreach (var c in candidates)
            {
                var m = ArchiveName.Match(c.Rel);
                if (!m.Success || Unchanged(c, out _))
                {
                    continue;
                }

                var plan = BuildPlan(c, int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), directory, vpkCache.Files.GetValueOrDefault(c.Rel[(c.Rel.LastIndexOf('/') + 1)..]));
                if (plan != null)
                {
                    plans[c.Rel] = plan;
                }
            }

            if (plans.Count > 0)
            {
                Report("hashing", 0);
                if (!SpotCheck(candidates, plans, ref readBytes, cancelled))
                {
                    plans.Clear();
                    note = NoteSpotCheck;
                }
            }
        }

        var newCache = directory != null ? new VpkCache() : null;
        foreach (var c in candidates)
        {
            if (cancelled())
            {
                throw new OperationCanceledException();
            }

            var archive = directory != null && ArchiveName.IsMatch(c.Rel);
            var name = c.Rel[(c.Rel.LastIndexOf('/') + 1)..];
            if (Unchanged(c, out var old))
            {
                files.Add(old);
                reused++;
                if (archive && vpkCache != null && vpkCache.Files.TryGetValue(name, out var kept) && kept.Size == c.Size)
                {
                    newCache!.Files[name] = kept;
                }
            }
            else
            {
                plans.TryGetValue(c.Rel, out var plan);
                var h = HashOne(c, plan, archive, n =>
                {
                    bytesDone += n;
                    if (Environment.TickCount64 - lastReport > 250)
                    {
                        lastReport = Environment.TickCount64;
                        Report("hashing", files.Count);
                    }
                }, cancelled);
                files.Add(new ContentFile(c.Rel, h.Size, h.Mtime, Flags(c.Rel), h.Chunks));
                hashed++;
                bytesHashed += h.Read;
                readBytes += h.Read;
                reusedBytes += h.Reused;
                if (archive && h.Md5 != null && h.Size > 0)
                {
                    newCache!.Files[name] = new VpkCache.Entry(h.Size, h.Md5, h.Chunks);
                }
            }

            if (Environment.TickCount64 - lastReport > 250)
            {
                lastReport = Environment.TickCount64;
                Report("hashing", files.Count);
            }
        }

        Report("done", files.Count);
        var info = version();
        return new Result(new ContentManifest(appId, info.BuildId, info.ClientVersion, info.VersionDate, now ?? DateTime.UtcNow, files), reused, hashed, bytesHashed, skipped,
            reusedBytes, readBytes, newCache, note);
    }

    // Chunk i of the file is reusable when the directory lists a range of exactly that chunk and its MD5 is the one the cache saw for the same chunk of a file of the same size.
    private static Plan? BuildPlan(Candidate c, int archive, VpkDirectory directory, VpkCache.Entry? entry)
    {
        if (entry == null || entry.Size != c.Size || !VpkCache.Valid(entry) || !directory.Archives.TryGetValue(archive, out var ranges) || directory.Extent.GetValueOrDefault(archive) != c.Size)
        {
            return null;
        }

        var count = ContentHasher.ChunkCount(c.Size);
        var plan = new Plan { Size = c.Size, Reuse = new bool[count], Sha = entry.Sha, Md5 = entry.Md5 };
        for (var i = 0; i < count; i++)
        {
            var offset = (long)i * ContentHasher.ChunkSize;
            var length = (uint)Math.Min(ContentHasher.ChunkSize, c.Size - offset);
            if (offset <= uint.MaxValue && ranges.TryGetValue((uint)offset, out var range) && range.Length == length && range.Md5.AsSpan().SequenceEqual(entry.Md5.AsSpan(i * 16, 16)))
            {
                plan.Reuse[i] = true;
                plan.Count++;
            }
        }

        return plan.Count > 0 ? plan : null;
    }

    // Reads a random sample of the chunks about to be reused (1%, at least SpotMin and at most SpotMax) and compares them with the cache.
    // Any difference, or any read problem, means the cache is not trusted for this run.
    private static bool SpotCheck(List<Candidate> candidates, Dictionary<string, Plan> plans, ref long readBytes, Func<bool> cancelled)
    {
        var all = new List<(string Rel, int Chunk)>();
        foreach (var c in candidates)
        {
            if (plans.TryGetValue(c.Rel, out var plan))
            {
                for (var i = 0; i < plan.Reuse.Length; i++)
                {
                    if (plan.Reuse[i])
                    {
                        all.Add((c.Rel, i));
                    }
                }
            }
        }

        var take = Math.Min(all.Count, Math.Clamp(all.Count / 100, SpotMin, SpotMax));
        var random = new System.Random(RandomNumberGenerator.GetInt32(int.MaxValue));
        for (var i = 0; i < take; i++)
        {
            var j = random.Next(i, all.Count);
            (all[i], all[j]) = (all[j], all[i]);
        }

        var sample = all.Take(take).OrderBy(x => x.Rel, StringComparer.Ordinal).ThenBy(x => x.Chunk).ToList();
        var byRel = candidates.ToDictionary(c => c.Rel, c => c, StringComparer.Ordinal);
        var buffer = new byte[ContentHasher.ChunkSize];
        FileStream? open = null;
        string? openRel = null;
        try
        {
            foreach (var (rel, chunk) in sample)
            {
                if (cancelled())
                {
                    throw new OperationCanceledException();
                }

                var c = byRel[rel];
                var plan = plans[rel];
                try
                {
                    if (openRel != rel)
                    {
                        open?.Dispose();
                        open = new FileStream(c.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
                        openRel = rel;
                    }

                    var offset = (long)chunk * ContentHasher.ChunkSize;
                    var length = (int)Math.Min(ContentHasher.ChunkSize, plan.Size - offset);
                    open!.Seek(offset, SeekOrigin.Begin);
                    var filled = 0;
                    while (filled < length)
                    {
                        var n = open.Read(buffer, filled, length - filled);
                        if (n <= 0)
                        {
                            return false;
                        }

                        filled += n;
                    }

                    readBytes += length;
                    if (!SHA256.HashData(buffer.AsSpan(0, length)).AsSpan().SequenceEqual(plan.Sha.AsSpan(chunk * ContentHasher.HashSize, ContentHasher.HashSize))
                        || !MD5.HashData(buffer.AsSpan(0, length)).AsSpan().SequenceEqual(plan.Md5.AsSpan(chunk * 16, 16)))
                    {
                        return false;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }
        finally
        {
            open?.Dispose();
        }

        return true;
    }

    private static int Flags(string rel) =>
        rel.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    // Metadata only: names, sizes and mtimes of everything that is not excluded, ordinal order.
    private static List<Candidate> Walk(string root, out int skippedUnsafe, Action<ContentIndexProgress> progress, Func<bool> cancelled)
    {
        var list = new List<Candidate>();
        var skipped = 0;
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists)
        {
            throw new ContentIndexException("The game folder does not exist.");
        }

        var pending = new Stack<(DirectoryInfo Dir, string Rel)>();
        pending.Push((rootInfo, string.Empty));
        while (pending.Count > 0)
        {
            if (cancelled())
            {
                throw new OperationCanceledException();
            }

            var (dir, rel) = pending.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = dir.EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ContentIndexException("A folder could not be read: " + (rel.Length == 0 ? "(root)" : rel));
            }

            foreach (var entry in entries)
            {
                var name = entry.Name;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    skipped++;
                    continue;
                }

                if (!ContentPathRules.IsSafeSegment(name))
                {
                    skipped++;
                    continue;
                }

                var childRel = rel.Length == 0 ? name : rel + "/" + name;
                if (entry is DirectoryInfo directory)
                {
                    if (!ContentExclusions.IsExcludedFolder(childRel))
                    {
                        pending.Push((directory, childRel));
                    }

                    continue;
                }

                if (ContentExclusions.IsExcluded(childRel))
                {
                    continue;
                }

                var file = (FileInfo)entry;
                list.Add(new Candidate(childRel, file.FullName, file.Length, file.LastWriteTimeUtc.Ticks));
            }

            progress(new ContentIndexProgress("scanning", list.Count, 0, 0, 0));
        }

        list.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        skippedUnsafe = skipped;
        return list;
    }

    private sealed record Hashed(byte[] Chunks, byte[]? Md5, long Read, long Reused, long Size, long Mtime);

    private static Hashed HashOne(Candidate c, Plan? plan, bool wantMd5, Action<long> advance, Func<bool> cancelled)
    {
        for (var attempt = 0; ; attempt++)
        {
            var before = new FileInfo(c.Full);
            long mark = 0;
            try
            {
                if (!before.Exists || before.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new ContentIndexException("A file disappeared while indexing: " + c.Rel);
                }

                var length = before.Length;
                var stamp = before.LastWriteTimeUtc.Ticks;
                var count = ContentHasher.ChunkCount(length);
                var sha = new byte[count * ContentHasher.HashSize];
                var md5 = wantMd5 ? new byte[count * 16] : null;
                bool[]? skip = null;
                long reusedHere = 0;
                if (plan != null && attempt == 0 && length == plan.Size)
                {
                    skip = plan.Reuse;
                    for (var i = 0; i < count; i++)
                    {
                        if (skip[i])
                        {
                            Buffer.BlockCopy(plan.Sha, i * ContentHasher.HashSize, sha, i * ContentHasher.HashSize, ContentHasher.HashSize);
                            Buffer.BlockCopy(plan.Md5, i * 16, md5!, i * 16, 16);
                            reusedHere += Math.Min(ContentHasher.ChunkSize, length - (long)i * ContentHasher.ChunkSize);
                        }
                    }

                    mark += reusedHere;
                    advance(reusedHere);
                }

                var read = ChunkReader.Read(c.Full, length, skip, sha, md5, n => { mark += n; advance(n); }, cancelled);
                var after = new FileInfo(c.Full);
                if (after.Length != length || after.LastWriteTimeUtc.Ticks != stamp)
                {
                    throw new InvalidDataException("changed");
                }

                return new Hashed(sha, md5, read, reusedHere, length, stamp);
            }
            catch (InvalidDataException)
            {
                if (attempt >= 3)
                {
                    throw new ContentIndexException("The game files are changing while they are indexed: " + c.Rel);
                }

                advance(-mark);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ContentIndexException("A file could not be read (is it locked?): " + c.Rel);
            }
        }
    }
}
