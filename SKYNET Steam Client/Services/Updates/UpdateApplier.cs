namespace SKYNET.Client.Services.Updates;

internal enum ApplyOutcome
{
    Done, AlreadyCurrent, LocalNewer, CannotDetermine, SteamManaged, Unsupported, GameRunning, AnotherUpdate, NotSignedIn,
    NoNetwork, NoIndex, ServerBusy, NotEnoughSpace, DiskFull, FileInUse, AccessDenied, PathTooLong, UnsafePath, BadManifest, Cancelled, Failed,
    SteamOpen, SteamStateUnavailable, SteamRecordFailed
}

internal sealed class ApplyResult
{
    public ApplyOutcome Outcome { get; set; }
    public string Message { get; set; } = "";
    /// <summary>The partial work is kept and pressing UPDATE again continues it.</summary>
    public bool Resumable { get; set; }
    /// <summary>A restore did not complete; the install needs a repair before it is played.</summary>
    public bool NeedsRepair { get; set; }
    public int FilesChanged { get; set; }
    public long BytesDownloaded { get; set; }
    public bool Ok => Outcome == ApplyOutcome.Done;
}

/// <summary>Stable code of the step an apply run is in; UI text is derived from it, never compared.</summary>
internal enum ApplyPhase { None, Comparing, Updating, Done }

internal sealed class ApplyProgress
{
    public ApplyPhase Phase { get; set; } = ApplyPhase.None;
    public int FileIndex { get; set; }
    public int FileCount { get; set; }
    public string CurrentFile { get; set; } = "";
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public long BytesDownloaded { get; set; }
    public double BytesPerSecond { get; set; }
    /// <summary>One sentence on why the files are being compared again (a replan or a wait for the server); empty otherwise and while updating.</summary>
    public string Notice { get; set; } = "";
}

internal sealed class ApplyRequest
{
    public string ExePath { get; set; } = "";
    public uint AppId { get; set; }
    public string BaseUrl { get; set; } = "";
    public Func<CancellationToken, Task<string?>> Token { get; set; } = ct => Task.FromResult<string?>(null);
    public Action<ApplyProgress>? Progress { get; set; }
    /// <summary>A prepared client (tests shorten its deadlines); otherwise one is made and disposed here.</summary>
    public UpdateClient? Client { get; set; }
    public IUpdateFileOps Ops { get; set; } = new RealFileOps();
    public Func<IReadOnlyList<ProcessEntry>> Processes { get; set; } = GameBusyGuard.Real;
    /// <summary>Waits; tests replace it with a fake clock.</summary>
    public Func<int, CancellationToken, Task> Delay { get; set; } = (ms, ct) => Task.Delay(ms, ct);
    public long MinMargin { get; set; } = DiskSpace.DefaultMinMargin;
    public int LockWaitMs { get; set; } = 30000;
    /// <summary>Called when the files are all in place and the record is about to be finished (the self-check cuts here).</summary>
    public Action? BeforeFinish { get; set; }
    /// <summary>Receives one line per replan or wait (status, file, manifest ids, elapsed time; never the token). Null in the self-check.</summary>
    public Action<string>? Log { get; set; }
    /// <summary>Set by the window only after the user confirmed closing Steam. Called once by the run, when files are about to change and Steam is running; null: a running Steam stops the run.</summary>
    public Func<CancellationToken, Task<SteamCloseOutcome>>? EnsureSteamClosed { get; set; }
    /// <summary>Is Steam (steam.exe or steamwebhelper.exe) running? Replaced by the self-check.</summary>
    public Func<bool> SteamRunning { get; set; } = SteamProbe.IsRunning;
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;
    /// <summary>Called between the finished files and the write of Steam's state file (the self-check cuts here).</summary>
    public Action? BeforeAcf { get; set; }
    /// <summary>Called with "tmp" and "replaced" inside the write of Steam's state file.</summary>
    public Action<string>? AcfHook { get; set; }
    /// <summary>Folder for per-file backups on another drive, given the bytes it must hold; null when none. The default looks at the temp folder and other fixed drives.</summary>
    public Func<string, long, string?>? AltBackupFolder { get; set; }
    /// <summary>Files the last record vouches for (the same size and write time, and a fingerprint equal to the server's) are not read. False reads every file (the window sets it after a full check found differences).</summary>
    public bool TrustRecord { get; set; } = true;
    /// <summary>Compare the files even when the version and the record say "already current" (the window sets it when the last check found differing files).</summary>
    public bool ForceCompare { get; set; }
}

/// <summary>The settings window's decision on whether UPDATE can be offered, from the last check. Final authority stays with the runner.</summary>
internal static class UpdateGate
{
    public static bool CanUpdate(UpdateStatus? s, out string reason)
    {
        reason = "";
        if (s == null) { reason = "Run a check first."; return false; }
        // a Steam library install is updated only in a layout whose state file can be recorded, and when the server publishes Steam's state
        if (s.ManagedBySteam && !s.SteamUpdateOffered)
        {
            reason = !s.SteamAcfSupported ? "This Steam install is not laid out as steamapps\\common\\<game> with its appmanifest beside it, so SKYNET cannot record an update in Steam. Update it from Steam."
                : "The server does not publish Steam's state for this version, so SKYNET cannot record an update in Steam. Update it from Steam.";
            return false;
        }
        if (s.Unfinished && (s.State == UpdateState.UpToDate || s.State == UpdateState.UpdateAvailable) && !(s.LocalVersion > s.ServerVersion && s.ServerVersion != 0)) return true;
        // same version but a full check (or the exact check by the last record) found different files (a damaged install, or a record that was lost): UPDATE repairs them
        if (s.State == UpdateState.UpdateAvailable && (s.Verified || s.ExactByRecord) && s.ChangedFiles > 0 && s.ServerVersion != 0 && s.LocalVersion == s.ServerVersion) return true;
        // same version, but the server has a newer build than the recorded one (a hotfix): a normal check is enough
        if (s.State == UpdateState.UpdateAvailable && s.HotfixBuild) return true;
        if (s.State != UpdateState.UpdateAvailable) { reason = s.State == UpdateState.UpToDate ? "Nothing to update." : "Not available right now."; return false; }
        if (s.LocalVersion != 0 && s.ServerVersion != 0 && s.LocalVersion >= s.ServerVersion)
        {
            reason = s.LocalVersion == s.ServerVersion ? "You already have the server's version." : "Your install is newer than the server's; SKYNET never installs older versions.";
            return false;
        }
        return true;
    }
}

/// <summary>Applies the server's version onto a local install: only what differs is downloaded, every chunk is verified, each file is swapped atomically.</summary>
internal static class UpdateApplier
{
    public static async Task<ApplyResult> ApplyAsync(ApplyRequest req, CancellationToken ct)
    {
        var run = new ApplyRun(req);
        try
        {
            return await run.ExecuteAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return run.CancelledResult();
        }
    }
}
