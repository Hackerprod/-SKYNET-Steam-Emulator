using System.Globalization;

namespace SKYNET.Client.Services.Updates;

internal enum UpdateState { Unsupported, UpToDate, UpdateAvailable, NoIndex, ServerUpdating, NoNetwork, NotSignedIn, Error }

internal sealed class UpdateStatus
{
    public UpdateState State { get; set; }
    public bool ManagedBySteam { get; set; }
    /// <summary>The install is a Steam library folder whose state file SKYNET can record an update in.</summary>
    public bool SteamAcfSupported { get; set; }
    /// <summary>A Steam install that UPDATE may change: the layout is supported and the server publishes Steam's state.</summary>
    public bool SteamUpdateOffered { get; set; }
    public bool Verified { get; set; }
    /// <summary>An update begun by this launcher was not finished (install.json says updating or needs-repair).</summary>
    public bool Unfinished { get; set; }
    public uint LocalVersion { get; set; }
    public uint ServerVersion { get; set; }
    public int MissingFiles { get; set; }
    public int ChangedFiles { get; set; }
    /// <summary>The quick check compared the files with the record of what was last verified (fingerprints, sizes, write times) instead of only their sizes. Verified stays false.</summary>
    public bool ExactByRecord { get; set; }
    /// <summary>Exact quick check: files unchanged since they were last verified and equal to the server's.</summary>
    public int UnchangedFiles { get; set; }
    /// <summary>Exact quick check: files that cannot be judged without reading them (no row, or a size or write time other than recorded).</summary>
    public int UnverifiedFiles { get; set; }
    /// <summary>Of the unverified files, those whose recorded content is not the server's.</summary>
    public int ProbablyDifferFiles { get; set; }
    /// <summary>A full check that found nothing wrong saved what it verified in the launcher's own record (under .skynet-update, never game files).</summary>
    public bool RecordWritten { get; set; }
    public long DownloadBytes { get; set; }
    /// <summary>The build id install.json recorded for the applied update (0: no record or unknown).</summary>
    public ulong RecordedBuild { get; set; }
    /// <summary>The build id the server publishes (0: unknown).</summary>
    public ulong ServerBuild { get; set; }
    /// <summary>Same ClientVersion, but the server has a newer build than the one this launcher applied (a hotfix). Needs known builds and a finished record.</summary>
    public bool HotfixBuild => !Unfinished && LocalVersion != 0 && LocalVersion == ServerVersion && RecordedBuild != 0 && ServerBuild != 0 && RecordedBuild < ServerBuild;
    public string Detail { get; set; } = "";
    public string Root { get; set; } = "";
    public bool Behind => LocalVersion != 0 && ServerVersion != 0 && LocalVersion < ServerVersion;

