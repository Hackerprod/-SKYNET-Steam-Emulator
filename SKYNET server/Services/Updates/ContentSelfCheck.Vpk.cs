using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET.Content;

namespace SKYNET_server.Services.Updates;

// Part of `--verify-client-updates`: the reader that overlaps disk and hashing, the VPK directory parser and the chunk reuse, on small synthetic archives.
public static partial class ContentSelfCheck
{
    private static int _vpkTouch;

    // A VPK v2 directory: header, a small tree, no file data, the archive checksum section (one entry per 1 MiB of each archive) and the other-checksums section.
    private static byte[] VpkDir(SortedDictionary<int, byte[]> archives, uint archiveFlag = 0, bool corruptOther = false)
    {
        var tree = Encoding.ASCII.GetBytes("tree-of-the-directory");
        var sums = new MemoryStream();
        foreach (var (index, data) in archives)
        {
            for (long offset = 0; offset < data.Length; offset += Mib)
            {
                var length = (int)Math.Min(Mib, data.Length - offset);
                var entry = new byte[28];
                BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)index | archiveFlag);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(4), (uint)offset);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(8), (uint)length);
                MD5.HashData(data.AsSpan((int)offset, length), entry.AsSpan(12));
                sums.Write(entry);
            }
        }

        var other = new byte[48];
        MD5.HashData(tree, other.AsSpan(0, 16));
        MD5.HashData(sums.ToArray(), other.AsSpan(16, 16));
        if (corruptOther)
        {
            other[3] ^= 0x55;
        }

        var file = new MemoryStream();
        var header = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x55AA1234);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)tree.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)sums.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 48);
        file.Write(header);
        file.Write(tree);
        file.Write(sums.ToArray());
        file.Write(other);
        return file.ToArray();
    }

    private static string Pak(int index) => "game/dota/pak01_" + index.ToString("000", System.Globalization.CultureInfo.InvariantCulture) + ".vpk";

    // Writes the archives and their directory; a new modification time on every file written, so the previous manifest never says "unchanged".
    private static void WriteVpk(string root, SortedDictionary<int, byte[]> archives, byte[]? directory = null, params int[] only)
    {
        foreach (var (index, data) in archives)
        {
            if (only.Length == 0 || only.Contains(index))
            {
                Put(root, Pak(index), data);
            }
        }

        Put(root, "game/dota/pak01_dir.vpk", directory ?? VpkDir(archives));
        Touch(root);
    }

    private static void Touch(string root)
    {
        var stamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_vpkTouch);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "game", "dota"), "pak01_*.vpk"))
        {
            File.SetLastWriteTimeUtc(file, stamp);
        }
    }

    private static ContentIndexer.Result VpkRun(string root, ContentManifest? previous, VpkCache? cache, Func<bool>? cancelled = null) =>
        ContentIndexer.Run(570, root, previous, Version, _ => { }, cancelled ?? (() => false), new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc), cache);

    private static bool SameManifest(ContentIndexer.Result a, ContentIndexer.Result b) =>
        a.Manifest.ManifestId == b.Manifest.ManifestId && a.Manifest.ToJson().AsSpan().SequenceEqual(b.Manifest.ToJson());

    private static void RunVpk(string work, Action<bool, string> check)
    {
        RunReader(work, check);
        RunVpkParser(check);
        RunVpkReuse(work, check);
        RunVpkService(work, check);
    }

    private static void RunReader(string work, Action<bool, string> check)
    {
        var path = Path.Combine(work, "reader.bin");
        var ok = true;
        foreach (var size in new long[] { 0, 1, Mib - 1, Mib, Mib + 1, 4 * Mib, 4 * Mib + 1, 9 * Mib + 12345 })
        {
            var data = Random((int)(size % 1000) + 5, size);
            File.WriteAllBytes(path, data);
            var expected = ContentHasher.HashChunks(new MemoryStream(data), size, null!, null!);
            var sha = new byte[expected.Length];
            long progress = 0;
            var read = ChunkReader.Read(path, size, null, sha, null, n => progress += n, () => false);
            var md5 = new byte[ContentHasher.ChunkCount(size) * 16];
            ChunkReader.Read(path, size, null, new byte[expected.Length], md5, _ => { }, () => false);
            var md5Ok = true;
            for (var i = 0; i < ContentHasher.ChunkCount(size); i++)
            {
                var length = (int)Math.Min(Mib, size - i * Mib);
                md5Ok &= MD5.HashData(data.AsSpan((int)(i * Mib), length)).AsSpan().SequenceEqual(md5.AsSpan(i * 16, 16));
            }

            ok &= sha.AsSpan().SequenceEqual(expected) && read == size && progress == size && md5Ok;
        }

        check(ok, "reader: 4 MiB blocks on a reader thread give byte-identical chunk hashes to the hasher (sizes 0, 1, 1 MiB -/+ 1, 4 MiB, 4 MiB + 1, 9 MiB + 12345), the same bytes and progress, and the MD5 of every chunk");

        // skipping chunks: only the chunks asked for are read, the rest of the arrays stays untouched
        var big = Random(77, 6 * Mib + 3);
        File.WriteAllBytes(path, big);
        var full = ContentHasher.HashChunks(new MemoryStream(big), big.Length, null!, null!);
        var partial = new byte[full.Length];
        var skip = new[] { true, false, true, true, false, false, true };
        var readPartial = ChunkReader.Read(path, big.Length, skip, partial, null, _ => { }, () => false);
        var partialOk = readPartial == 3 * Mib;
        for (var i = 0; i < skip.Length; i++)
        {
            var same = partial.AsSpan(i * 32, 32).SequenceEqual(full.AsSpan(i * 32, 32));
            partialOk &= skip[i] ? !same : same;
        }

        check(partialOk, "reader: skipped chunks are not read (seek past them) and the others hash as in a full read");

        var cancelled = false;
        try { ChunkReader.Read(path, big.Length, null, new byte[full.Length], null, _ => { }, () => true); } catch (OperationCanceledException) { cancelled = true; }
        var changed = false;
        try { ChunkReader.Read(path, big.Length + 5, null, new byte[full.Length + 32], null, _ => { }, () => false); } catch (InvalidDataException) { changed = true; }
        var longer = false;
        try { ChunkReader.Read(path, big.Length - 5, null, new byte[full.Length], null, _ => { }, () => false); } catch (InvalidDataException) { longer = true; }
        check(cancelled && changed && longer, "reader: cancel stops it (no hung reader thread), a file shorter or longer than announced is reported as changed");
    }

    private static void RunVpkParser(Action<bool, string> check)
    {
        var archives = new SortedDictionary<int, byte[]> { [0] = Random(1, 2 * Mib + 10), [3] = Random(2, 500) };
        var dir = VpkDir(archives);
        var parsed = VpkDirectory.TryParse(dir, out var d, out _);
        check(parsed && d!.Archives.Count == 2 && d.Archives[0].Count == 3 && d.Archives[0][(uint)(2 * Mib)].Length == 10 && d.Extent[0] == 2 * Mib + 10 && d.Extent[3] == 500
              && d.Archives[0][0].Md5.AsSpan().SequenceEqual(MD5.HashData(archives[0].AsSpan(0, (int)Mib))),
            "vpk: a v2 directory gives the ranges, their MD5s and the size each archive must have");

        var flagged = VpkDirectory.TryParse(VpkDir(archives, 0x10000), out var f, out _);
        check(flagged && f!.Archives.Count == 0 && f.Extent.Count == 0, "vpk: entries carrying the 0x10000 flag do not describe their chunk (as in the real directory): they are ignored");

        var bad = new List<byte[]>
        {
            Array.Empty<byte>(), dir.AsSpan(0, 20).ToArray(), dir.AsSpan(0, dir.Length - 1).ToArray(), VpkDir(archives, 0, corruptOther: true),
            dir.Select((b, i) => i == 0 ? (byte)(b ^ 1) : b).ToArray(), dir.Select((b, i) => i == 4 ? (byte)3 : b).ToArray(),
            dir.Select((b, i) => i == 30 ? (byte)(b ^ 1) : b).ToArray(), dir.Select((b, i) => i == 16 ? (byte)(b + 1) : b).ToArray()
        };
        var hugeTree = (byte[])dir.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(hugeTree.AsSpan(8), uint.MaxValue);
        bad.Add(hugeTree);
        check(bad.All(b => !VpkDirectory.TryParse(b, out var x, out var why) && x == null && why.Length > 0),
            "vpk: empty, truncated header, truncated body, a corrupted other-checksum, a wrong signature or version, a damaged tree, a damaged or misaligned checksum section and an absurd tree size are all refused with a reason");

        var twice = new SortedDictionary<int, byte[]> { [1] = Random(5, 100) };
        var one = VpkDir(twice);
        // the same range listed twice at one offset is ambiguous: left out, but the size it implies stays
        var doubled = new MemoryStream();
        var header = one.AsSpan(0, 28).ToArray();
        var treeBytes = one.AsSpan(28, 21).ToArray();
        var entry = one.AsSpan(28 + 21, 28).ToArray();
        var sums = entry.Concat(entry).ToArray();
        var other = new byte[48];
        MD5.HashData(treeBytes, other.AsSpan(0, 16));
        MD5.HashData(sums, other.AsSpan(16, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)sums.Length);
        doubled.Write(header); doubled.Write(treeBytes); doubled.Write(sums); doubled.Write(other);
        check(VpkDirectory.TryParse(doubled.ToArray(), out var amb, out _) && amb!.Archives[1].Count == 0 && amb.Extent[1] == 100, "vpk: a range listed twice at one offset is ambiguous and never reused");
    }

    private static void RunVpkReuse(string work, Action<bool, string> check)
    {
        var spotMin = ContentIndexer.SpotMin;
        var spotMax = ContentIndexer.SpotMax;
        try
        {
            ContentIndexer.SpotMin = 1; // one 1 MiB spot-check per run keeps "what was read" countable
            ContentIndexer.SpotMax = 1;
            var archives = new SortedDictionary<int, byte[]> { [0] = Random(61, 5 * Mib / 2), [1] = Random(62, 3 * Mib), [2] = Random(63, 100) };
            var total = archives.Values.Sum(a => (long)a.Length);
            var root = Path.Combine(work, "vpk1");
            WriteVpk(root, archives);
            Put(root, "game/dota/other.bin", Random(64, 300));
            long DirSize() => new FileInfo(Path.Combine(root, "game", "dota", "pak01_dir.vpk")).Length;
            var dirSize = DirSize();

            var first = VpkRun(root, null, null);
            check(first.ReusedBytes == 0 && first.Cache != null && first.Cache.Files.Count == 3 && first.Cache.Files.Values.All(VpkCache.Valid) && first.ReadBytes == first.BytesHashed + dirSize
                  && first.Manifest.Files.Count == 5,
                "vpk reuse: the first index (no cache) reads everything and seeds the cache with the MD5 and SHA-256 of every chunk");

            // same content, new mtimes (what a Steam update does to every big file)
            Touch(root);
            var full = VpkRun(root, null, null);
            var reuse = VpkRun(root, first.Manifest, first.Cache);
            check(reuse.ReusedBytes == total && reuse.BytesHashed == dirSize && reuse.ReadBytes >= dirSize * 2 && reuse.ReadBytes <= dirSize * 2 + Mib && reuse.Note.Length == 0 && SameManifest(reuse, full),
                $"vpk reuse: unchanged chunks are not read (one chunk is spot-checked; only the small directory file is hashed) and the manifest is byte-identical to a full read (reused {reuse.ReusedBytes} of {total}, read {reuse.ReadBytes})");

            // one chunk of an archive changes and the directory says so
            var changed = archives.ToDictionary(p => p.Key, p => (byte[])p.Value.Clone());
            changed[1][(int)Mib + 5] ^= 0x7F;
            var archives2 = new SortedDictionary<int, byte[]>(changed);
            WriteVpk(root, archives2);
            var fullChanged = VpkRun(root, null, null);
            var partial = VpkRun(root, reuse.Manifest, reuse.Cache);
            check(partial.ReusedBytes == total - Mib && partial.BytesHashed == Mib + DirSize() && partial.Manifest.ManifestId != reuse.Manifest.ManifestId && SameManifest(partial, fullChanged),
                "vpk reuse: a chunk whose directory MD5 changed is the only one read again and the manifest equals a full read");

            // a new archive is read; the others are reused
            var more = new SortedDictionary<int, byte[]>(archives2) { [3] = Random(65, 2 * Mib + 1) };
            WriteVpk(root, more);
            var fullMore = VpkRun(root, null, null);
            var added = VpkRun(root, partial.Manifest, partial.Cache);
            check(added.ReusedBytes == total && added.BytesHashed == 2 * Mib + 1 + DirSize() && SameManifest(added, fullMore),
                "vpk reuse: a new archive is read whole, the known ones are reused, the manifest equals a full read");
            check(added.Cache != null && added.Cache.Files.Count == 4, "vpk reuse: the new cache has the new archive too");

            // an archive file of another size than the directory implies is read whole; a listed archive that is not on disk does no harm
            using (var append = new FileStream(Path.Combine(root, Pak(1)), FileMode.Append)) append.Write(new byte[] { 1, 2, 3 });
            Touch(root);
            var oddSize = VpkRun(root, added.Manifest, added.Cache);
            var oddFull = VpkRun(root, null, null);
            check(oddSize.BytesHashed >= 3 * Mib + 3 && SameManifest(oddSize, oddFull), "vpk reuse: an archive whose size differs from what the directory implies is read whole");
            File.Delete(Path.Combine(root, Pak(3)));
            Touch(root);
            var missing = VpkRun(root, oddSize.Manifest, oddSize.Cache);
            check(missing.Manifest.Files.All(f => f.Path != Pak(3)) && SameManifest(missing, VpkRun(root, null, null)), "vpk reuse: an archive the directory lists but the disk does not have is not an error");
            Put(root, Pak(1), archives2[1]);
            Touch(root);

            // flag 0x10000 on the archive numbers
            var rootFlag = Path.Combine(work, "vpk2");
            WriteVpk(rootFlag, archives, VpkDir(archives, 0x10000));
            var f1 = VpkRun(rootFlag, null, null);
            Touch(rootFlag);
            var f2 = VpkRun(rootFlag, f1.Manifest, f1.Cache);
            check(f2.ReusedBytes == 0 && f2.BytesHashed >= total && f2.Cache != null && SameManifest(f2, VpkRun(rootFlag, null, null)),
                "vpk reuse: archives whose directory entries carry the 0x10000 flag are read normally and never reused");

            // a directory that cannot be trusted: everything is read, the manifest is the same
            foreach (var (name, directory) in new (string, byte[])[]
                     {
                         ("a corrupted other-checksum", VpkDir(archives, 0, corruptOther: true)),
                         ("a truncated header", new byte[20]),
                         ("a truncated body", VpkDir(archives).AsSpan(0, 60).ToArray())
                     })
            {
                WriteVpk(rootFlag, archives, directory);
                var fullBad = VpkRun(rootFlag, null, null);
                var bad = VpkRun(rootFlag, f1.Manifest, f1.Cache);
                check(bad.ReusedBytes == 0 && bad.BytesHashed >= total && bad.Note == ContentIndexer.NoteDirectory && bad.Cache == null && SameManifest(bad, fullBad),
                    "vpk reuse: " + name + " in the directory means a normal full read, the stored cache is left alone and the manifest is unchanged");
            }

            // spot-check: an archive edited in place (same size, the directory untouched) is caught and nothing is reused
            ContentIndexer.SpotMin = 16;
            ContentIndexer.SpotMax = 256;
            var rootSpot = Path.Combine(work, "vpk3");
            WriteVpk(rootSpot, archives);
            var s1 = VpkRun(rootSpot, null, null);
            var edited = (byte[])archives[1].Clone();
            for (var i = 0; i < edited.Length; i += 1000) edited[i] ^= 0x33;
            Put(rootSpot, Pak(1), edited);
            Touch(rootSpot);
            var s2 = VpkRun(rootSpot, s1.Manifest, s1.Cache);
            var sFull = VpkRun(rootSpot, null, null);
            check(s2.ReusedBytes == 0 && s2.Note == ContentIndexer.NoteSpotCheck && s2.BytesHashed >= total && SameManifest(s2, sFull) && s2.Manifest.ManifestId != s1.Manifest.ManifestId,
                "vpk reuse: a spot-check mismatch (an archive edited in place, same size, same directory) discards the reuse for the run, reads everything and yields the true manifest");

            // the cache itself
            var cachePath = Path.Combine(work, "vpk-cache.json.gz");
            first.Cache!.Save(cachePath);
            var back = VpkCache.Load(cachePath);
            check(back != null && back.Files.Count == 3 && back.Files.All(p => first.Cache.Files[p.Key].Md5.AsSpan().SequenceEqual(p.Value.Md5) && first.Cache.Files[p.Key].Sha.AsSpan().SequenceEqual(p.Value.Sha) && first.Cache.Files[p.Key].Size == p.Value.Size)
                  && !File.Exists(cachePath + ".tmp"), "vpk cache: save then load keeps every size, MD5 and SHA-256, and leaves no temporary file");
            string Gz(string json)
            {
                var p = Path.Combine(work, "c" + Guid.NewGuid().ToString("N")[..6] + ".gz");
                using (var fs = File.Create(p)) using (var g = new GZipStream(fs, CompressionMode.Compress)) g.Write(Encoding.UTF8.GetBytes(json));
                return p;
            }

            var shortMd5 = Convert.ToBase64String(new byte[16]);
            var missingCache = VpkCache.Load(Path.Combine(work, "nothing.gz"));
            File.WriteAllBytes(Path.Combine(work, "junk.gz"), new byte[] { 1, 2, 3, 4 });
            var junk = VpkCache.Load(Path.Combine(work, "junk.gz"));
            var oldFormat = VpkCache.Load(Gz("{\"v\":0,\"chunkSize\":1048576,\"files\":[]}"));
            var otherChunk = VpkCache.Load(Gz("{\"v\":1,\"chunkSize\":4096,\"files\":[]}"));
            var wrongLengths = VpkCache.Load(Gz("{\"v\":1,\"chunkSize\":1048576,\"files\":[{\"n\":\"pak01_000.vpk\",\"s\":100,\"m\":\"" + shortMd5 + "\",\"h\":\"AAAA\"}]}"));
            var cutFile = File.ReadAllBytes(cachePath);
            File.WriteAllBytes(Path.Combine(work, "cut.gz"), cutFile.AsSpan(0, cutFile.Length / 2).ToArray());
            var cut = VpkCache.Load(Path.Combine(work, "cut.gz"));
            var nullFields = VpkCache.Load(Gz("{\"v\":1,\"chunkSize\":1048576,\"files\":[{\"n\":null,\"s\":100,\"m\":null,\"h\":null}]}"));
            var nullList = VpkCache.Load(Gz("{\"v\":1,\"chunkSize\":1048576,\"files\":null}"));
            var wrongTypes = VpkCache.Load(Gz("{\"v\":\"1\",\"chunkSize\":1048576,\"files\":[1,2]}"));
            check(nullFields == null && nullList == null && wrongTypes == null, "vpk cache: null names, null checksums, a null list and wrong value types read as no cache, never an exception");
            check(missingCache == null && junk == null && oldFormat == null && otherChunk == null && wrongLengths == null && cut == null, "vpk cache: missing, garbage, an old format, another chunk size, wrong lengths and a truncated file all read as no cache");
            var noCache = VpkRun(root, null, junk);
            Touch(root);
            var afterJunk = VpkRun(root, noCache.Manifest, junk);
            check(afterJunk.ReusedBytes == 0 && afterJunk.BytesHashed >= total && afterJunk.Cache != null && afterJunk.Cache.Files.Count >= 3, "vpk reuse: with no usable cache the run reads everything and seeds a new cache");

            // cancel in the middle: the run throws and returns no cache (the service writes it only after publishing)
            var polls = 0;
            var cancelledRun = false;
            try { VpkRun(root, null, first.Cache, () => ++polls > 4); } catch (OperationCanceledException) { cancelledRun = true; }
            check(cancelledRun, "vpk reuse: cancelling in the middle of an index stops it without a result, so no half cache can be written");
        }
        finally
        {
            ContentIndexer.SpotMin = spotMin;
            ContentIndexer.SpotMax = spotMax;
        }
    }

    // The service: one cache file next to the index, written only by a completed index; a second request while one runs is refused.
    private static void RunVpkService(string work, Action<bool, string> check)
    {
        var rig = new GameUpdateSelfCheck.Rig(work, "vpkcontent");
        var gate = new ContentGate();
        _installed = ("100", 7007);
        var content = new ContentService(rig.DataRoot, new ContentOptions { ProbeCache = TimeSpan.Zero, IdentityCache = TimeSpan.Zero }, gate, rig.Service, new RigProbe(rig), () => rig.Live,
            _ => (_installed.Build, _installed.Version, "Dec 03 2026"), logger: NullLogger.Instance);
        rig.Service.ContentGate = gate;
        var archives = new SortedDictionary<int, byte[]> { [0] = Random(71, 3 * Mib + 5), [1] = Random(72, 2 * Mib) };
        WriteVpk(rig.Root, archives);
        var cachePath = Path.Combine(rig.DataRoot, "updates", "570", "vpk-cache.json.gz");
        var spotMin = ContentIndexer.SpotMin;
        var spotMax = ContentIndexer.SpotMax;
        ContentIndexer.SpotMin = 1;
        ContentIndexer.SpotMax = 1;
        try
        {
            var started = content.StartIndex(570, false, Alice);
            var second = content.StartIndex(570, false, Alice);
            content.IndexThread(570)?.Join(30000);
            var firstSnap = content.GetSnapshot(570);
            check(started.Accepted && !second.Accepted && firstSnap.State == "ready" && File.Exists(cachePath) && !File.Exists(cachePath + ".tmp") && VpkCache.Load(cachePath) is { Files.Count: 2 },
                "vpk service: a second index request while one runs is refused; the finished index leaves one complete cache file beside the manifest");
            check(!firstSnap.Message.Contains("VPK", StringComparison.Ordinal), "vpk service: a first index says nothing about reuse");

            var before = File.ReadAllBytes(cachePath);
            Touch(rig.Root);
            var again = content.StartIndex(570, false, Alice);
            content.IndexThread(570)?.Join(30000);
            var secondSnap = content.GetSnapshot(570);
            check(again.Accepted && secondSnap.State == "ready" && secondSnap.Message.Contains("Reused 5 MB from the game's own VPK checksums; read ", StringComparison.Ordinal),
                "vpk service: the job message says how much was reused from the game's own VPK checksums and how much was read: " + secondSnap.Message);

            // a failed run (a locked file) leaves the cache exactly as it was
            var cacheBefore = File.ReadAllBytes(cachePath);
            File.WriteAllText(Path.Combine(rig.Root, "game", "dota", "locked.bin"), "x");
            using (var hold = new FileStream(Path.Combine(rig.Root, "game", "dota", "locked.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Touch(rig.Root);
                content.StartIndex(570, false, Alice);
                content.IndexThread(570)?.Join(30000);
            }

            check(content.GetSnapshot(570).LastIndexFailed && File.ReadAllBytes(cachePath).AsSpan().SequenceEqual(cacheBefore) && !File.Exists(cachePath + ".tmp") && before.Length > 0,
                "vpk service: a failed index leaves the stored cache untouched");

            // a cancelled run leaves a complete cache, either the old one or the new one
            File.Delete(Path.Combine(rig.Root, "game", "dota", "locked.bin"));
            Touch(rig.Root);
            content.StartIndex(570, false, Alice);
            content.CancelIndex(570);
            content.IndexThread(570)?.Join(30000);
            check(VpkCache.Load(cachePath) is { Files.Count: 2 } && !File.Exists(cachePath + ".tmp"), "vpk service: cancelling an index never leaves a half-written cache");

            // a damaged cache file is read as no cache (a full read) and replaced by the next completed index
            File.WriteAllText(cachePath, "{\"v\":1,\"files\":[{\"n\":null}]}");
            Touch(rig.Root);
            content.StartIndex(570, false, Alice);
            content.IndexThread(570)?.Join(30000);
            check(content.GetSnapshot(570).State == "ready" && VpkCache.Load(cachePath) is { Files.Count: 2 }, "vpk service: a damaged cache file costs a full read and is replaced by the new cache");
        }
        finally
        {
            ContentIndexer.SpotMin = spotMin;
            ContentIndexer.SpotMax = spotMax;
        }
    }
}
