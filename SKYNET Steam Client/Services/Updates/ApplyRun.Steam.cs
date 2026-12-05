using System.Globalization;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

/// <summary>
/// The Steam part of a run: an install owned by a Steam library whose layout allows it is updated like any other and, once every
/// file is verified, Steam's own state file is made to say so. Steam must be closed while files change (steam.exe and steamwebhelper.exe; the
/// window may close it first, see <see cref="ApplyRequest.EnsureSteamClosed"/>), it is looked at again before every file swap and right before the state file is written. A cut between the files and the state file
/// leaves a record that the next UPDATE finishes (the version guard does not skip that step).
/// </summary>
internal sealed partial class ApplyRun
{
    private string? _acfPath;
    private SteamAcfWriter? _writer;
    private InfoResult? _info;
    private bool _acfOnly;
    // length and write time of every manifest file at the moment it was last verified (hashed when planned, or after its own swap)
    private Dictionary<string, (long Size, long Ticks)> _stats = new(StringComparer.OrdinalIgnoreCase);
    // when each of those was verified (clock ticks before the read; long.MaxValue for a file an earlier record vouches for)
    private Dictionary<string, long> _verifiedAt = new(StringComparer.OrdinalIgnoreCase);

    private const string SteamOpenMessage = "Close Steam and press UPDATE again. Steam's helper (steamwebhelper) can take a few seconds to exit after the window closes.";

    // The close step's message travels with its key, so the window can show it in the interface language.
    private static ApplyResult Keep(ApplyResult r, SteamCloseOutcome o) { r.MessageKey = o.MessageKey; r.MessageArgs = o.MessageArgs; return r; }

    private bool SteamMode => _acfPath != null;

    private void CheckSteam()
    {
        if (SteamMode && _req.SteamRunning())
            throw new ApplyStop(R(ApplyOutcome.SteamOpen, "Steam is running. Close it and press UPDATE to continue; nothing more was changed. (steamwebhelper can take a few seconds to exit.)", true));
    }

    /// <summary>Called at the start: an install owned by Steam is updated only in a layout whose state file can be recorded.</summary>
    private ApplyResult? SteamEntry()
    {
        if (!UpdateLayout.IsSteamManaged(_root, _req.AppId)) return null;
        _acfPath = UpdateLayout.FindSteamAcf(_root, _req.AppId);
        if (_acfPath == null)
            return R(ApplyOutcome.SteamManaged, "This Steam install is not laid out as steamapps\\common\\<game> with its appmanifest beside it, so SKYNET cannot record an update in Steam. Update it from Steam.");
        _writer = new SteamAcfWriter(_req.SteamRunning, _req.Now, _req.AcfHook);
        // with a confirmed close the decision is deferred to the moment files are about to change
        if (_req.EnsureSteamClosed == null && _req.SteamRunning()) return R(ApplyOutcome.SteamOpen, SteamOpenMessage);
        return null;
    }

    /// <summary>Right before the first file changes (and before the state-file-only step): Steam is closed through the confirmed request. Null: go on (CheckSteam still decides before every swap).</summary>
    private async Task<ApplyResult?> EnsureSteamClosedAsync(CancellationToken ct)
    {
        if (!SteamMode || _req.EnsureSteamClosed == null || !_req.SteamRunning()) return null;
        // a game started from Steam since the start of the run: Steam is not closed under it
        var busy = Busy(true);
        if (busy != null) return R(ApplyOutcome.GameRunning, "The game was started (" + busy + "), so Steam was not closed. Close the game and press UPDATE again.", true);
        var o = await _req.EnsureSteamClosed(ct).ConfigureAwait(false);
        switch (o.Result)
        {
            case SteamCloseResult.Closed:
            case SteamCloseResult.NotRunning: return null;
            case SteamCloseResult.Cancelled: return Keep(R(ApplyOutcome.Cancelled, o.Message, true), o);
            default: return Keep(R(ApplyOutcome.SteamOpen, o.Message, true), o);
        }
    }

