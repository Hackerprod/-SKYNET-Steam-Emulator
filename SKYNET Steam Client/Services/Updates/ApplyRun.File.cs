using System.Net;
using System.Net.Http;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

internal sealed class ChunkMismatchException : Exception
{
    public ChunkMismatchException(int index) : base("chunk " + index + " did not match the manifest") { }
}

/// <summary>The server refused a range for a reason that waiting can fix (429, 503). Retried like a cut connection; a replan would only repeat the hashing.</summary>
internal sealed class SlowDownException : IOException
{
    public SlowDownException(string why, bool rateLimited) : base(why) { RateLimited = rateLimited; }
    public bool RateLimited { get; }
}

internal sealed partial class ApplyRun
{
    private const int MaxRunChunks = 8;
    private const int Retries = 3;

    private static bool SameHash(byte[] buffer, int length, byte[] chunks, int index)
    {
        var h = ContentHasher.HashChunk(buffer, 0, length);
        for (var b = 0; b < ContentHasher.HashSize; b++)
            if (h[b] != chunks[index * ContentHasher.HashSize + b]) return false;
        return true;
    }

    private static int ExpectedLength(ManifestFile f, int index) => (int)Math.Min(ContentHasher.ChunkSize, f.Size - (long)index * ContentHasher.ChunkSize);

    private static bool ReadFull(Stream s, byte[] buffer, int length)
    {
        var filled = 0;
        while (filled < length)
        {
            var n = s.Read(buffer, filled, length - filled);
            if (n <= 0) return false;
            filled += n;
        }
        return true;
    }

    private ApplyStop FromIo(Exception ex, string what)
    {
        if (DiskSpace.IsDiskFull(ex))
            return new ApplyStop(R(ApplyOutcome.DiskFull, "The disk is full while " + what + ". Free some space on " + DriveName() + " and press UPDATE to continue.", true));
        return new ApplyStop(R(ApplyOutcome.Failed, "Could not write while " + what + ": " + ex.Message, true));
    }

    private async Task ProcessFileAsync(PlannedFile pf, CancellationToken ct)
    {
        var file = pf.File;
        var rel = file.Path;
        ContentPathRules.TryResolve(_root, rel, out var full);
        _current = rel;
        Report(true);
        CheckSteam();
        RecheckPath(rel, full);
        var count = ContentHasher.ChunkCount(file.Size);
        var staging = Path.Combine(InstallRecord.Folder(_root), "staging");
        var partPath = Path.Combine(staging, ApplyJournal.PartId(rel) + ".part");
        long existing = 0;
        try { if (File.Exists(partPath)) existing = new FileInfo(partPath).Length; } catch (Exception) { }
        var needFree = (_altDir != null ? 1 : 2) * file.Size + DiskSpace.PerFileSlack - existing;
        var free = _ops.FreeSpace(staging);
        if (free < needFree)
            throw new ApplyStop(R(ApplyOutcome.NotEnoughSpace, "The next file needs " + UpdateStatus.Size(needFree) + " free on " + DriveName() + " and there is " + UpdateStatus.Size(free) + ". Free some space and press UPDATE to continue.", true));

        FileStream part;
        try { part = _ops.OpenPart(partPath, file.Size); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { throw FromIo(ex, "preparing " + rel); }

        var map = _journal!.Map(rel, file.Size, count);
        using (part)
        {
            var buf = new byte[ContentHasher.ChunkSize];
            // what the journal says is verified is hashed again before it is trusted; a staging file that already existed is probed
            // chunk by chunk as well, so progress made after the journal's last save is not lost
            var resumed = existing > 0;
            for (var i = 0; i < count; i++)
            {
                if (!map[i] && !resumed) continue;
                ct.ThrowIfCancellationRequested();
                var len = ExpectedLength(file, i);
                part.Seek((long)i * ContentHasher.ChunkSize, SeekOrigin.Begin);
                if (ReadFull(part, buf, len) && SameHash(buf, len, file.Chunks, i)) { map[i] = true; _bytesDone += len; Report(false); }
                else map[i] = false;
            }

            // the same chunk at the same offset of the old file needs no download
            if (pf.LocalSize > 0)
            {
                FileStream? local = null;
                try { local = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); } catch (Exception) { }
                if (local != null)
                {
                    using (local)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            if (map[i]) continue;
                            ct.ThrowIfCancellationRequested();
                            var len = ExpectedLength(file, i);
                            var off = (long)i * ContentHasher.ChunkSize;
                            if (off + len > local.Length) break;
                            try
                            {
                                local.Seek(off, SeekOrigin.Begin);
                                if (!ReadFull(local, buf, len) || !SameHash(buf, len, file.Chunks, i)) continue;
                            }
                            catch (IOException) { continue; }
                            WriteChunk(part, off, buf, len);
                            map[i] = true;
                            _journal.Touch();
                            _bytesDone += len;
                            Report(false);
                            _journal.Flush(false);
                        }
                    }
                }
            }

