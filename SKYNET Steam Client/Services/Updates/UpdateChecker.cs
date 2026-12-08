using System.Globalization;

namespace SKYNET.Client.Services.Updates;

internal enum UpdateState { Unsupported, UpToDate, UpdateAvailable, NoIndex, ServerUpdating, NoNetwork, NotSignedIn, Error }

internal sealed class UpdateStatus
{
    public UpdateState State { get; set; }
    /// <summary>With <see cref="UpdateState.ServerUpdating"/>: the server is regenerating its index for the new build of the game (not applying an update).</summary>
    public bool IndexStale { get; set; }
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
    private string _detail = "";
    /// <summary>English text of the reason (asserted by the self-checks, logged); the window shows <see cref="DetailText"/>. Assigning it directly clears the message key.</summary>
    public string Detail { get => _detail; set { _detail = value; DetailKey = ""; DetailArgs = Array.Empty<object>(); } }
    /// <summary>Key and arguments of the reason when SKYNET wrote it (empty for a text that came from the server), rendered at display time in the interface language.</summary>
    public string DetailKey { get; private set; } = "";
    public object[] DetailArgs { get; private set; } = Array.Empty<object>();
    /// <summary>The reason in the interface language (the server's own text, English, when it has no key).</summary>
    public string DetailText => DetailKey.Length > 0 ? Loc.T(DetailKey, DetailArgs) : _detail;
    /// <summary>Sets the reason from a message key: <see cref="Detail"/> gets the English text, <see cref="DetailText"/> follows the language.</summary>
    public void SetDetail(string key, params object[] args) { _detail = Loc.EnglishText(key, args); DetailKey = key; DetailArgs = args ?? Array.Empty<object>(); }
    public string Root { get; set; } = "";
    public bool Behind => LocalVersion != 0 && ServerVersion != 0 && LocalVersion < ServerVersion;

    public static string Size(long bytes)
    {
        const double mb = 1024.0 * 1024.0;
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (mb * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"; // i18n-ignore: unit symbol, the same in both languages
        return (bytes / mb).ToString("0.#", CultureInfo.InvariantCulture) + " MB"; // i18n-ignore: unit symbol
    }

    /// <summary>One line for the game's settings window. Built at display time from message keys, so it follows the interface language.</summary>
    public string Headline
    {
        get
        {
            var versions = LocalVersion != 0 && ServerVersion != 0 ? Loc.T("Hs.Versions", LocalVersion, ServerVersion) : "";
            string text;
            if (State == UpdateState.UpdateAvailable && HotfixBuild)
            {
                text = Loc.T("Hs.Hotfix", ServerVersion) + (ChangedFiles > 0 ? " " + Differ() : "") + UnverifiedNote();
                return text + Tail();
            }
            switch (State)
            {
                case UpdateState.Unsupported: text = Loc.T("Hs.Unsupported"); break;
                case UpdateState.UpToDate:
                    var version = LocalVersion != 0 ? Loc.T("Hs.Version", LocalVersion) : "";
                    if (Verified) text = Loc.T("Hs.UpToDate.Verified");
                    else if (ExactByRecord && UnverifiedFiles > 0)
                        text = Loc.N("Hs.NoDiff.one", "Hs.NoDiff.other", UnverifiedFiles, Probably(), UnchangedFiles);
                    else if (ExactByRecord)
                        text = Loc.T("Hs.UpToDate.Record", version, UnchangedFiles);
                    else text = Loc.T("Hs.UpToDate.Sizes", version);
                    break;
                case UpdateState.UpdateAvailable:
                    text = ChangedFiles > 0
                        ? Loc.T("Hs.Available", versions) + Differ() + UnverifiedNote()
                        : Loc.T(ExactByRecord ? "Hs.Behind.Record" : "Hs.Behind.Sizes", versions);
                    break;
                case UpdateState.NoIndex: text = Loc.T("Hs.NoIndex"); break;
                case UpdateState.ServerUpdating: text = Loc.T(IndexStale ? "Hs.IndexPreparing" : "Hs.ServerUpdating"); break;
                case UpdateState.NoNetwork: text = Loc.T("Hs.NoNetwork"); break;
                case UpdateState.NotSignedIn: text = Loc.T("Hs.NotSignedIn"); break;
                default: text = Loc.T("Hs.Failed"); break;
            }
            return text + Tail();
        }
    }

    private string Differ() => Loc.N("Hs.Differ.one", "Hs.Differ.other", ChangedFiles, Size(DownloadBytes), Basis());

    private string Basis() => Loc.T(Verified ? "Hs.Basis.Verified" : ExactByRecord ? "Hs.Basis.Record" : "Hs.Basis.Sizes");

    private string Probably() => ProbablyDifferFiles > 0 ? Loc.N("Hs.Probably.one", "Hs.Probably.other", ProbablyDifferFiles) : "";

    private string UnverifiedNote() => ExactByRecord && UnverifiedFiles > 0
        ? " " + Loc.N("Hs.Unverified.one", "Hs.Unverified.other", UnverifiedFiles, Probably())
        : "";

    private string Tail()
    {
        var text = "";
        if (DetailText.Length > 0 && (State == UpdateState.Error || State == UpdateState.Unsupported)) text += " " + DetailText;
        if (State == UpdateState.UpdateAvailable && (Verified || ExactByRecord) && ChangedFiles > 0 && LocalVersion != 0 && LocalVersion == ServerVersion && !HotfixBuild && (!ManagedBySteam || SteamUpdateOffered)) text += " " + Loc.T("Hs.Tail.VersionMatches");
        if (Unfinished && (!ManagedBySteam || SteamUpdateOffered) && (State == UpdateState.UpToDate || State == UpdateState.UpdateAvailable)) text += " " + Loc.T("Hs.Tail.Unfinished");
        if (ManagedBySteam && State != UpdateState.Unsupported)
        {
            var known = State == UpdateState.UpToDate || State == UpdateState.UpdateAvailable;
            if (SteamUpdateOffered) text += " " + Loc.T("Hs.Tail.Steam.Offered");
            else if (!SteamAcfSupported) text += " " + Loc.T("Hs.Tail.Steam.Layout");
            else if (known) text += " " + Loc.T("Hs.Tail.Steam.NoState");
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
            status.SetDetail(req.AppId == 0 ? "Chk.NoAppId" : "Chk.OnlyDota");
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
            // an index the server marks as older than its game is never compared with, whatever else the answer says
            if (info.IndexStale) { status.State = UpdateState.ServerUpdating; status.IndexStale = true; return status; }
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
            if (plan == null) { status.State = UpdateState.Error; status.SetDetail("Chk.PathLong"); return status; }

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
            case ServerAnswer.NotFound: s.State = UpdateState.NoIndex; s.SetDetail("Chk.NotOffered"); return true;
            case ServerAnswer.Forbidden: s.State = UpdateState.Error; s.SetDetail("Chk.Refused"); return true;
            case ServerAnswer.RateLimited: s.State = UpdateState.Error; s.SetDetail("Chk.RateLimited"); return true;
            case ServerAnswer.Gone: s.State = UpdateState.ServerUpdating; return true;
            default: s.State = UpdateState.Error; s.SetDetail("Chk.BadAnswer"); return true;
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
