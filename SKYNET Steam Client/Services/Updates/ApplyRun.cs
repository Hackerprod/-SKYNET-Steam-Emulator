using System.Diagnostics;
using System.Globalization;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

internal sealed class ApplyStop : Exception
{
    public ApplyStop(ApplyResult result) : base(result.Message) { Result = result; }
    public ApplyResult Result { get; }
}

internal sealed class ReplanException : Exception
{
    public ReplanException(string why, ServerAnswer answer = ServerAnswer.Gone, int status = 0, string served = "") : base(why) { Answer = answer; Status = status; Served = served; }
    public ServerAnswer Answer { get; }
    /// <summary>The HTTP status that caused it (0 when it was not a single response).</summary>
    public int Status { get; }
    /// <summary>The manifest id the server said it serves now, when it said.</summary>
    public string Served { get; }
}

/// <summary>One execution of an update: guards, plan, files in order, finish. Everything that can stop it throws <see cref="ApplyStop"/>.</summary>
internal sealed partial class ApplyRun
{
    private readonly ApplyRequest _req;
    private readonly IUpdateFileOps _ops;
    private string _root = "";
    private string _bearer = "";
    private UpdateClient _client = null!;
    private FileStream? _lock;
    private ApplyJournal? _journal;
    private ClientManifest _manifest = null!;
    private int _filesTotal, _fileIndex;
    private long _bytesTotal, _bytesDone, _downloaded;
    private string _current = "";
    private ApplyPhase _phase = ApplyPhase.None;
    private bool _headerWritten;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastReportMs = -1000, _speedAtMs;
    private long _speedAtBytes;
    private double _speed;
    private long _lastBusyMs = -10000;
    private string _lastReplan = "";
    private string _notice = "";
    // between the files being compared (cached per run, so a replan reads only what changed)
    private readonly HashCache _hashes = new();
    private int _replans;
    private int _indexWaitedMs;

    /// <summary>How long a replan waits for the server to finish re-reading its files, and how often it asks (the self-check shortens them).</summary>
    internal static int IndexWaitMs = 10 * 60 * 1000;
    internal static int IndexPollMs = 5000;

    /// <summary>How often the process list is read while files are being replaced (the self-check sets 0).</summary>
    internal static int BusyThrottleMs = 2000;

    public ApplyRun(ApplyRequest req) { _req = req; _ops = req.Ops; }

    private static ApplyResult R(ApplyOutcome o, string message, bool resumable = false) => new ApplyResult { Outcome = o, Message = message, Resumable = resumable };

    public ApplyResult CancelledResult()
    {
        try { _journal?.Flush(true); } catch (Exception) { }
        return R(ApplyOutcome.Cancelled, "Update paused. Press UPDATE to continue where it stopped.", true);
    }

    public async Task<ApplyResult> ExecuteAsync(CancellationToken ct)
    {
        var root = _req.AppId == 0 ? null : UpdateLayout.FindRoot(_req.ExePath);
        if (root == null) return R(ApplyOutcome.Unsupported, "Only a Dota 2 install (a folder with game\\dota\\steam.inf above the exe) can be updated.");
        _root = root;
        var steamStop = SteamEntry();
        if (steamStop != null) return steamStop;
        var busy = Busy(true);
        if (busy != null) return R(ApplyOutcome.GameRunning, "Close the game or the dedicated server first (" + busy + " is running).");

        var bearer = await _req.Token(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(bearer)) return R(ApplyOutcome.NotSignedIn, "Sign in on the SKYNET web page first.");
        _bearer = bearer!;

        var own = _req.Client == null ? new UpdateClient(_req.BaseUrl) : null;
        _client = _req.Client ?? own!;
        try
        {
            return await RunAsync(ct).ConfigureAwait(false);
        }
        catch (ApplyStop stop)
        {
            try { _journal?.Flush(true); } catch (Exception) { }
            if (stop.Result.NeedsRepair) MarkState("needs-repair");
            return stop.Result;
        }
        finally
        {
            own?.Dispose();
            try { _lock?.Dispose(); } catch (Exception) { }
            DropAltBackups();
        }
    }