            // the rest comes from the server, consecutive chunks in one range
            var next = 0;
            while (next < count)
            {
                if (map[next]) { next++; continue; }
                var last = next;
                while (last + 1 < count && !map[last + 1] && last + 1 - next < MaxRunChunks) last++;
                await DownloadRunAsync(file, next, last, part, map, buf, ct).ConfigureAwait(false);
                next = last + 1;
            }

            try { part.Flush(true); }
            catch (IOException ex) { throw FromIo(ex, "saving " + rel); }
        }
        _journal.Flush(true);
        ct.ThrowIfCancellationRequested();

        // before the swap starts: whatever happens inside the commit, no hash of the old file stays for a replan
        _hashes.Remove(rel);
        _stats.Remove(rel); _verifiedAt.Remove(rel);
        _preMatch = (-1, -1);
        await CommitAsync(file, full, partPath, ct).ConfigureAwait(false);
        _written.Add(rel);
        // the stamp counts only if the file is still what it was when the read-back started: stat, read-back, stat again
        try
        {
            var fi = new FileInfo(full);
            if (fi.Exists && _preMatch.Size == fi.Length && _preMatch.Ticks == fi.LastWriteTimeUtc.Ticks) { _stats[rel] = _preMatch; _verifiedAt[rel] = _preMatchAt; }
        }
        catch (Exception) { }
        _journal.Remove(rel);
        _journal.Flush(true);
    }

    private void WriteChunk(FileStream part, long offset, byte[] buffer, int length)
    {
        try { _ops.Write(part, offset, buffer, length); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { throw FromIo(ex, "writing " + _current); }
    }

    private async Task DownloadRunAsync(ManifestFile file, int first, int last, FileStream part, bool[] map, byte[] buf, CancellationToken ct)
    {
        var next = first;
        var attempt = 0;
        var mismatch = false;
        while (next <= last)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var start = (long)next * ContentHasher.ChunkSize;
                var end = Math.Min(file.Size, (long)(last + 1) * ContentHasher.ChunkSize) - 1;
                using var rr = await _client.OpenRangeAsync(_req.AppId, _manifest.ManifestId, file.Path, start, end, _bearer, ct).ConfigureAwait(false);
                switch (rr.Answer)
                {
                    case ServerAnswer.Ok: break;
                    case ServerAnswer.Unauthorized: throw new ApplyStop(R(ApplyOutcome.NotSignedIn, "Sign in on the SKYNET web page first.", true));
                    case ServerAnswer.Forbidden: throw new ApplyStop(R(ApplyOutcome.Failed, "The server refused this session.", true));
                    // 429 and 503 are transient (another stream of this token, a file that could not be opened just now): waiting helps, a new comparison does not
                    case ServerAnswer.RateLimited: throw new SlowDownException("the server asked to slow down", true);
                    case ServerAnswer.Busy when rr.Status == 503: throw new SlowDownException("the server could not open a file just now", false);
                    // 409: the file differs from the server's index, which it then re-reads; 410: the manifest is not the served one any more; 404: not listed
                    case ServerAnswer.Busy:
                    case ServerAnswer.Gone:
                    case ServerAnswer.NotFound: throw new ReplanException("server " + rr.Answer + " for " + file.Path + " " + start + "-" + end, rr.Answer, rr.Status, rr.ServedManifest);
                    default: throw new IOException("the server did not answer the range request");
                }

                while (next <= last)
                {
                    ct.ThrowIfCancellationRequested();
                    var len = ExpectedLength(file, next);
                    var filled = 0;
                    while (filled < len)
                    {
                        var n = await rr.ReadAsync(buf, filled, len - filled).ConfigureAwait(false);
                        if (n <= 0) throw new EndOfStreamException("the download ended early");
                        filled += n;
                        _downloaded += n;
                        Report(false);
                    }
                    if (!SameHash(buf, len, file.Chunks, next)) { _downloaded -= len; throw new ChunkMismatchException(next); }
                    WriteChunk(part, (long)next * ContentHasher.ChunkSize, buf, len);
                    map[next] = true;
                    _journal!.Touch();
                    _bytesDone += len;
                    _journal.Flush(false);
                    Report(true);
                    next++;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is HttpRequestException || ex is WebException || ex is ObjectDisposedException || ex is ChunkMismatchException || ex is InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                mismatch = ex is ChunkMismatchException;
                var slow = ex as SlowDownException;
                if (++attempt > Retries)
                {
                    if (slow != null)
                        throw new ApplyStop(R(ApplyOutcome.ServerBusy, slow.RateLimited ? "The server asked to slow down. Wait a moment and try again." : "The server could not read a file right now. Try again in a few minutes.", true));
                    throw new ApplyStop(mismatch
                        ? R(ApplyOutcome.Failed, "The data the server sent for " + file.Path + " did not verify. Nothing was replaced; try again later.", true)
                        : R(ApplyOutcome.NoNetwork, "The connection to the server was lost. Press UPDATE to continue.", true));
                }
                var wait = attempt == 1 ? 1000 : attempt == 2 ? 3000 : 9000;
                if (slow != null && slow.RateLimited) wait = Math.Max(wait, 5000); // Retry-After of the server
                LogLine("retry " + attempt + " of " + Retries + " for " + file.Path + ": " + ex.Message + ", waiting " + wait + " ms");
                await _req.Delay(wait, ct).ConfigureAwait(false);
            }
        }
    }

    // length and write time of the swapped-in file just before it was read back, and the clock then (see ProcessFileAsync)
    private (long Size, long Ticks) _preMatch;
    private long _preMatchAt;

    private static bool Matches(string path, ManifestFile file)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            if (s.Length != file.Size) return false;
            var local = ContentHasher.HashChunks(s, file.Size, null!, null!);
            if (local.Length != file.Chunks.Length) return false;
            for (var i = 0; i < local.Length; i++) if (local[i] != file.Chunks[i]) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool IsBusyFileError(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        var code = ex.HResult & 0xFFFF;
        return code == 32 || code == 33 || code == 5 || code == 1224 || ex is IOException;
    }

    // The tree can change while an update runs: a folder turned into a link must not receive a write.
    private void RecheckPath(string rel, string full)
    {
        if (!ContentPathRules.TryResolve(_root, rel, out var again) || !string.Equals(again, full, StringComparison.OrdinalIgnoreCase)
            || PathSafety.HasReparse(_root, InstallRecord.Folder(_root)) || PathSafety.HasReparse(_root, full))
            throw new ApplyStop(R(ApplyOutcome.UnsafePath, "A folder on the path of " + rel + " became a link or junction while updating, so it was not written. Nothing was lost; press UPDATE after removing the link.", true));
    }

    private async Task CommitAsync(ManifestFile file, string dest, string partPath, CancellationToken ct)
    {
        var existed = File.Exists(dest);
        // the backup of a file that is replaced: beside the game (a rename by File.Replace) or, when the game's drive is tight, a copy on another drive
        var cross = _altDir != null && existed;
        var backup = Path.Combine(cross ? _altDir! : Path.Combine(InstallRecord.Folder(_root), "backup"), ApplyJournal.PartId(file.Path) + ".bak");
        var waited = 0;
        var step = 200;
        var committed = false;
        var denied = false;
        FileAttributes original = 0;
        var wasReadOnly = false;
        if (existed)
        {
            try { original = File.GetAttributes(dest); wasReadOnly = (original & FileAttributes.ReadOnly) != 0; } catch (Exception) { }
        }
        var success = false;
        try
        {
            while (!committed)
            {
                var busy = Busy(false);
                if (busy != null) throw new ApplyStop(R(ApplyOutcome.GameRunning, "The game was started while updating (" + busy + "). Close it and press UPDATE to continue.", true));
                CheckSteam();
                // Known limit: a folder could still be swapped for a link in the few milliseconds between this check and the Replace/Move below.
                RecheckPath(file.Path, dest);
                try
                {
                    var dir = Path.GetDirectoryName(dest)!;
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                        RecheckPath(file.Path, dest);
                    }
                    if (existed)
                    {
                        // a read-only file is the player's setting, not a lock: lift it for the swap and put it back afterwards
                        if (wasReadOnly) File.SetAttributes(dest, original & ~FileAttributes.ReadOnly);
                        _ops.ProbeExclusive(dest);
                        if (File.Exists(backup)) _ops.Delete(backup);
                        if (cross)
                        {
                            var need = new FileInfo(dest).Length + DiskSpace.PerFileSlack;
                            var altFree = _ops.FreeSpace(_altDir!);
                            if (altFree < need)
                                throw new ApplyStop(R(ApplyOutcome.NotEnoughSpace, "The backup of " + file.Path + " needs " + UpdateStatus.Size(need) + " free on " + (Path.GetPathRoot(_altDir!) ?? _altDir) + " and there is " + UpdateStatus.Size(altFree) + ". Free some space and press UPDATE to continue.", true));
                            _ops.Copy(dest, backup);
                            if (new FileInfo(backup).Length != new FileInfo(dest).Length) throw new IOException("the backup copy is not complete");
                            _ops.Replace(partPath, dest, null!);
                        }
                        else _ops.Replace(partPath, dest, backup);
                    }
                    else _ops.Move(partPath, dest);
                    committed = true;
                }
                catch (ApplyStop) { throw; }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (DiskSpace.IsDiskFull(ex)) throw FromIo(ex, "replacing " + file.Path);
                    var code = ex.HResult & 0xFFFF;
                    denied = ex is UnauthorizedAccessException || code == 5;
                    if (code >= 1175 && code <= 1177 && RecoverAfterReplace(file, dest, partPath, backup, existed, out var done))
                    {
                        if (done) { committed = true; break; }
                    }
                    if (waited >= _req.LockWaitMs)
                    {
                        throw new ApplyStop(denied
                            ? R(ApplyOutcome.AccessDenied, "Windows denied access to " + file.Path + " (permissions or a protected file). The original is untouched; fix its permissions and press UPDATE to continue.", true)
                            : R(ApplyOutcome.FileInUse, file.Path + " is in use by another program (an antivirus or indexer?). The original is untouched; close it and press UPDATE to continue.", true));
                    }
                    await _req.Delay(step, ct).ConfigureAwait(false);
                    waited += step;
                    step = Math.Min(5000, step * 2);
                }
            }

            try { var pre = new FileInfo(dest); _preMatch = pre.Exists ? (pre.Length, pre.LastWriteTimeUtc.Ticks) : (-1, -1); } catch (Exception) { _preMatch = (-1, -1); }
            _preMatchAt = UpdatePlanner.NowTicks();
            if (!Matches(dest, file))
            {
                // the new file did not read back right: put the previous one back
                var restored = false;
                try
                {
                    if (existed && File.Exists(backup))
                    {
                        if (File.Exists(dest)) _ops.Delete(dest);
                        _ops.Move(backup, dest);
                        restored = true;
                    }
                    else if (!existed)
                    {
                        if (File.Exists(dest)) _ops.Delete(dest);
                        restored = true;
                    }
                }
                catch (Exception) { }
                var stop = R(ApplyOutcome.Failed, file.Path + " did not read back correctly after it was written" + (restored ? "; the previous copy was put back." : "; restoring the previous copy failed, the install needs a repair."), true);
                stop.NeedsRepair = !restored;
                throw new ApplyStop(stop);
            }
            success = true;
        }
        finally
        {
            // the player's read-only mark goes back on whichever file is at the destination now (the new one, or the restored original)
            if (wasReadOnly) { try { if (File.Exists(dest)) File.SetAttributes(dest, File.GetAttributes(dest) | FileAttributes.ReadOnly); } catch (Exception) { } }
            if (success) { try { if (File.Exists(backup)) _ops.Delete(backup); } catch (Exception) { } }
        }
    }

    // File.Replace can fail half way (1175-1177). Look at what is left: put the original back, or accept a destination that already is the new file.
    private bool RecoverAfterReplace(ManifestFile file, string dest, string partPath, string backup, bool existed, out bool done)
    {
        done = false;
        try
        {
            var destExists = File.Exists(dest);
            if (destExists && !File.Exists(partPath) && Matches(dest, file)) { done = true; return true; }
            if (!destExists && File.Exists(backup)) { _ops.Move(backup, dest); }
            else if (destExists && File.Exists(backup) && !File.Exists(partPath) && !Matches(dest, file)) { _ops.Delete(dest); _ops.Move(backup, dest); }
            if (!File.Exists(partPath)) throw new ApplyStop(R(ApplyOutcome.Failed, file.Path + " could not be replaced; the previous copy was kept. Press UPDATE to try again.", true));
            return true;
        }
        catch (ApplyStop) { throw; }
        catch (Exception) { return false; }
    }
}
