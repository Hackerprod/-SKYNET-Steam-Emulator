using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

public sealed class ContentIndexException : Exception
{
    public ContentIndexException(string message) : base(message) { }
}

/// <summary>What the indexer reports while it runs. Counts only: no absolute paths.</summary>
public sealed record ContentIndexProgress(string Stage, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal);

/// <summary>
/// Walks a game folder and builds a manifest. Pure with respect to the service: it knows the root, the exclusions, the previous manifest
/// (a cache keyed by path, size and mtime), a progress sink and a cancel flag. Reparse points are never followed; names the shared path
/// rules refuse are skipped. One thread reads and hashes (the disk is the limit). Each file is stamped before and after reading, and a file
/// that changed meanwhile is read once more before the index gives up on it.
/// </summary>
public static class ContentIndexer
{
    private sealed record Candidate(string Rel, string Full, long Size, long Mtime);

    public sealed record Result(ContentManifest Manifest, int Reused, int Hashed, long BytesHashed, int SkippedUnsafe);

    public static Result Run(uint appId, string root, ContentManifest? previous, Func<(string BuildId, uint ClientVersion, string VersionDate)> version,
        Action<ContentIndexProgress> progress, Func<bool> cancelled, DateTime? now = null)
    {
        var candidates = Walk(root, out var skipped, progress, cancelled);
        var cache = previous?.ByPath;
        long toHash = 0;
        foreach (var c in candidates)
        {
            if (!(cache != null && cache.TryGetValue(c.Rel, out var old) && old.Size == c.Size && old.MtimeTicks == c.Mtime))
            {
                toHash += c.Size;
            }
        }

        var files = new List<ContentFile>(candidates.Count);
        var reused = 0;
        var hashed = 0;
        long bytesDone = 0;
        var lastReport = Environment.TickCount64;
        void Report(string stage, int done)
        {
            progress(new ContentIndexProgress(stage, done, candidates.Count, bytesDone, toHash));
        }

        foreach (var c in candidates)
        {
            if (cancelled())
            {
                throw new OperationCanceledException();
            }

            if (cache != null && cache.TryGetValue(c.Rel, out var old) && old.Size == c.Size && old.MtimeTicks == c.Mtime)
            {
                files.Add(old);
                reused++;
            }
            else
            {
                var chunks = HashOne(c, n =>
                {
                    bytesDone += n;
                    if (Environment.TickCount64 - lastReport > 250)
                    {
                        lastReport = Environment.TickCount64;
                        Report("hashing", files.Count);
                    }
                }, cancelled, out var size, out var mtime);
                files.Add(new ContentFile(c.Rel, size, mtime, Flags(c.Rel), chunks));
                hashed++;
            }

            if (Environment.TickCount64 - lastReport > 250)
            {
                lastReport = Environment.TickCount64;
                Report("hashing", files.Count);
            }
        }

        Report("done", files.Count);
        var info = version();
        return new Result(new ContentManifest(appId, info.BuildId, info.ClientVersion, info.VersionDate, now ?? DateTime.UtcNow, files), reused, hashed, bytesDone, skipped);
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

    private static byte[] HashOne(Candidate c, Action<long> advance, Func<bool> cancelled, out long size, out long mtime)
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
                using var stream = new FileStream(c.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
                var chunks = ContentHasher.HashChunks(stream, length, n => { mark += n; advance(n); }, cancelled);
                var after = new FileInfo(c.Full);
                if (after.Length != length || after.LastWriteTimeUtc.Ticks != stamp)
                {
                    throw new InvalidDataException("changed");
                }

                size = length;
                mtime = stamp;
                return chunks;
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