    private string? Busy(bool force)
    {
        if (!force && _clock.ElapsedMilliseconds - _lastBusyMs < BusyThrottleMs) return null;
        _lastBusyMs = _clock.ElapsedMilliseconds;
        return GameBusyGuard.FindBusy(_root, _req.Processes());
    }

    private async Task<ApplyResult> RunAsync(CancellationToken ct)
    {
        var replans = 0;
        _replans = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var info = await _client.GetInfoAsync(_req.AppId, _bearer, ct).ConfigureAwait(false);
            _info = info;
            var answer = FromAnswer(info.Answer, out var stopResult);
            if (stopResult != null) return stopResult;
            if (info.State == "refreshing") return R(ApplyOutcome.ServerBusy, "The server is updating the game. Try again in a few minutes.");
            if (info.ManifestId.Length == 0 || (info.State != "ready" && info.State != "indexing")) return R(ApplyOutcome.NoIndex, "The server has not indexed this game yet.");

            // after a replan the server may still be re-reading its files (the manifest id is about to change again): wait, do not hash against it
            if (replans > 0 && info.State == "indexing")
            {
                if (_indexWaitedMs >= IndexWaitMs) return R(ApplyOutcome.ServerBusy, "The server is still re-reading its files. Try again in a few minutes.", true);
                BeginReading("The server is re-reading its files; waiting for it.");
                if (_indexWaitedMs == 0) LogLine("waiting for the server to finish indexing (manifest " + info.ManifestId + ")");
                await _req.Delay(IndexPollMs, ct).ConfigureAwait(false);
                _indexWaitedMs += IndexPollMs;
                continue;
            }

            var g = Guard(info.ClientVersion, info.BuildId);
            if (!g.Proceed) return FromGuard(g);

            var m = await _client.GetManifestAsync(_req.AppId, info.ManifestId, _bearer, ct).ConfigureAwait(false);
            if (m.Answer == ServerAnswer.Gone || m.Answer == ServerAnswer.NotFound || m.Answer == ServerAnswer.Busy || m.Answer == ServerAnswer.RateLimited)
            {
                _lastReplan = "manifest " + info.ManifestId + " answered " + m.Answer;
                if (++replans > 3) return R(ApplyOutcome.ServerBusy, "The server is updating the game. Try again in a few minutes.");
                _replans = replans;
                LogLine("replan " + replans + ": " + _lastReplan);
                BeginReading(ReplanNotice(m.Answer));
                await _req.Delay(Backoff(replans), ct).ConfigureAwait(false);
                continue;
            }
            if (m.Answer == ServerAnswer.Bad && m.Error.Length > 0) return R(ApplyOutcome.BadManifest, "The server's file list was refused: " + m.Error + ".");
            answer = FromAnswer(m.Answer, out stopResult);
            if (stopResult != null) return stopResult;

            var manifest = m.Manifest!;
            g = Guard(manifest.ClientVersion != 0 ? manifest.ClientVersion : info.ClientVersion, info.BuildId);
            if (!g.Proceed) return FromGuard(g);

            try
            {
                return await ApplyManifestAsync(info, manifest, ct).ConfigureAwait(false);
            }
            catch (ReplanException rex)
            {
                _lastReplan = rex.Message;
                if (++replans > 3) return R(ApplyOutcome.ServerBusy, "The server is updating the game. Try again in a few minutes.", true);
                _replans = replans;
                LogLine("replan " + replans + ": " + rex.Message + (rex.Status != 0 ? " (HTTP " + rex.Status + ")" : "") + "; held manifest " + _manifest.ManifestId
                    + (rex.Served.Length > 0 ? ", server now serves " + rex.Served : ""));
                try { _journal?.Flush(true); } catch (Exception) { }
                BeginReading(ReplanNotice(rex.Answer));
                await _req.Delay(Backoff(replans), ct).ConfigureAwait(false);
            }
        }
    }

    private static string ReplanNotice(ServerAnswer answer)
    {
        switch (answer)
        {
            case ServerAnswer.Gone: return "The server's file list changed; comparing again.";
            case ServerAnswer.Busy: return "The server was busy re-reading its files; comparing again.";
            case ServerAnswer.RateLimited: return "The server asked to slow down; comparing again.";
            default: return "The server no longer lists a file; comparing again.";
        }
    }

    // The next thing the person sees is the comparison again: no file or size line of the earlier download is left behind.
    private void BeginReading(string notice)
    {
        _phase = ApplyPhase.Comparing;
        _notice = notice;
        _current = ""; _fileIndex = 0; _filesTotal = 0; _bytesDone = 0;
        Report(true);
    }

    private void LogLine(string text)
    {
        var log = _req.Log;
        if (log == null) return;
        try { log("update " + _req.AppId + " " + text + " [" + _clock.ElapsedMilliseconds + " ms]"); } catch (Exception) { }
    }

    private static int Backoff(int attempt) => attempt <= 1 ? 1000 : attempt == 2 ? 3000 : 9000;

    // No usable record while the install is the server's version: nothing is known about how it got there.
    private bool _recordUnknown;
    // the header says an update was not finished: it is completed by the normal path, never answered "already current"
    private bool _unfinished;
    // files this run swapped in (the launcher installed them)
    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);

    // Criterion for "already current". A readable, clean record plus an equal steam.inf is enough. An unfinished record (steam.inf may already be the
    // new one) or a missing/unreadable record is not: the files are then compared by hash (repair mode), because a size or version look cannot prove them.
    // The by-size check of the settings window stays the quick first look; when a full check finds differences UPDATE is enabled whatever the record says.
    // With nothing found by that hash pass a record-less install is reported as current without writing anything.
    private GuardResult Guard(uint serverVersion, ulong serverBuild)
    {
        var header = InstallRecord.ReadHeader(_root);
        var g = VersionGuard.Evaluate(UpdateLayout.ReadClientVersion(_root), header?.ClientVersion ?? 0, header?.BuildId ?? 0, serverVersion, serverBuild);
        var unfinished = header != null && (header.State == "updating" || header.State == "needs-repair");
        _unfinished = unfinished;
        if (g.Verdict == GuardVerdict.AlreadyCurrent && (unfinished || header == null || _req.ForceCompare))
        {
            _recordUnknown = header == null;
            g = new GuardResult { Verdict = GuardVerdict.Proceed };
        }
        else if (unfinished && g.Verdict == GuardVerdict.LocalNewer) g.Message += " An earlier update was not finished and cannot be completed from this server; you can still launch the game anyway.";
        return SteamMode ? SteamGuard(g) : g;
    }

    private static ApplyResult FromGuard(GuardResult g)
    {
        switch (g.Verdict)
        {
            case GuardVerdict.AlreadyCurrent: return R(ApplyOutcome.AlreadyCurrent, g.Message);
            case GuardVerdict.LocalNewer: return R(ApplyOutcome.LocalNewer, g.Message);
            case GuardVerdict.Blocked: return R(ApplyOutcome.SteamStateUnavailable, g.Message);
            default: return R(ApplyOutcome.CannotDetermine, g.Message);
        }
    }

    private static ServerAnswer FromAnswer(ServerAnswer a, out ApplyResult? stop)
    {
        stop = null;
        switch (a)
        {
            case ServerAnswer.Ok: break;
            case ServerAnswer.Offline: stop = R(ApplyOutcome.NoNetwork, "Cannot reach the server.", true); break;
            case ServerAnswer.Unauthorized: stop = R(ApplyOutcome.NotSignedIn, "Sign in on the SKYNET web page first."); break;
            case ServerAnswer.Busy:
            case ServerAnswer.Gone: stop = R(ApplyOutcome.ServerBusy, "The server is updating the game. Try again in a few minutes."); break;
            case ServerAnswer.NotFound: stop = R(ApplyOutcome.NoIndex, "The server does not offer this game."); break;
            case ServerAnswer.RateLimited: stop = R(ApplyOutcome.ServerBusy, "The server asked to slow down. Wait a moment and try again.", true); break;
            case ServerAnswer.Forbidden: stop = R(ApplyOutcome.Failed, "The server refused this session."); break;
            default: stop = R(ApplyOutcome.Failed, "The server sent an answer the launcher cannot use."); break;
        }
        return a;
    }

    private async Task<ApplyResult> ApplyManifestAsync(InfoResult info, ClientManifest full, CancellationToken ct)
    {
        _manifest = full.Without(f => ContentExclusions.IsExcluded(f.Path));
        var cache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (PathSafety.HasReparse(_root, InstallRecord.Folder(_root)))
            return R(ApplyOutcome.UnsafePath, "The update folder is a link or junction, so nothing was changed.");
        // Windows paths over 259 characters are not handled: refused up front, before anything is written
        var stagingLen = Path.Combine(InstallRecord.Folder(_root), "staging").Length + 1 + 16 + ".part".Length;
        if (stagingLen > MaxPath)
            return R(ApplyOutcome.PathTooLong, "The install folder path is too long for the update's staging area (over " + MaxPath + " characters), so nothing was changed.");
        foreach (var f in _manifest.Files)
        {
            if (_root.TrimEnd('\\').Length + 1 + f.Path.Length > MaxPath)
                return R(ApplyOutcome.PathTooLong, "The path of " + ShortPath(f.Path) + " is too long for Windows (over " + MaxPath + " characters), so nothing was changed.");
            if (!ContentPathRules.TryResolve(_root, f.Path, out var path))
                return R(ApplyOutcome.PathTooLong, "The path of " + ShortPath(f.Path) + " cannot be used inside this folder, so nothing was changed.");
            if (PathSafety.HasReparse(_root, path, cache))
                return R(ApplyOutcome.UnsafePath, "A folder of the install is a link or junction, so nothing was changed.");
        }

        _phase = ApplyPhase.Comparing;
        _current = ""; _fileIndex = 0; _filesTotal = 0;
        _bytesTotal = _manifest.TotalBytes;
        _bytesDone = 0;
        var record = TrustedRecord();
        if (record == null && _req.TrustRecord && _notice.Length == 0) _notice = "Comparing every file with the server's list (the first comparison of an install reads all of them; later ones skip files that did not change).";
        var plan = await Task.Run(() => UpdatePlanner.PlanByHash(_manifest, _root, (d, t) => { _bytesDone = d; Report(false); }, ct, _hashes, record, (trusted, files, bytes) =>
        {
            _bytesTotal = bytes;
            if (trusted > 0) { _notice = trusted + " of " + files + " files are unchanged since they were last verified (size and modification time) and are not read."; Report(true); }
        }), ct).ConfigureAwait(false);
        if (plan == null) return R(ApplyOutcome.UnsafePath, "A path of the file list does not fit in this folder, so nothing was changed.");
        LogLine("compare: " + plan.Trusted + " unchanged since last verified (not read), " + plan.Read + " read, " + plan.Changed + " differ" + (record == null ? ", no usable record" : ""));
        _bytesDone = 0;
        _stats = plan.Matched;
        _verifiedAt = plan.VerifiedAt;
        if (plan.ChangedList.Count == 0 && (_recordUnknown || _acfOnly || (_req.ForceCompare && !_unfinished)))
        {
            // every file matches: keep what was learned (the record only, never game files or the install header), when no other launcher holds the folder
            if (TakeLock() == null)
            {
                try { InstallRecord.SaveObservedRows(_root, InstallRecord.VerifiedRows(_root, _manifest.Files, _stats, _verifiedAt, InstallRecord.ReadRecord(_root))); } catch (Exception) { }
            }
            if (!_acfOnly) return R(ApplyOutcome.AlreadyCurrent, "You already have the server's version, and every file matches it.");
            // every file matches (just hashed): only Steam's state file lags
            var again = Guard(_manifest.ClientVersion != 0 ? _manifest.ClientVersion : info.ClientVersion, info.BuildId);
            if (!again.Proceed) return FromGuard(again);
            if (!_acfOnly) return R(ApplyOutcome.AlreadyCurrent, "You already have the server's version, and every file matches it.");
            var acfLock = TakeLock();
            if (acfLock == null) { var stopAcf = await EnsureSteamClosedAsync(ct).ConfigureAwait(false); if (stopAcf != null) return stopAcf; }
            return AcfOnly(acfLock);
        }

        var staging = Path.Combine(InstallRecord.Folder(_root), "staging");
        long existing = 0;
        foreach (var p in plan.ChangedList)
        {
            try
            {
                var part = new FileInfo(Path.Combine(staging, ApplyJournal.PartId(p.File.Path) + ".part"));
                if (part.Exists) existing += part.Length;
            }
            catch (Exception) { }
        }
        var required = DiskSpace.Required(plan, existing, _req.MinMargin);
        var free = _ops.FreeSpace(_root);
        _altDir = null;
        if (plan.ChangedList.Count > 0 && free < required)
        {
            // Not enough for the cautious figure (a second copy of the biggest file): if the growth plus the biggest file still fits and another local
            // drive can hold the backups, each file's backup is kept there instead (copied, and moved back on a rollback).
            var cross = DiskSpace.RequiredCross(plan, existing, _req.MinMargin);
            var altNeed = DiskSpace.LargestLocal(plan) + DiskSpace.PerFileSlack;
            if (free >= cross) _altDir = _req.AltBackupFolder != null ? _req.AltBackupFolder(_root, altNeed) : AltBackup.Find(_root, altNeed, _ops);
            if (_altDir == null)
                return R(ApplyOutcome.NotEnoughSpace, "The update needs " + UpdateStatus.Size(required) + " free on " + DriveName() + " and there is " + UpdateStatus.Size(free) + ". Free some space and try again.");
        }

        // The server may have re-read its files while they were compared (a long hash): a changed manifest id is a replan now, cheap thanks to the cache,
        // not a cut in the middle of the download.
        var served = await _client.GetInfoAsync(_req.AppId, _bearer, ct).ConfigureAwait(false);
        if (served.Answer == ServerAnswer.Ok && served.ManifestId.Length > 0 && !string.Equals(served.ManifestId, _manifest.ManifestId, StringComparison.Ordinal))
            throw new ReplanException("the server now serves manifest " + served.ManifestId + " instead of " + _manifest.ManifestId, ServerAnswer.Gone, 0, served.ManifestId);

        // before anything is written: the version guard once more, with the manifest that will be applied
        var g = Guard(_manifest.ClientVersion != 0 ? _manifest.ClientVersion : info.ClientVersion, info.BuildId);
        if (!g.Proceed) return FromGuard(g);

        var lockFailure = TakeLock();
        if (lockFailure != null) return lockFailure;
        var steamStop = await EnsureSteamClosedAsync(ct).ConfigureAwait(false);
        if (steamStop != null) return steamStop;

        var prev = InstallRecord.ReadHeader(_root) ?? new InstallHeader();
        var fromVersion = UpdateLayout.ReadClientVersion(_root);
        var header = new InstallHeader
        {
            ManifestId = prev.ManifestId, ClientVersion = prev.ClientVersion, BuildId = prev.BuildId,
            FromVersion = prev.State == "updating" && prev.FromVersion != 0 ? prev.FromVersion : fromVersion,
            State = "updating", TargetManifestId = _manifest.ManifestId, TargetVersion = _manifest.ClientVersion != 0 ? _manifest.ClientVersion : info.ClientVersion,
            UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
        };
        InstallRecord.WriteHeader(_root, _req.AppId, header);
        _headerWritten = true;

        _journal = new ApplyJournal(_root);
        _journal.Load();
        Directory.CreateDirectory(staging);
        var keep = new HashSet<string>(plan.ChangedList.Select(p => ApplyJournal.PartId(p.File.Path) + ".part"), StringComparer.OrdinalIgnoreCase);
        foreach (var leftover in Directory.GetFiles(staging, "*.part"))
            if (!keep.Contains(Path.GetFileName(leftover))) { try { _ops.Delete(leftover); } catch (Exception) { } }
        Directory.CreateDirectory(Path.Combine(InstallRecord.Folder(_root), "backup"));

        // steam.inf is the last file confirmed: a cut leaves an install that still reads as behind and can resume
        var ordered = DiskSpace.InApplyOrder(plan.ChangedList);
        _filesTotal = ordered.Count;
        _bytesTotal = ordered.Sum(p => p.File.Size);
        _phase = ApplyPhase.Updating;
        _notice = "";
        try
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                _fileIndex = i + 1;
                await ProcessFileAsync(ordered[i], ct).ConfigureAwait(false);
            }
            try
            {
                CheckSteam();
                _req.BeforeFinish?.Invoke();
                var done = Finish(info, full, header, ordered.Count);
                return SteamMode ? RecordSteam(done) : done;
            }
            catch (Exception ex) when (!(ex is ApplyStop) && !(ex is OperationCanceledException))
            {
                // the files are in place but the record is not finished: it stays "updating", so UPDATE verifies and finishes it
                throw new ApplyStop(R(ApplyOutcome.Failed, "The files were updated but the record could not be finished (" + ex.Message + "). Press UPDATE to finish it.", true));
            }
        }
        finally
        {
            try { _journal.Flush(true); } catch (Exception) { }
        }
    }

    // An interrupted update is fine for trust (every row is judged by its own file); a repair-needed or unreadable install reads everything.
    private IReadOnlyDictionary<string, InstallRecord.RecordRow>? TrustedRecord() => _req.TrustRecord ? InstallRecord.ReadTrusted(_root, true) : null;

    private ApplyResult? TakeLock()
    {
        try
        {
            Directory.CreateDirectory(InstallRecord.Folder(_root));
            _lock ??= new FileStream(Path.Combine(InstallRecord.Folder(_root), "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            var code = ex.HResult & 0xFFFF;
            if (code == 32 || code == 33) return R(ApplyOutcome.AnotherUpdate, "Another launcher is updating this install.");
            return R(ApplyOutcome.Failed, "The update folder could not be prepared: " + ex.Message);
        }
    }

    // per-file backups on another drive (see AltBackup); null while they stay beside the game
    private string? _altDir;

    private void DropAltBackups()
    {
        if (_altDir == null) return;
        try { Directory.Delete(_altDir, true); } catch (Exception) { }
        // the folders made for it go too when nothing else is in them (skynet-update-backup, and SKYNET-update-tmp on a drive root)
        try
        {
            var parent = Path.GetDirectoryName(_altDir);
            if (parent != null && string.Equals(Path.GetFileName(parent), "skynet-update-backup", StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(parent, false);
                var top = Path.GetDirectoryName(parent);
                if (top != null && string.Equals(Path.GetFileName(top), "SKYNET-update-tmp", StringComparison.OrdinalIgnoreCase)) Directory.Delete(top, false);
            }
        }
        catch (Exception) { }
        _altDir = null;
    }

    private const int MaxPath = 259;

    private static string ShortPath(string rel) => rel.Length <= 60 ? rel : rel.Substring(0, 28) + "..." + rel.Substring(rel.Length - 29);

    private string DriveName()
    {
        try { return Path.GetPathRoot(_root) ?? _root; } catch (Exception) { return _root; }
    }

    private void MarkState(string state)
    {
        if (!_headerWritten) return;
        try
        {
            var h = InstallRecord.ReadHeader(_root) ?? new InstallHeader();
            h.State = state;
            h.UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            InstallRecord.WriteHeader(_root, _req.AppId, h);
        }
        catch (Exception) { }
    }

    private ApplyResult Finish(InfoResult info, ClientManifest full, InstallHeader header, int changed)
    {
        // delete only what an earlier update of this launcher installed and the new manifest no longer lists
        var previous = InstallRecord.ReadFiles(_root);
        // rows a check wrote were never installed by an update: they are not deleted (unreadable marks: nothing is deleted)
        var observed = InstallRecord.ReadObserved(_root);
        if (previous != null && observed != null)
        {
            var current = new HashSet<string>(full.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            var cache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in previous)
            {
                if (current.Contains(kv.Key) || observed.Contains(kv.Key) || ContentExclusions.IsExcluded(kv.Key) || !ContentPathRules.TryResolve(_root, kv.Key, out var path)) continue;
                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists || (fi.Attributes & FileAttributes.Directory) != 0 || PathSafety.HasReparse(_root, path, cache)) continue;
                    if (fi.Length != kv.Value.Size || fi.LastWriteTimeUtc.Ticks != kv.Value.Ticks) continue; // changed by the user since: not ours to delete
                    _ops.Delete(path);
                }
                catch (Exception) { }
            }
        }

        var list = InstallRecord.VerifiedRows(_root, _manifest.Files, _stats, _verifiedAt, null);
        // a mark stays unless this update wrote the file itself
        var listed = new HashSet<string>(_manifest.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        InstallRecord.WriteObserved(_root, (observed ?? listed).Where(p => !_written.Contains(p) && listed.Contains(p)).ToList());
        InstallRecord.WriteFiles(_root, list);

        header.ManifestId = _manifest.ManifestId;
        header.ClientVersion = _manifest.ClientVersion != 0 ? _manifest.ClientVersion : info.ClientVersion;
        header.BuildId = info.BuildId;
        header.State = "clean";
        header.SteamPending = SteamMode;
        header.TargetManifestId = "";
        header.TargetVersion = 0;
        header.UpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        InstallRecord.WriteHeader(_root, _req.AppId, header);

        try { _journal?.Flush(true); } catch (Exception) { }
        foreach (var name in new[] { "staging", "backup" })
        {
            try { Directory.Delete(Path.Combine(InstallRecord.Folder(_root), name), true); } catch (Exception) { }
        }
        try { File.Delete(Path.Combine(InstallRecord.Folder(_root), "journal.json")); } catch (Exception) { }

        _phase = ApplyPhase.Done;
        Report(true);
        return new ApplyResult
        {
            Outcome = ApplyOutcome.Done, FilesChanged = changed, BytesDownloaded = _downloaded,
            Message = changed == 0 ? "The unfinished update was completed: every file matches the server's version " + header.ClientVersion + "." : "Updated to version " + header.ClientVersion + ": " + changed + (changed == 1 ? " file" : " files") + " changed, " + UpdateStatus.Size(_downloaded) + " downloaded."
        };
    }

    private void Report(bool force)
    {
        var cb = _req.Progress;
        if (cb == null) return;
        var now = _clock.ElapsedMilliseconds;
        if (!force && now - _lastReportMs < 100) return;
        _lastReportMs = now;
        if (now - _speedAtMs >= 1000)
        {
            var inst = (_downloaded - _speedAtBytes) * 1000.0 / Math.Max(1, now - _speedAtMs);
            _speed = _speed == 0 ? inst : _speed * 0.5 + inst * 0.5;
            _speedAtMs = now;
            _speedAtBytes = _downloaded;
        }
        cb(new ApplyProgress { Phase = _phase, FileIndex = _fileIndex, FileCount = _filesTotal, CurrentFile = _current, BytesDone = _bytesDone, BytesTotal = _bytesTotal, BytesDownloaded = _downloaded, BytesPerSecond = _speed, Notice = _phase == ApplyPhase.Comparing ? _notice : "" });
    }
}