    public static string Size(long bytes)
    {
        const double mb = 1024.0 * 1024.0;
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (mb * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        return (bytes / mb).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
    }

    /// <summary>One line for the game's settings window.</summary>
    public string Headline
    {
        get
        {
            var versions = LocalVersion != 0 && ServerVersion != 0 ? " (yours " + LocalVersion + ", server " + ServerVersion + ")" : "";
            string text;
            if (State == UpdateState.UpdateAvailable && HotfixBuild)
            {
                text = "Update available: the server has a newer build of version " + ServerVersion + " (hotfix)."
                    + (ChangedFiles > 0 ? " " + ChangedFiles + (ChangedFiles == 1 ? " file differs" : " files differ") + ", up to " + Size(DownloadBytes) + " to download" + Basis() : "") + UnverifiedNote();
                return text + Tail();
            }
            switch (State)
            {
                case UpdateState.Unsupported: text = "Updates are not supported for this install."; break;
                case UpdateState.UpToDate:
                    if (Verified) text = "Up to date: every file matches the server.";
                    else if (ExactByRecord && UnverifiedFiles > 0)
                        text = "No difference found, but " + UnverifiedFiles + (UnverifiedFiles == 1 ? " file cannot" : " files cannot") + " be compared without reading " + (UnverifiedFiles == 1 ? "it" : "them")
                            + (ProbablyDifferFiles > 0 ? " (" + ProbablyDifferFiles + " probably differ)" : "") + "; " + UnchangedFiles + " are unchanged since they were last verified (size and modification time). Run a full check to read the files.";
                    else if (ExactByRecord)
                        text = "Up to date by the last record" + (LocalVersion != 0 ? " (version " + LocalVersion + ")" : "") + ": " + UnchangedFiles + " files are unchanged since they were last verified (size and modification time). Run a full check to compare contents.";
                    else text = "Up to date by file sizes" + (LocalVersion != 0 ? " (version " + LocalVersion + ")" : "") + ". Run a full check to compare contents.";
                    break;
                case UpdateState.UpdateAvailable:
                    text = ChangedFiles > 0
                        ? "Update available" + versions + ": " + ChangedFiles + (ChangedFiles == 1 ? " file differs" : " files differ") + ", up to " + Size(DownloadBytes) + " to download" + Basis() + UnverifiedNote()
                        : "Your version is behind the server" + versions + (ExactByRecord ? ". No file differs by the last record: run a full check to see what changed." : ". File sizes match: run a full check to see what changed.");
                    break;
                case UpdateState.NoIndex: text = "The server has not indexed this game yet."; break;
                case UpdateState.ServerUpdating: text = "The server is updating the game. Try again in a few minutes."; break;
                case UpdateState.NoNetwork: text = "Cannot reach the server."; break;
                case UpdateState.NotSignedIn: text = "Sign in on the SKYNET web page to check for updates."; break;
                default: text = "The check failed."; break;
            }
            return text + Tail();
        }
    }

    private string Basis() => Verified ? "." : ExactByRecord ? " (by the last record)." : " (by file sizes).";

    private string UnverifiedNote() => ExactByRecord && UnverifiedFiles > 0
        ? " " + UnverifiedFiles + (UnverifiedFiles == 1 ? " other file cannot" : " other files cannot") + " be compared without reading " + (UnverifiedFiles == 1 ? "it" : "them") + (ProbablyDifferFiles > 0 ? " (" + ProbablyDifferFiles + " probably differ)" : "") + ": run a full check."
        : "";

    private string Tail()
    {
        var text = "";
        if (Detail.Length > 0 && (State == UpdateState.Error || State == UpdateState.Unsupported)) text += " " + Detail;
        if (State == UpdateState.UpdateAvailable && (Verified || ExactByRecord) && ChangedFiles > 0 && LocalVersion != 0 && LocalVersion == ServerVersion && !HotfixBuild && (!ManagedBySteam || SteamUpdateOffered)) text += " The version matches but files differ: UPDATE repairs them.";
        if (Unfinished && (!ManagedBySteam || SteamUpdateOffered) && (State == UpdateState.UpToDate || State == UpdateState.UpdateAvailable)) text += " A previous update was not finished: UPDATE checks every file against the server and finishes it.";
        if (ManagedBySteam && State != UpdateState.Unsupported)
        {
            var known = State == UpdateState.UpToDate || State == UpdateState.UpdateAvailable;
            if (SteamUpdateOffered) text += " This install belongs to Steam: UPDATE asks to close Steam if it is running, then changes the files and records it in Steam.";
            else if (!SteamAcfSupported) text += " This install belongs to Steam and is not laid out as steamapps\\common\\<game> with its appmanifest beside it, so SKYNET cannot record an update in it: update it from Steam; SKYNET only checks.";
            else if (known) text += " This install belongs to Steam and the server does not publish Steam's state for this version, so SKYNET cannot record an update in it: update it from Steam; SKYNET only checks.";
        }
        return text;
    }
}

internal sealed class UpdateCheckRequest
{
    public string ExePath { get; set; } = "";
    public uint AppId { get; set; }
    public string BaseUrl { get; set; } = "";
    public bool FullCheck { get; set; }
}

/// <summary>Runs one read-only check: layout, local version, server info, manifest, comparison. Never writes to the game folder.</summary>
internal static class UpdateChecker
{
    // The manifest of the last check, so pressing Check again does not download it twice.
    private static readonly object Gate = new();
    private static string _cachedKey = "";
    private static ClientManifest? _cached;

