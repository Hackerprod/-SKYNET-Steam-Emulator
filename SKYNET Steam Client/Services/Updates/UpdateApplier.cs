namespace SKYNET.Client.Services.Updates;

internal enum ApplyOutcome
{
    Done, AlreadyCurrent, LocalNewer, CannotDetermine, SteamManaged, Unsupported, GameRunning, AnotherUpdate, NotSignedIn,
    NoNetwork, NoIndex, ServerBusy, NotEnoughSpace, DiskFull, FileInUse, AccessDenied, PathTooLong, UnsafePath, BadManifest, Cancelled, Failed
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

internal sealed class ApplyProgress
{
    public string Phase { get; set; } = "";
    public int FileIndex { get; set; }
    public int FileCount { get; set; }
    public string CurrentFile { get; set; } = "";
    public long BytesDone { get; set; }
    public long BytesTotal { get; set; }
    public long BytesDownloaded { get; set; }
    public double BytesPerSecond { get; set; }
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
}

/// <summary>The settings window's decision on whether UPDATE can be offered, from the last check. Final authority stays with the runner.</summary>
internal static class UpdateGate
{
    public static bool CanUpdate(UpdateStatus? s, out string reason)
    {
        reason = "";
        if (s == null) { reason = "Run a check first."; return false; }
        if (s.Unfinished && !s.ManagedBySteam && (s.State == UpdateState.UpToDate || s.State == UpdateState.UpdateAvailable) && !(s.LocalVersion > s.ServerVersion && s.ServerVersion != 0)) return true;
        // same version but a full check found different files (a damaged install, or a record that was lost): UPDATE repairs them
        if (!s.ManagedBySteam && s.State == UpdateState.UpdateAvailable && s.Verified && s.ChangedFiles > 0 && s.ServerVersion != 0 && s.LocalVersion == s.ServerVersion) return true;
        if (s.ManagedBySteam) { reason = "This install belongs to Steam: update it from Steam. SKYNET only checks."; return false; }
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
