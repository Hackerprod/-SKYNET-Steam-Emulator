using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Updates;

public enum UpdatePhase { Idle, Checking, Starting, Preparing, Downloading, Committing }

public sealed record GameUpdateAcf(ulong BuildId, string Source);

public sealed class GameUpdateSnapshot
{
    public uint AppId { get; init; }
    public bool Supported { get; init; }
    public string Problem { get; init; } = string.Empty;
    public bool Running { get; init; }
    public string Phase { get; init; } = "idle";
    public string PhaseText { get; init; } = string.Empty;
    public double Percent { get; init; } = -1;
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    /// <summary>Bytes found in steamcmd's staging folder (steamapps\downloading); -1 when unknown. Informational only.</summary>
    public long DiskBytes { get; init; } = -1;
    public long SpeedBytesPerSecond { get; init; }
    public int ElapsedSeconds { get; init; }
    public bool CanCancel { get; init; }
    public string CancelNote { get; init; } = string.Empty;
    public bool Verify { get; init; }
    public bool SteamManaged { get; init; }
    public ulong InstalledInner { get; init; }
    public ulong InstalledOuter { get; init; }
    public ulong InstalledUsed { get; init; }
    public string InstalledUsedSource { get; init; } = string.Empty;
    public bool InstalledDiffer { get; init; }
    public uint SteamInfVersion { get; init; }
    public string SteamInfDate { get; init; } = string.Empty;
    public ulong Latest { get; init; }
    public string LatestAt { get; init; } = string.Empty;
    public string LastCheck { get; init; } = string.Empty;
    public string UpdateAvailable { get; init; } = "unknown";
    public long FreeBytes { get; init; } = -1;
    public long FloorBytes { get; init; }
    public string LastResultKind { get; init; } = string.Empty;
    public string LastResultMessage { get; init; } = string.Empty;
    public string LastResultAt { get; init; } = string.Empty;
    public string LastUpdate { get; init; } = string.Empty;
    public string Hint { get; init; } = string.Empty;
    public bool SteamCmdFound { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed record GameUpdateStartResult(bool Accepted, string Message);

/// <summary>
/// Detects a newer public build of a game and updates the server's own copy with steamcmd (anonymous login only, no credentials anywhere).
/// One steamcmd job at a time, shared with the Workshop through <see cref="SteamCmdGate"/>. The install folder comes from the
/// configuration (Dota: the Dota path setting), never from a request. steamcmd is never killed during its commit phase; the only abort is
/// an explicit Cancel while it downloads. Status and result texts are neutral: no absolute paths, no steamcmd output lines.
/// </summary>
public sealed class GameUpdateService
{
    private static readonly Regex Progress = new(@"Update state \((0x[0-9a-fA-F]+)\) ([^,]+), progress: ([0-9.]+) \((\d+) / (\d+)\)", RegexOptions.Compiled);
    private static readonly Regex CommitMarker = new(@"commit|staging|staged|verifying update", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SuccessLine = new(@"^\s*Success! App '(\d+)'", RegexOptions.Compiled);
    private static readonly Regex DiskFull = new(@"disk write failure|not enough disk space|no space|disk full|insufficient disk|state is 0x202", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MaxCheckOutputChars = 2 * 1024 * 1024;
    /// <summary>steamcmd's piped output arrives late and in blocks, so a kill is only allowed with a download line delivered this recently.</summary>
    public static readonly TimeSpan FreshEvidence = TimeSpan.FromSeconds(20);
    private const string CatalogRefreshed = "refreshed";
    private const string CatalogFailed = "failed";
    private const string CatalogManual = "manual";
    private const string NotCancellableText = "Cannot cancel right now (steamcmd may be applying the changes); wait for it to finish.";
    private const string NotCancellableYetText = "Cancel becomes available once steamcmd starts reporting the download.";
    private const string CloseGameText = "Close the game and any dedicated servers using this copy first.";

    private readonly GameUpdateOptions _options;
    private readonly IWorkshopProcessRunner _runner;
    private readonly SteamCmdGate _gate;
    private readonly GameUpdateStore _store;
    private readonly IGameProcessProbe _probe;
    private readonly Func<string?> _dotaPath;
    private readonly Func<int> _liveServers;
    private readonly Func<string, long> _freeSpace;
    private readonly Func<DateTime> _now;
    private readonly Func<uint?> _afterUpdate;
    private readonly Func<ApiDotaItemImportResult>? _refreshCatalog;
    private readonly Action<AdminActor, string, string, string> _audit;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;
    private readonly object _sync = new();

    /// <summary>How often the staging folder is measured while an update runs.</summary>
    public TimeSpan DiskSampleInterval { get; set; } = TimeSpan.FromSeconds(2);
    private const int MaxMeasureEntries = 20000;
    private static readonly TimeSpan MaxMeasureTime = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Bytes under <c>steamapps\downloading\&lt;app&gt;</c> and <c>state_&lt;app&gt;_*</c> (steamcmd's staging area; the game itself is never walked).
    /// Bounded in entries and time, so a huge or slow folder yields a partial count instead of a stall. -1 when nothing could be read.
    /// Display only: it is never evidence for a kill (the staging folder also grows while steamcmd commits).
    /// </summary>
    public static long MeasureDownloading(string installRoot, uint appId)
    {
        var downloading = Path.Combine(installRoot, "steamapps", "downloading");
        if (!Directory.Exists(downloading))
        {
            return 0;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var entries = 0;
        long total = 0;
        try
        {
            var id = appId.ToString(CultureInfo.InvariantCulture);
            var pending = new Stack<DirectoryInfo>();
            foreach (var entry in new DirectoryInfo(downloading).EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var isDir = entry is DirectoryInfo;
                if (entry.Name == id && isDir || entry.Name.StartsWith("state_" + id + "_", StringComparison.OrdinalIgnoreCase))
                {
                    if (entry is FileInfo f)
                    {
                        total += f.Length;
                    }
                    else
                    {
                        pending.Push((DirectoryInfo)entry);
                    }
                }
            }

            while (pending.Count > 0)
            {
                foreach (var entry in pending.Pop().EnumerateFileSystemInfos())
                {
                    if (++entries > MaxMeasureEntries || sw.Elapsed > MaxMeasureTime)
                    {
                        return total;
                    }

                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    if (entry is FileInfo file)
                    {
                        total += file.Length;
                    }
                    else
                    {
                        pending.Push((DirectoryInfo)entry);
                    }
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return total > 0 ? total : -1;
        }
    }

    // Samples the staging folder until the token fires. Informational only; it never touches the evidence or cancel state.
    private void SampleDisk(string installRoot, uint appId, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var bytes = MeasureDownloading(installRoot, appId);
                lock (_sync)
                {
                    _diskBytes = bytes;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // display only
            }

            if (token.WaitHandle.WaitOne(DiskSampleInterval))
            {
                return;
            }
        }
    }

    /// <summary>Shared with the content index: an update owns the folder from its first moment, so the index never runs with it and clients see "refreshing".</summary>
    public ContentGate? ContentGate { get; set; }

    /// <summary>Called with the app id and the result kind when an update job ends (before the folder is released).</summary>
    public Action<uint, string>? UpdateFinished { get; set; }

    // current job (all guarded by _sync)
    private Task? _job;
    private uint _jobApp;
    private UpdatePhase _phase = UpdatePhase.Idle;
    private bool _verify;
    private bool _cancelRequested;
    private bool _sawSuccess;
    private bool _pastDownloadStart;
    private DateTime _lastDownloadLineAt;
    private DateTime _jobStarted;
    private long _bytesDone;
    private long _bytesTotal;
    private double _percent = -1;
    private long _diskBytes = -1;
    private readonly Queue<(DateTime At, long Bytes)> _samples = new();

    public GameUpdateService(GameUpdateOptions options, IWorkshopProcessRunner runner, SteamCmdGate gate, GameUpdateStore store, IGameProcessProbe probe,
        Func<string?> dotaPath, Func<int> liveServers, Func<uint?> afterUpdate, Action<AdminActor, string, string, string>? audit = null,
        Func<string, long>? freeSpace = null, Func<DateTime>? now = null, ILogger? logger = null, CancellationToken stopping = default,
        Func<ApiDotaItemImportResult>? refreshCatalog = null)
    {
        _options = options;
        _runner = runner;
        _gate = gate;
        _store = store;
        _probe = probe;
        _dotaPath = dotaPath;
        _liveServers = liveServers;
        _afterUpdate = afterUpdate;
        _refreshCatalog = refreshCatalog;
        _audit = audit ?? ((_, _, _, _) => { });
        _freeSpace = freeSpace ?? DefaultFreeSpace;
        _now = now ?? (() => DateTime.UtcNow);
        _logger = logger ?? NullLogger.Instance;
        _stopping = stopping;
    }

    /// <summary>The running job, for tests that wait for it.</summary>
    public Task? CurrentJob { get { lock (_sync) return _job; } }

    public bool SteamCmdConfigured => _options.IsUsable;

    public static long DefaultFreeSpace(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    // ---- the game this app id stands for -------------------------------------------------------------

    /// <summary>Only a configured app, only its configured folder, which must exist and hold the game exe.</summary>
    public bool TryResolveApp(uint appId, out GameUpdateApp app, out string error)
    {
        app = new GameUpdateApp(appId, string.Empty, string.Empty);
        error = string.Empty;
        var configured = _options.Apps.FirstOrDefault(a => a.AppId == appId);
        if (configured != null)
        {
            app = configured;
        }
        else if (appId == 570)
        {
            app = new GameUpdateApp(570, _dotaPath()?.Trim().Trim('"') ?? string.Empty, GameUpdateOptions.DotaExe);
        }
        else
        {
            error = "This game is not set up for updates.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(app.InstallRoot))
        {
            error = "The game folder is not configured.";
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(app.InstallRoot))
            {
                error = "The game folder is not a full path.";
                return false;
            }

            var root = Path.GetFullPath(app.InstallRoot).TrimEnd('\\', '/');
            if (Path.GetPathRoot(root)!.TrimEnd('\\', '/').Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                error = "The game folder cannot be a whole drive.";
                return false;
            }

            var exe = Path.GetFullPath(Path.Combine(root, app.ExeRelativePath));
            if (!exe.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "The game folder is not valid.";
                return false;
            }

            if (!Directory.Exists(root) || !File.Exists(exe))
            {
                error = "The game is not installed in the configured folder (installing from scratch is not supported here).";
                return false;
            }

            app = app with { InstallRoot = root };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The game folder is not valid.";
            return false;
        }
    }

    // ---- installed build (acf) ------------------------------------------------------------------------

    public static bool TryReadAcf(string path, out ulong buildId)
    {
        buildId = 0;
        return TryReadAcfText(path, out var text) && TryParseAcf(text, out buildId);
    }

    private static bool TryReadAcfText(string path, out string text)
    {
        text = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryParseAcf(string text, out ulong buildId)
    {
        buildId = 0;
        return ValveKeyValues.TryParse(text, out _, out var root) && root.TryULong(out buildId, "buildid") && buildId != 0;
    }

    /// <summary>The inner acf (the one steamcmd uses with force_install_dir) and the library acf beside a Steam-style <c>steamapps\common\game</c> folder.</summary>
    public static (string Inner, string Outer) AcfPaths(string root, uint appId)
    {
        var name = $"appmanifest_{appId.ToString(CultureInfo.InvariantCulture)}.acf";
        var inner = Path.Combine(root, "steamapps", name);
        var common = Directory.GetParent(root);
        var outer = common != null && common.Name.Equals("common", StringComparison.OrdinalIgnoreCase) && common.Parent != null
            ? Path.Combine(common.Parent.FullName, name)
            : string.Empty;
        return (inner, outer);
    }

    /// <summary>What the server believes about the installed copy; see <see cref="Evaluate"/>.</summary>
    public sealed record InstalledTruth(ulong Inner, ulong Outer, GameUpdateAcf? Used, bool SteamWritten, DepotTruthResult Depots, SteamState? Publishable);

    private (ulong Inner, ulong Outer, GameUpdateAcf? Used) ReadInstalled(GameUpdateApp app)
    {
        var truth = Evaluate(app);
        return (truth.Inner, truth.Outer, truth.Used);
    }

    /// <summary>
    /// The one place that decides which record of the installed copy to believe, used for the build shown, the served build, the verdict and the
    /// <c>steam</c> object of the content info. A Steam-written acf (the library one beside <c>steamapps\common</c>, or <c>Updates:AcfPath</c> when it is
    /// not steamcmd's own) is trusted without a comparison when it is a clean finished install (StateFlags 4, UpdateResult 0), names this folder as its
    /// installdir, is not older than steamcmd's record and was written after the last steamcmd update (steamcmd may have touched the files since).
    /// steamcmd's own acf (inner) is trusted only when its depots match the manifests Steam published for that build (<see cref="DepotTruth"/>).
    /// </summary>
    public InstalledTruth Evaluate(GameUpdateApp app)
    {
        var (innerPath, outerPath) = AcfPaths(app.InstallRoot, app.AppId);
        var state = _store.Load(app.AppId);
        ulong innerBuild = 0, outerBuild = 0;
        var hasInner = TryReadAcfText(innerPath, out var innerText) && TryParseAcf(innerText, out innerBuild);
        var folder = Path.GetFileName(app.InstallRoot.TrimEnd('\\', '/'));

        var candidates = new List<(string Path, string Source)>();
        if (outerPath.Length > 0) candidates.Add((outerPath, "outer"));
        if (_options.AcfPath.Length > 0 && !SamePath(_options.AcfPath, innerPath) && !SamePath(_options.AcfPath, outerPath)) candidates.Add((_options.AcfPath, "configured"));

        GameUpdateAcf? trusted = null;
        SteamState? trustedState = null;
        GameUpdateAcf? untrusted = null;
        foreach (var (path, source) in candidates)
        {
            if (!TryReadAcfText(path, out var text) || !TryParseAcf(text, out var build))
            {
                continue;
            }

            if (source == "outer") outerBuild = build;
            untrusted ??= new GameUpdateAcf(build, source);
            var written = ContentSteamState.Parse(text, build);
            var ok = written != null && build >= innerBuild && (trusted == null || build > trusted.BuildId)
                && ValveKeyValues.TryParse(text, out _, out var root) && string.Equals(root.Str("installdir"), folder, StringComparison.OrdinalIgnoreCase)
                && !(state.LastRunUtc is { } ran && File.GetLastWriteTimeUtc(path) <= ran);
            if (ok)
            {
                trusted = new GameUpdateAcf(build, source);
                trustedState = written;
            }
        }

        var used = trusted ?? (hasInner ? new GameUpdateAcf(innerBuild, "inner") : untrusted);
        if (trusted != null)
        {
            return new InstalledTruth(hasInner ? innerBuild : 0, outerBuild, used, true, DepotTruthResult.Complete, trustedState);
        }

        var depots = hasInner && DepotTruth.InstalledOf(innerText) is { } installed ? DepotTruth.Compare(installed, state.DepotsOf(innerBuild)) : DepotTruthResult.Unknown;
        var publishable = depots.Verdict == DepotVerdict.Complete ? ContentSteamState.Parse(innerText, innerBuild) : null;
        return new InstalledTruth(hasInner ? innerBuild : 0, outerBuild, used, false, depots, publishable);
    }

    private static bool SamePath(string a, string b)
    {
        try { return b.Length > 0 && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Steam's state of the served build for the content info, or null when nothing here can vouch for it (see <see cref="Evaluate"/>).</summary>
    public SteamState? PublishableSteamState(GameUpdateApp app, string servedBuildId) =>
        ulong.TryParse(servedBuildId, NumberStyles.None, CultureInfo.InvariantCulture, out var served) && served != 0 && Evaluate(app).Publishable is { } state && state.BuildId == served ? state : null;

    // ---- steamcmd argument lists and output parsing ------------------------------------------------------

    /// <summary>The public branch of steamcmd's <c>app_info_print</c> output: <c>depots/branches/public/buildid</c> and <c>timeupdated</c> (0 when absent).</summary>
    public static bool TryParseLatest(string output, out ulong buildId, out ulong timeUpdated)
    {
        buildId = 0;
        timeUpdated = 0;
        if (!ValveKeyValues.TryParse(output, out _, out var root))
        {
            return false;
        }

        var branches = root.Path("depots", "branches") ?? root.Find("branches");
        var publicBranch = branches?.Child("public");
        if (publicBranch == null || !publicBranch.TryULong(out buildId, "buildid") || buildId == 0)
        {
            return false;
        }

        publicBranch.TryULong(out timeUpdated, "timeupdated");
        return true;
    }

    public const int MaxDepots = 64;

    /// <summary>
    /// The public manifest id of every depot in <c>app_info_print</c> (<c>depots/&lt;id&gt;/manifests/public/gid</c>). Keys under <c>depots</c> that are not
    /// depots (overridescddb, markdlcdepots, workshopdepot, branches...) and depots without a public manifest are skipped. A snapshot that is
    /// hostile (a non-decimal id or gid, an over-long one, more than <see cref="MaxDepots"/> depots) is refused whole, never truncated.
    /// </summary>
    public static bool TryParseDepots(string output, out Dictionary<string, string> depots)
    {
        depots = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!ValveKeyValues.TryParse(output, out _, out var root))
        {
            return false;
        }

        var node = root.Path("depots") ?? root.Find("depots");
        if (node?.Children == null)
        {
            return false;
        }

        foreach (var (key, depot) in node.Children)
        {
            if (depot.Children == null || depot.Path("manifests", "public", "gid") is not { Value: { } gid } || !IsDecimal(key, 10))
            {
                continue;
            }

            if (!IsDecimal(gid, 20) || depots.Count >= MaxDepots)
            {
                depots.Clear();
                return false;
            }

            depots[key] = gid;
        }

        return depots.Count > 0;
    }

    internal static bool IsDecimal(string text, int maxLength) => text.Length > 0 && text.Length <= maxLength && text.All(c => c is >= '0' and <= '9');

    public static IReadOnlyList<string> BuildCheckArguments(uint appId) => new[]
    {
        "+login", "anonymous",
        "+app_info_update", "1",
        "+app_info_print", appId.ToString(CultureInfo.InvariantCulture),
        "+quit"
    };

    public static IReadOnlyList<string> BuildUpdateArguments(string installRoot, uint appId, bool verify)
    {
        var args = new List<string>
        {
            "+force_install_dir", installRoot,
            "+login", "anonymous",
            "+app_update", appId.ToString(CultureInfo.InvariantCulture)
        };
        if (verify)
        {
            args.Add("validate");
        }

        args.Add("+quit");
        return args;
    }

    // ---- snapshot ------------------------------------------------------------------------------------

    public GameUpdateSnapshot GetSnapshot(uint appId)
    {
        var state = _store.Load(appId);
        var resolved = TryResolveApp(appId, out var app, out var problem);
        UpdatePhase phase;
        bool cancelRequested, verify, mine, fresh, noLineYet;
        long done, total, speed;
        double percent;
        long disk;
        DateTime started;
        lock (_sync)
        {
            mine = _job != null && !_job.IsCompleted && _jobApp == appId;
            phase = mine ? _phase : UpdatePhase.Idle;
            cancelRequested = _cancelRequested;
            verify = _verify;
            done = _bytesDone;
            total = _bytesTotal;
            percent = _percent;
            disk = _diskBytes;
            started = _jobStarted;
            speed = ComputeSpeed();
            fresh = mine && HasFreshDownloadEvidence();
            noLineYet = mine && _lastDownloadLineAt == default;
        }

        var warnings = new List<string>();
        InstalledTruth? truth = null;
        ulong inner = 0, outer = 0, usedBuild = 0;
        var usedSource = string.Empty;
        uint steamInf = 0;
        var steamInfDate = string.Empty;
        long free = -1;
        if (resolved)
        {
            var installed = Evaluate(app);
            truth = installed;
            inner = installed.Inner;
            outer = installed.Outer;
            if (installed.Used != null)
            {
                usedBuild = installed.Used.BuildId;
                usedSource = installed.Used.Source;
            }

            if (outer != 0)
            {
                warnings.Add("This copy is also registered in a Steam client library. The update here follows steamcmd's own record of the game, which the Steam client does not track.");
            }

            if (inner != 0 && outer != 0 && inner != outer)
            {
                warnings.Add(usedSource == "inner"
                    ? $"The two records of the installed build disagree ({inner} for steamcmd, {outer} for the Steam library). Detection uses the steamcmd one and is advisory only, because steamcmd decides what to download."
                    : $"The two records of the installed build disagree ({inner} for steamcmd, {outer} for the Steam library). Detection uses the one the Steam client wrote.");
            }

            if (app.AppId == 570)
            {
                DotaSteamInfReader.TryReadClientVersion(app.InstallRoot, out steamInf, out _, out _);
                steamInfDate = DotaSteamInfReader.TryReadVersionDate(app.InstallRoot, out var date) ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty;
            }

            free = _freeSpace(app.InstallRoot);
        }

        var steamCmdFound = _options.IsPresent;
        if (!steamCmdFound)
        {
            warnings.Add(_options.Locator == null ? "steamcmd was not found at the configured path, so updates are not available." : _options.MissingText);
        }

        var available = "unknown";
        if (state.LatestBuildId != 0 && usedBuild != 0)
        {
            available = state.LatestBuildId == usedBuild ? "no" : "yes";
        }

        // steamcmd can report success and an up-to-date acf while some depots stay on an older version: say so, never "up to date".
        // The stored result keeps its kind; only what is shown changes, so it flips back as soon as a good record appears.
        var resultMessage = state.LastResultMessage;
        var depotVerdict = truth is { SteamWritten: false } ? truth.Depots : DepotTruthResult.Complete;
        if (depotVerdict.Verdict == DepotVerdict.Incomplete)
        {
            available = "incomplete";
            var incomplete = IncompleteText(depotVerdict.StaleIds, outer != 0);
            if (state.LastResultKind == "success")
            {
                resultMessage = resultMessage + " " + incomplete;
            }
            else if (state.LastResultKind == "check")
            {
                resultMessage = incomplete;
            }
        }
        else if (depotVerdict.Verdict == DepotVerdict.Unknown && (state.LastResultKind == "success" || state.LastResultKind == "check" && resultMessage.StartsWith("Up to date", StringComparison.Ordinal)))
        {
            resultMessage = resultMessage + " " + UnconfirmedText;
        }

        return new GameUpdateSnapshot
        {
            AppId = appId,
            Supported = resolved,
            Problem = problem,
            Running = mine,
            Phase = phase.ToString().ToLowerInvariant(),
            PhaseText = PhaseText(phase, cancelRequested),
            Percent = mine ? percent : -1,
            BytesDone = mine ? done : 0,
            BytesTotal = mine ? total : 0,
            DiskBytes = mine ? disk : -1,
            SpeedBytesPerSecond = mine ? speed : 0,
            ElapsedSeconds = mine ? (int)Math.Max(0, (_now() - started).TotalSeconds) : 0,
            CanCancel = fresh && !cancelRequested,
            CancelNote = mine && !fresh && !cancelRequested && phase != UpdatePhase.Checking ? (noLineYet && phase != UpdatePhase.Committing ? NotCancellableYetText : NotCancellableText) : string.Empty,
            Verify = mine && verify,
            SteamManaged = outer != 0,
            InstalledInner = inner,
            InstalledOuter = outer,
            InstalledUsed = usedBuild,
            InstalledUsedSource = usedSource,
            InstalledDiffer = inner != 0 && outer != 0 && inner != outer,
            SteamInfVersion = steamInf,
            SteamInfDate = steamInfDate,
            Latest = state.LatestBuildId,
            LatestAt = state.LatestTimeUpdated != 0 ? DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(state.LatestTimeUpdated, 253402300799UL)).UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : string.Empty,
            LastCheck = Local(state.LastCheckUtc),
            UpdateAvailable = available,
            FreeBytes = free,
            FloorBytes = _options.MinFreeBytes,
            LastResultKind = state.LastResultKind,
            LastResultMessage = resultMessage,
            LastResultAt = Local(state.LastResultAtUtc),
            LastUpdate = Local(state.LastUpdateUtc),
            Hint = state.LastResultKind == "success" && state.LastResultCatalog is CatalogManual or CatalogFailed ? "Press Update items below to refresh the cosmetic catalog." : string.Empty,
            SteamCmdFound = steamCmdFound,
            Warnings = warnings
        };
    }

    private const string UnconfirmedText = "Not confirmed against Steam's current files; press Check.";

    private static string IncompleteText(IReadOnlyList<string> staleIds, bool inSteamLibrary)
    {
        var ids = string.Join(", ", staleIds);
        return inSteamLibrary
            ? $"Update incomplete: steamcmd left depot(s) {ids} on an older version, so this copy is NOT up to date. Update Dota 2 with the Steam client on this PC, then press Check. Launchers are not told it is current until then."
            : $"Update incomplete: steamcmd left depot(s) {ids} on an older version, so this copy is NOT confirmed up to date and is not offered to launchers as such.";
    }

    private static string Local(DateTime? utc) => utc is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty;

    private static string PhaseText(UpdatePhase phase, bool cancelRequested) => phase switch
    {
        UpdatePhase.Checking => "Asking Steam for the latest build...",
        UpdatePhase.Starting => "Starting steamcmd...",
        UpdatePhase.Preparing => "Preparing the update...",
        UpdatePhase.Downloading => cancelRequested ? "Cancelling..." : "Downloading...",
        UpdatePhase.Committing => "Applying the update. Do not close the server; this step cannot be cancelled.",
        _ => string.Empty
    };

    // Called under _sync. True only while steamcmd is provably downloading: a download line arrived within FreshEvidence and bytes remain.
    private bool HasFreshDownloadEvidence() =>
        _phase == UpdatePhase.Downloading && _lastDownloadLineAt != default && _now() - _lastDownloadLineAt <= FreshEvidence && _bytesTotal > 0 && _bytesDone < _bytesTotal;

    // Called under _sync.
    private long ComputeSpeed()
    {
        if (_samples.Count < 2)
        {
            return 0;
        }

        var first = _samples.Peek();
        var last = _samples.Last();
        var seconds = (last.At - first.At).TotalSeconds;
        return seconds >= 2 && last.Bytes >= first.Bytes ? (long)((last.Bytes - first.Bytes) / seconds) : 0;
    }

    // ---- commands ------------------------------------------------------------------------------------

    public GameUpdateStartResult StartCheck(uint appId)
    {
        if (!TryResolveApp(appId, out var app, out var problem))
        {
            return Refuse(problem);
        }

        if (!SteamCmdConfigured)
        {
            return Refuse(_options.MissingText);
        }

        if (!_gate.TryEnter())
        {
            return Refuse(BusyText);
        }

        var checkStarted = false;
        try
        {
            var orphan = CheckNoOrphanSteamCmd();
            if (orphan != null)
            {
                return Refuse(orphan);
            }

            Begin(appId, UpdatePhase.Checking, verify: false);
            SetJob(Task.Factory.StartNew(() => RunCheck(app), TaskCreationOptions.LongRunning));
            checkStarted = true;
            return new GameUpdateStartResult(true, "Checking for a new build...");
        }
        finally
        {
            if (!checkStarted)
            {
                SetPhase(UpdatePhase.Idle);
                _gate.Exit();
            }
        }
    }

    private const string BusyText = "Another steamcmd job (a Workshop download or an update) is running. Try again when it finishes.";

    public GameUpdateStartResult StartUpdate(uint appId, bool verify, AdminActor actor)
    {
        if (!TryResolveApp(appId, out var app, out var problem))
        {
            return Refuse(problem);
        }

        if (!SteamCmdConfigured)
        {
            return Refuse(_options.MissingText);
        }

        if (!_gate.TryEnter())
        {
            return Refuse(BusyText);
        }

        var started = false;
        try
        {
            var orphan = CheckNoOrphanSteamCmd();
            if (orphan != null)
            {
                return Refuse(orphan);
            }

            var gameBlock = CheckGameNotRunning(app);
            if (gameBlock != null)
            {
                return Refuse(gameBlock);
            }

            var free = _freeSpace(app.InstallRoot);
            if (free < 0)
            {
                return Refuse("The free space of the drive could not be read, so the update was not started.");
            }

            if (free < _options.MinFreeBytes)
            {
                return Refuse($"Not enough free space to start: {Gb(free)} free, at least {Gb(_options.MinFreeBytes)} needed. Free some space and try again.");
            }

            if (ContentGate != null && !ContentGate.TryEnter(appId, ContentGate.Update))
            {
                return Refuse("The content index is being built. Try again when it finishes.");
            }

            Begin(appId, UpdatePhase.Starting, verify);
            SetJob(Task.Factory.StartNew(() => RunUpdate(app, verify, actor), TaskCreationOptions.LongRunning));
            started = true;
            return new GameUpdateStartResult(true, verify ? "Update started (verifying all files, this is slow)." : "Update started.");
        }
        finally
        {
            if (!started)
            {
                ContentGate?.Exit(appId, ContentGate.Update);
                _gate.Exit();
            }
        }
    }

    public GameUpdateStartResult Cancel(uint appId)
    {
        lock (_sync)
        {
            if (_job == null || _job.IsCompleted || _jobApp != appId)
            {
                return new GameUpdateStartResult(false, "Nothing is running.");
            }

            if (_cancelRequested || !HasFreshDownloadEvidence())
            {
                return new GameUpdateStartResult(false, NotCancellableText);
            }

            _cancelRequested = true;
            return new GameUpdateStartResult(true, "Cancelling the download...");
        }
    }

    private static GameUpdateStartResult Refuse(string message) => new(false, message);

    // The gate is held here, so any steamcmd of that folder is not ours (e.g. left over from before a server restart).
    private string? CheckNoOrphanSteamCmd()
    {
        var scan = _probe.ScanProcess(_options.EffectivePath);
        if (scan.GameRunning)
        {
            return "A steamcmd process from the steamcmd folder is already running (perhaps left over from before a restart). Wait for it to finish or close it, then try again.";
        }

        return scan.CannotVerify ? "Cannot verify that no steamcmd is running, so nothing was started." : null;
    }

    private string? CheckGameNotRunning(GameUpdateApp app)
    {
        if (_liveServers() > 0)
        {
            return CloseGameText;
        }

        var scan = _probe.Scan(app.InstallRoot, app.ExeRelativePath);
        if (scan.GameRunning)
        {
            return CloseGameText;
        }

        return scan.CannotVerify ? "Cannot verify that no game is running, so the update was not started. " + CloseGameText : null;
    }

    private void Begin(uint appId, UpdatePhase phase, bool verify)
    {
        lock (_sync)
        {
            _jobApp = appId;
            _phase = phase;
            _verify = verify;
            _cancelRequested = false;
            _sawSuccess = false;
            _pastDownloadStart = false;
            _lastDownloadLineAt = default;
            _jobStarted = _now();
            _bytesDone = 0;
            _bytesTotal = 0;
            _percent = -1;
            _diskBytes = -1;
            _samples.Clear();
            _job = null;
        }
    }

    private void SetJob(Task task)
    {
        lock (_sync)
        {
            _job = task;
        }
    }

    private void SetPhase(UpdatePhase phase)
    {
        lock (_sync)
        {
            _phase = phase;
        }
    }

    // ---- check job -----------------------------------------------------------------------------------

    // One steamcmd app_info_print run; the caller holds the gate.
    private (WorkshopProcessResult Result, string Text) RunCheckProcess(GameUpdateApp app)
    {
        var steamCmdDirectory = Path.GetDirectoryName(_options.EffectivePath) ?? Environment.CurrentDirectory;
        var output = new StringBuilder();
        var result = _runner.Run(new WorkshopProcessRequest(_options.EffectivePath, BuildCheckArguments(app.AppId), steamCmdDirectory, _options.CheckTimeout, () => _stopping.IsCancellationRequested,
            OnLine: line =>
            {
                lock (output)
                {
                    if (output.Length < MaxCheckOutputChars)
                    {
                        output.Append(line).Append('\n');
                    }
                }
            }));
        lock (output) return (result, output.ToString());
    }

    // After a successful update, still holding the gate: what Steam publishes now, to compare with what steamcmd left. Errors are swallowed.
    private (ulong Build, Dictionary<string, string> Depots)? CheckDepotsAfterUpdate(GameUpdateApp app)
    {
        try
        {
            var (result, text) = RunCheckProcess(app);
            if (!result.TimedOut && TryParseLatest(text, out var build, out _) && TryParseDepots(text, out var depots))
            {
                return (build, depots);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("depot check after update failed: {Type}", ex.GetType().Name);
        }

        return null;
    }

    private void RunCheck(GameUpdateApp app)
    {
        var state = _store.Load(app.AppId);
        try
        {
            var (result, text) = RunCheckProcess(app);
            if (!result.TimedOut && TryParseLatest(text, out var build, out var timeUpdated))
            {
                state.LastCheckUtc = _now();
                state.LatestBuildId = build;
                state.LatestTimeUpdated = timeUpdated;
                if (TryParseDepots(text, out var depots))
                {
                    state.RecordDepots(build, depots);
                }

                var installed = ReadInstalled(app).Used;
                if (installed != null)
                {
                    state.InstalledBuildId = installed.BuildId;
                    state.InstalledSource = installed.Source;
                }

                state.LastResultKind = "check";
                state.LastResultMessage = installed == null
                    ? $"Latest build is {build}. The installed build could not be read."
                    : build == installed.BuildId
                        ? $"Up to date (build {build})."
                        : $"A newer build is available: {build} (installed {installed.BuildId}). This is advisory; the update itself decides what to download.";
            }
            else
            {
                state.LastResultKind = "failure";
                state.LastResultMessage = result.TimedOut
                    ? "Steam did not answer in time. Check the server's internet connection and try again."
                    : ClassifyCommon(LastLines(result.OutputTail), "Could not read the latest build from Steam.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("update check failed: {Type}", ex.GetType().Name);
            state.LastResultKind = "failure";
            state.LastResultMessage = "steamcmd could not be run.";
        }
        finally
        {
            state.LastResultAtUtc = _now();
            _store.Save(state);
            SetPhase(UpdatePhase.Idle);
            _gate.Exit();
        }
    }

    // ---- update job ----------------------------------------------------------------------------------

    private void RunUpdate(GameUpdateApp app, bool verify, AdminActor actor)
    {
        var steamCmdDirectory = Path.GetDirectoryName(_options.EffectivePath) ?? Environment.CurrentDirectory;
        var before = ReadInstalled(app).Used;
        uint versionBefore = 0;
        if (app.AppId == 570)
        {
            DotaSteamInfReader.TryReadClientVersion(app.InstallRoot, out versionBefore, out _, out _);
        }

        var kind = "failure";
        var message = "steamcmd could not be run.";
        var catalog = string.Empty;
        (ulong Build, Dictionary<string, string> Depots)? afterDepots = null;
        using var sampler = new CancellationTokenSource();
        var sampling = Task.Factory.StartNew(() => SampleDisk(app.InstallRoot, app.AppId, sampler.Token), TaskCreationOptions.LongRunning);
        try
        {
            var request = new WorkshopProcessRequest(
                _options.EffectivePath,
                BuildUpdateArguments(app.InstallRoot, app.AppId, verify),
                steamCmdDirectory,
                _options.Timeout,
                ShouldAbort: () =>
                {
                    lock (_sync)
                    {
                        // A kill needs fresh proof of a download (the piped output can lag behind a commit). Without it nothing is killed:
                        // the server stopping leaves steamcmd to finish by itself, a Cancel is dropped.
                        var fresh = HasFreshDownloadEvidence();
                        if (_cancelRequested && !fresh)
                        {
                            _cancelRequested = false;
                        }

                        return fresh && (_cancelRequested || _stopping.IsCancellationRequested);
                    }
                },
                OnLine: line => ParseLine(line, app.AppId),
                InProtectedPhase: () => { lock (_sync) return !HasFreshDownloadEvidence(); },
                ProtectedGrace: _options.CommitGrace);
            var run = _runner.Run(request);
            bool cancelled, success, provenDownload;
            lock (_sync)
            {
                provenDownload = HasFreshDownloadEvidence();
                cancelled = _cancelRequested;
                success = _sawSuccess;
            }

            var free = _freeSpace(app.InstallRoot);
            if (run.Aborted && cancelled)
            {
                kind = "cancelled";
                message = "The update was cancelled during the download. The partial download is kept and continues next time.";
            }
            else if (run.Aborted)
            {
                message = "The server was stopping; the download was interrupted. Start the update again to continue.";
            }
            else if (run.TimedOut)
            {
                message = $"steamcmd took longer than {_options.Timeout.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours and was stopped" + (provenDownload
                    ? ". Start the update again to continue."
                    : ", but it could not be confirmed which step it was in. Run Verify files before starting the game.");
            }
            else if (success)
            {
                kind = "success";
                message = AfterSuccess(app, before, versionBefore, out catalog);
                afterDepots = CheckDepotsAfterUpdate(app);
            }
            else if (DiskFull.IsMatch(run.OutputTail))
            {
                message = "The disk is full: steamcmd could not write the update" + (free >= 0 ? $" ({Gb(free)} free now)" : string.Empty) + ". Free some space and start the update again.";
            }
            else
            {
                message = ClassifyCommon(LastLines(run.OutputTail), "The update did not finish.") + (free >= 0 ? $" ({Gb(free)} free on the drive.)" : string.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("game update failed: {Type}", ex.GetType().Name);
            kind = "failure";
            message = "The update stopped unexpectedly. Check the game files with Verify files before starting the game.";
        }
        finally
        {
            sampler.Cancel();
            try { sampling.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { /* display only */ }
            try
            {
                try { UpdateFinished?.Invoke(app.AppId, kind); } catch (Exception ex) when (ex is not OutOfMemoryException) { _logger.LogWarning("update follow-up failed: {Type}", ex.GetType().Name); }
                var state = _store.Load(app.AppId);
                state.LastResultKind = kind;
                state.LastResultMessage = message;
                state.LastResultCatalog = kind == "success" ? catalog : string.Empty;
                state.LastResultAtUtc = _now();
                if (afterDepots is { } fresh)
                {
                    state.RecordDepots(fresh.Build, fresh.Depots);
                }

                bool touchedFiles;
                lock (_sync) touchedFiles = _pastDownloadStart;
                if (touchedFiles || kind == "success")
                {
                    state.LastRunUtc = _now();
                }

                if (kind == "success")
                {
                    state.LastUpdateUtc = _now();
                    var after = ReadInstalled(app).Used;
                    if (after != null)
                    {
                        state.InstalledBuildId = after.BuildId;
                        state.InstalledSource = after.Source;
                    }
                }

                _store.Save(state);
                try { _audit(actor, "game.update.done", "app:" + app.AppId.ToString(CultureInfo.InvariantCulture), kind); } catch (Exception) { /* an audit failure never blocks the job */ }
                if (catalog is CatalogRefreshed or CatalogFailed)
                {
                    try { _audit(actor, "game.update.catalog", "app:" + app.AppId.ToString(CultureInfo.InvariantCulture), catalog); } catch (Exception) { /* an audit failure never blocks the job */ }
                }
            }
            finally
            {
                ContentGate?.Exit(app.AppId, ContentGate.Update);
                SetPhase(UpdatePhase.Idle);
                _gate.Exit();
            }
        }
    }

    private string AfterSuccess(GameUpdateApp app, GameUpdateAcf? before, uint versionBefore, out string catalog)
    {
        catalog = string.Empty;
        var after = ReadInstalled(app).Used;
        var text = new StringBuilder("Update finished");
        if (after != null)
        {
            text.Append(before != null && before.BuildId != after.BuildId ? $": build {before.BuildId} to {after.BuildId}" : $" (build {after.BuildId})");
        }

        text.Append('.');
        if (app.AppId != 570)
        {
            return text.ToString();
        }

        uint version = 0;
        try { version = _afterUpdate() ?? 0; } catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* reported below */ }
        if (version != 0)
        {
            text.Append($" Client version is now {version}.");
        }
        else
        {
            text.Append(" The client version could not be refreshed automatically; press Auto Detect.");
        }

        var buildChanged = after != null && (before == null || before.BuildId != after.BuildId);
        if (buildChanged && _refreshCatalog != null)
        {
            // A failed refresh never turns the successful update into a failure: it is only reported.
            string reason;
            try
            {
                var import = _refreshCatalog();
                if (import.Success)
                {
                    catalog = CatalogRefreshed;
                    text.Append($" The cosmetic catalog was refreshed ({import.ItemCount} items, {import.HeroCount} heroes).");
                    return text.ToString();
                }

                reason = import.Message;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning("catalog refresh after update failed: {Type}", ex.GetType().Name);
                reason = "unexpected error";
            }

            catalog = CatalogFailed;
            text.Append($" The cosmetic catalog could not be refreshed automatically ({(string.IsNullOrWhiteSpace(reason) ? "unknown reason" : reason.Trim().TrimEnd('.'))}); press Update items.");
            return text.ToString();
        }

        if (version != 0 && versionBefore != 0 && versionBefore != version)
        {
            catalog = CatalogManual;
            text.Append(" The game version changed: press Update items to refresh the cosmetic catalog.");
        }

        return text.ToString();
    }

    /// <summary>Feeds one steamcmd line to the phase tracker (never stored or shown).</summary>
    private void ParseLine(string line, uint appId)
    {
        var success = SuccessLine.Match(line);
        var progress = Progress.Match(line);
        lock (_sync)
        {
            if (success.Success)
            {
                _sawSuccess = success.Groups[1].Value == appId.ToString(CultureInfo.InvariantCulture);
                return;
            }

            if (_phase is UpdatePhase.Committing or UpdatePhase.Idle or UpdatePhase.Checking)
            {
                return; // the commit phase is sticky
            }

            if (CommitMarker.IsMatch(line))
            {
                _phase = UpdatePhase.Committing;
                _pastDownloadStart = true;
                return;
            }

            if (!progress.Success)
            {
                return;
            }

            var label = progress.Groups[2].Value.Trim().ToLowerInvariant();
            if (!label.Contains("download", StringComparison.Ordinal))
            {
                _phase = UpdatePhase.Preparing;
                return;
            }

            _phase = UpdatePhase.Downloading;
            _pastDownloadStart = true;
            _lastDownloadLineAt = _now();
            if (double.TryParse(progress.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
            {
                _percent = Math.Clamp(p, 0, 100);
            }

            if (long.TryParse(progress.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var done)
                && long.TryParse(progress.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
            {
                _bytesDone = done;
                _bytesTotal = total;
                _samples.Enqueue((_now(), done));
                while (_samples.Count > 1 && (_samples.Last().At - _samples.Peek().At).TotalSeconds > 30)
                {
                    _samples.Dequeue();
                }
            }
        }
    }

    /// <summary>The last few lines only: an early line of a long output must not decide the message.</summary>
    private static string LastLines(string tail, int count = 6) => string.Join('\n', tail.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(count));

    private static string ClassifyCommon(string tail, string fallback)
    {
        if (Regex.IsMatch(tail, "no subscription|access denied|not available|license|licence", RegexOptions.IgnoreCase))
        {
            return "Steam did not allow an anonymous download of this game.";
        }

        if (Regex.IsMatch(tail, "no connection|failed to connect|timeout|connection", RegexOptions.IgnoreCase))
        {
            return "steamcmd could not reach Steam. Check the server's internet connection.";
        }

        if (Regex.IsMatch(tail, "login failure|invalid password|failed to log", RegexOptions.IgnoreCase))
        {
            return "steamcmd could not log in anonymously.";
        }

        return fallback;
    }

    public static string Gb(long bytes) => (bytes / 1073741824.0).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
}