    public static async Task<UpdateStatus> CheckAsync(UpdateCheckRequest req, Func<CancellationToken, Task<string?>> token, Action<long, long>? progress, CancellationToken ct, UpdateClient? clientOverride = null)
    {
        var status = new UpdateStatus();
        var root = req.AppId == 0 ? null : UpdateLayout.FindRoot(req.ExePath);
        if (root == null)
        {
            status.State = UpdateState.Unsupported;
            status.Detail = req.AppId == 0 ? "The game has no App ID." : "Only a Dota 2 install (a folder with game\\dota\\steam.inf above the exe) can be checked.";
            return status;
        }

        status.Root = root;
        status.ManagedBySteam = UpdateLayout.IsSteamManaged(root, req.AppId);
        status.SteamAcfSupported = status.ManagedBySteam && UpdateLayout.FindSteamAcf(root, req.AppId) != null;
        status.LocalVersion = UpdateLayout.ReadClientVersion(root);
        var recHeader = InstallRecord.ReadHeader(root);
        var recordState = recHeader?.State;
        status.RecordedBuild = recHeader?.BuildId ?? 0;
        status.Unfinished = recordState == "updating" || recordState == "needs-repair";

        var bearer = await token(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(bearer)) { status.State = UpdateState.NotSignedIn; return status; }

        var client = clientOverride ?? new UpdateClient(req.BaseUrl);
        try
        {
            var info = await client.GetInfoAsync(req.AppId, bearer!, ct).ConfigureAwait(false);
            if (Fail(status, info.Answer)) return status;
            status.ServerVersion = info.ClientVersion;
            status.ServerBuild = info.BuildId;
            status.SteamUpdateOffered = status.SteamAcfSupported && info.Steam != null;
            if (info.State == "refreshing") { status.State = UpdateState.ServerUpdating; return status; }
            if (info.ManifestId.Length == 0 || (info.State != "ready" && info.State != "indexing")) { status.State = UpdateState.NoIndex; status.Detail = info.Message; return status; }

            var manifest = TakeCached(req.AppId, info.ManifestId);
            if (manifest == null)
            {
                var m = await client.GetManifestAsync(req.AppId, info.ManifestId, bearer!, ct).ConfigureAwait(false);
                if (m.Answer == ServerAnswer.Gone || m.Answer == ServerAnswer.NotFound) { status.State = UpdateState.ServerUpdating; return status; }
                if (Fail(status, m.Answer)) { if (m.Error.Length > 0) status.Detail = m.Error; return status; }
                manifest = m.Manifest!;
                Remember(req.AppId, manifest);
            }
            if (manifest.ClientVersion != 0) status.ServerVersion = manifest.ClientVersion;

            // the quick check is exact when the launcher's record says what every file looked like when it was last verified
            var record = req.FullCheck || status.Unfinished ? null : InstallRecord.ReadTrusted(root, false);
            var plan = await Task.Run(() => req.FullCheck ? UpdatePlanner.PlanByHash(manifest, root, progress ?? ((a, b) => { }), ct) : record != null ? UpdatePlanner.PlanByRecord(manifest, root, record, ct) : UpdatePlanner.PlanBySize(manifest, root, ct), ct).ConfigureAwait(false);
            if (plan == null) { status.State = UpdateState.Error; status.Detail = "A path in the manifest is too long for this folder."; return status; }

            status.Verified = plan.Hashed;
            status.ExactByRecord = plan.ByRecord;
            status.UnchangedFiles = plan.Unchanged;
            status.UnverifiedFiles = plan.Unverified;
            status.ProbablyDifferFiles = plan.ProbablyDiffers;
            status.MissingFiles = plan.Missing;
            status.ChangedFiles = plan.Changed;
            status.DownloadBytes = plan.DownloadBytes;
            var recorded = InstallRecord.ReadManifestId(root);
            if (plan.Changed > 0) status.State = UpdateState.UpdateAvailable;
            else if (!plan.Hashed && status.HotfixBuild) status.State = UpdateState.UpdateAvailable;
            else if (!plan.Hashed && status.Behind && !string.Equals(recorded, info.ManifestId, StringComparison.Ordinal)) status.State = UpdateState.UpdateAvailable;
            else status.State = UpdateState.UpToDate;
            // a full pass that found nothing wrong is worth keeping: the record (only inside .skynet-update) lets later updates and checks skip unchanged files
            if (req.FullCheck && plan.Changed == 0 && !status.Unfinished && (!status.ManagedBySteam || status.SteamUpdateOffered))
                status.RecordWritten = SaveRecord(root, manifest, plan);
            return status;
        }
        finally
        {
            if (clientOverride == null) client.Dispose();
        }
    }

    // Writes files.json (and nothing else) from a full pass that found no difference; skipped when another launcher holds the folder or the folder is a link.
    private static bool SaveRecord(string root, ClientManifest manifest, UpdatePlan plan)
    {
        try
        {
            var folder = InstallRecord.Folder(root);
            if (PathSafety.HasReparse(root, folder)) return false;
            Directory.CreateDirectory(folder);
            using var gate = new FileStream(Path.Combine(folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var files = manifest.Files.Where(f => !SKYNET.Content.ContentExclusions.IsExcluded(f.Path)).ToList();
            InstallRecord.SaveObservedRows(root, InstallRecord.VerifiedRows(root, files, plan.Matched, plan.VerifiedAt, InstallRecord.ReadRecord(root)));
            return true;
        }
        catch (Exception) { return false; }
    }

    // Maps a non-Ok answer onto the status; true when the check cannot go on.
    private static bool Fail(UpdateStatus s, ServerAnswer a)
    {
        switch (a)
        {
            case ServerAnswer.Ok: return false;
            case ServerAnswer.Offline: s.State = UpdateState.NoNetwork; return true;
            case ServerAnswer.Unauthorized: s.State = UpdateState.NotSignedIn; return true;
            case ServerAnswer.Busy: s.State = UpdateState.ServerUpdating; return true;
            case ServerAnswer.NotFound: s.State = UpdateState.NoIndex; s.Detail = "The server does not offer this game."; return true;
            case ServerAnswer.Forbidden: s.State = UpdateState.Error; s.Detail = "The server refused this session."; return true;
            case ServerAnswer.RateLimited: s.State = UpdateState.Error; s.Detail = "Too many checks; wait a moment."; return true;
            case ServerAnswer.Gone: s.State = UpdateState.ServerUpdating; return true;
            default: s.State = UpdateState.Error; s.Detail = "The server sent an answer the launcher cannot use."; return true;
        }
    }

    private static ClientManifest? TakeCached(uint appId, string manifestId)
    {
        lock (Gate) return _cachedKey == appId + ":" + manifestId ? _cached : null;
    }

    private static void Remember(uint appId, ClientManifest m)
    {
        lock (Gate) { _cachedKey = appId + ":" + m.ManifestId; _cached = m; }
    }

    internal static void ForgetCache() { lock (Gate) { _cachedKey = ""; _cached = null; } }
}