    // Steam install: what the version guard decides is refined by what Steam's state file says.
    private GuardResult SteamGuard(GuardResult g)
    {
        _acfOnly = false;
        if (g.Verdict == GuardVerdict.Proceed)
        {
            // files are going to change: Steam's state must be publishable and writable first, so nothing is touched that cannot be recorded
            if (_info?.Steam == null)
                return new GuardResult { Verdict = GuardVerdict.Blocked, Message = "The server does not publish Steam's state for this version, so SKYNET cannot record an update in Steam. Update it from Steam; nothing was changed." };
            var plan = _writer!.Plan(_acfPath!, _info.Steam);
            if (plan.Status == AcfPatchStatus.Refused)
                return new GuardResult { Verdict = GuardVerdict.Blocked, Message = plan.Reason + " Nothing was changed." };
            return g;
        }
        if (g.Verdict == GuardVerdict.AlreadyCurrent && _info?.Steam != null)
        {
            // the files are the server's version: if Steam's state file still lags (a cut after the files, or Steam at an older build) only that step is left
            var plan = _writer!.Plan(_acfPath!, _info.Steam);
            if (plan.Status == AcfPatchStatus.Patch) { _acfOnly = true; return new GuardResult { Verdict = GuardVerdict.Proceed }; }
        }
        return g;
    }

    // The files are all in place: record it in Steam. The files of this run were verified one by one as they were swapped and the planning pass
    // hashed every other file; here each file is looked at once more (present, right size) before Steam is told.
    private ApplyResult RecordSteam(ApplyResult done)
    {
        try
        {
            _req.BeforeAcf?.Invoke();
            CheckSteam();
            var busy = Busy(true);
            if (busy != null) return R(ApplyOutcome.GameRunning, "The game was started while updating (" + busy + "). Close it and press UPDATE to continue.", true);
            // every file must still be what was verified: same length and write time (a stat), and a file that differs is hashed again
            foreach (var f in _manifest.Files)
            {
                var ok = false;
                if (ContentPathRules.TryResolve(_root, f.Path, out var path))
                {
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length == f.Size)
                            ok = (_stats.TryGetValue(f.Path, out var s) && s.Size == fi.Length && s.Ticks == fi.LastWriteTimeUtc.Ticks) || Matches(path, f);
                    }
                    catch (Exception) { ok = false; }
                }
                if (!ok) return R(ApplyOutcome.SteamRecordFailed, "A file changed while updating (" + ShortPath(f.Path) + "), so Steam's state file was left alone. Press UPDATE again.", true);
            }
            var wr = _writer!.Write(_acfPath!, Path.Combine(InstallRecord.Folder(_root), "acf-backup"), _info!.Steam!);
            if (!wr.Ok)
                return R(wr.Status == AcfWriteStatus.SteamOpen || wr.Status == AcfWriteStatus.Locked ? ApplyOutcome.SteamOpen : ApplyOutcome.SteamRecordFailed,
                    (done.FilesChanged > 0 ? "The files are updated, but " : "The files already match, but ") + char.ToLowerInvariant(wr.Message[0]) + wr.Message.Substring(1) + " Nothing else is needed: press UPDATE again once that is fixed.", true);
            var h = InstallRecord.ReadHeader(_root);
            if (h != null && h.SteamPending) { h.SteamPending = false; InstallRecord.WriteHeader(_root, _req.AppId, h); }
            done.Message += " Steam's state file now says this version; you can open Steam.";
            return done;
        }
        catch (ApplyStop stop) { return stop.Result; }
    }

    // Only the Steam step is left (files already match the server).
    private ApplyResult AcfOnly(ApplyResult? lockFailure)
    {
        if (lockFailure != null) return lockFailure;
        try { CheckSteam(); } catch (ApplyStop stop) { return stop.Result; }
        var h = InstallRecord.ReadHeader(_root) ?? new InstallHeader();
        if (!h.SteamPending && InstallRecord.ReadHeader(_root) != null)
        {
            h.SteamPending = true;
            try { InstallRecord.WriteHeader(_root, _req.AppId, h); } catch (Exception) { }
        }
        var done = new ApplyResult { Outcome = ApplyOutcome.Done, FilesChanged = 0, Message = "Every file already matches the server's version " + (_manifest.ClientVersion != 0 ? _manifest.ClientVersion : _info!.ClientVersion).ToString(CultureInfo.InvariantCulture) + "." };
        return RecordSteam(done);
    }
}
