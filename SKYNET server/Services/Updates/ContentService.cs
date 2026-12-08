using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Updates;

/// <summary>
/// One owner per game folder at a time: the index and a steamcmd update never run together. While an update owns the folder the
/// published manifest is "refreshing" and nothing is served, from the first byte of the update.
/// </summary>
public sealed class ContentGate
{
    public const string Update = "update";
    public const string Index = "index";

    private readonly object _lock = new();
    private readonly Dictionary<uint, string> _owners = new();

    public bool TryEnter(uint appId, string owner)
    {
        lock (_lock)
        {
            return _owners.TryAdd(appId, owner);
        }
    }

    public void Exit(uint appId, string owner)
    {
        lock (_lock)
        {
            if (_owners.TryGetValue(appId, out var current) && current == owner)
            {
                _owners.Remove(appId);
            }
        }
    }

    public string Owner(uint appId)
    {
        lock (_lock)
        {
            return _owners.TryGetValue(appId, out var owner) ? owner : string.Empty;
        }
    }
}

public sealed class ContentOptions
{
    public int GlobalStreams { get; init; } = 2;
    public int GlobalStreamsGameOpen { get; init; } = 1;
    public int PerTokenStreams { get; init; } = 1;
    public int InfoPerMinute { get; init; } = 60;
    public long MaxManifestGzipBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxManifestJsonBytes { get; init; } = 512L * 1024 * 1024;
    public TimeSpan ReindexMinInterval { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ProbeCache { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long the installed build read for the "is the index older than the copy" test is reused (it is asked on every client request).</summary>
    public TimeSpan IdentityCache { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>What the status page and the client info show. Neutral texts, no absolute paths.</summary>
public sealed class ContentSnapshot
{
    public uint AppId { get; init; }
    public bool Supported { get; init; }
    public string Problem { get; init; } = string.Empty;
    public string State { get; init; } = "unavailable";
    public bool Published { get; init; }
    public string ManifestId { get; init; } = string.Empty;
    public string BuildId { get; init; } = string.Empty;
    public uint ClientVersion { get; init; }
    public string VersionDate { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public int FileCount { get; init; }
    public long LargestFileBytes { get; init; }
    public string IndexedUtc { get; init; } = string.Empty;
    public string IndexedAt { get; init; } = string.Empty;
    public int DurationSeconds { get; init; }
    public bool Indexing { get; init; }
    public string Stage { get; init; } = string.Empty;
    public int FilesDone { get; init; }
    public int FilesTotal { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    /// <summary>While indexing: bytes taken from the game's own VPK checksums without reading, and bytes read from the disk so far.</summary>
    public long ReusedBytes { get; init; }
    public long ReadBytes { get; init; }
    public bool CanCancel { get; init; }
    public bool GameOpen { get; set; }
    public bool UpdateRunning { get; init; }
    public bool Stale { get; init; }
    /// <summary>The installed copy is another build than the one the published index was built from: launchers are not served until it is regenerated.</summary>
    public bool OutOfDate { get; init; }
    public string InstalledBuildId { get; init; } = string.Empty;
    public uint InstalledClientVersion { get; init; }
    public bool LastIndexFailed { get; init; }
    public string Message { get; init; } = string.Empty;
    public long FreeBytes { get; set; } = -1;
}

/// <summary>
/// Builds, stores and publishes the content manifest of each configured game folder. The index only runs when an admin asks (or right
/// after a successful update that already had a manifest) and never during a steamcmd update; with a game or dedicated server open it
/// needs an explicit confirmation. Clients are served only while the state is ready (or while a re-index runs over a still valid manifest).
/// </summary>
public sealed class ContentService
{
    private sealed class AppState
    {
        public readonly object Sync = new();
        public bool Loaded;
        public ContentManifest? Manifest;
        public byte[] Gzip = Array.Empty<byte>();
        public bool Indexing;
        public bool Stale;
        public string Error = string.Empty;
        public string Message = string.Empty;
        public int DurationSeconds;
        public ContentIndexProgress Progress = new("", 0, 0, 0, 0);
        public CancellationTokenSource? Cancel;
        public Thread? Thread;
        public DateTime LastReindexScheduled = DateTime.MinValue;
        public long ProbeAt = long.MinValue;
        public bool ProbeValue;
        public long IdentityAt = long.MinValue;
        public (string BuildId, uint ClientVersion, string VersionDate) Identity;
    }

    private sealed class Current
    {
        public string ManifestId { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public int DurationSeconds { get; set; }
    }

    private readonly ConcurrentDictionary<uint, AppState> _apps = new();
    private readonly string _root;
    private readonly GameUpdateService _updates;
    private readonly IGameProcessProbe _probe;
    private readonly Func<int> _liveServers;
    private readonly Func<uint, (string BuildId, uint ClientVersion, string VersionDate)> _version;
    private readonly Action<AdminActor, string, string, string> _audit;
    private readonly Func<DateTime> _now;
    private readonly Func<string, long> _freeSpace;
    private readonly ILogger _logger;
    private readonly CancellationToken _stopping;

    public ContentGate Gate { get; }
    public ContentOptions Options { get; }

    public ContentService(string dataRoot, ContentOptions options, ContentGate gate, GameUpdateService updates, IGameProcessProbe probe, Func<int> liveServers,
        Func<uint, (string BuildId, uint ClientVersion, string VersionDate)> version, Action<AdminActor, string, string, string>? audit = null, Func<DateTime>? now = null,
        Func<string, long>? freeSpace = null, ILogger? logger = null, CancellationToken stopping = default)
    {
        _root = Path.Combine(dataRoot, "updates");
        Options = options;
        Gate = gate;
        _updates = updates;
        _probe = probe;
        _liveServers = liveServers;
        _version = version;
        _audit = audit ?? ((_, _, _, _) => { });
        _now = now ?? (() => DateTime.UtcNow);
        _freeSpace = freeSpace ?? GameUpdateService.DefaultFreeSpace;
        _logger = logger ?? NullLogger.Instance;
        _stopping = stopping;
    }

    private string Folder(uint appId) => Path.Combine(_root, appId.ToString(CultureInfo.InvariantCulture));

    private AppState Load(uint appId)
    {
        var app = _apps.GetOrAdd(appId, _ => new AppState());
        lock (app.Sync)
        {
            if (app.Loaded)
            {
                return app;
            }

            app.Loaded = true;
            try
            {
                var folder = Folder(appId);
                var currentPath = Path.Combine(folder, "current.json");
                var info = new FileInfo(currentPath);
                if (!info.Exists || info.Length > 64 * 1024)
                {
                    return app;
                }

                var current = JsonSerializer.Deserialize<Current>(File.ReadAllText(currentPath));
                if (current == null || current.ManifestId == null || current.ManifestId.Length != 16 || !current.ManifestId.All(Uri.IsHexDigit))
                {
                    return app;
                }

                var gzPath = Path.Combine(folder, "manifest-" + current.ManifestId + ".json.gz");
                var gz = new FileInfo(gzPath);
                if (!gz.Exists || gz.Length > Options.MaxManifestGzipBytes)
                {
                    return app;
                }

                var bytes = File.ReadAllBytes(gzPath);
                if (ContentManifest.TryParseGzip(bytes, Options.MaxManifestJsonBytes, out var manifest, out _) && manifest != null && manifest.AppId == appId && manifest.ManifestId == current.ManifestId)
                {
                    app.Manifest = manifest;
                    app.Gzip = bytes;
                    app.Message = current.Message;
                    app.DurationSeconds = current.DurationSeconds;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                app.Manifest = null;
                app.Gzip = Array.Empty<byte>();
                _logger.LogWarning("content manifest could not be loaded: {Type}", ex.GetType().Name);
            }
        }

        return app;
    }

    // ---- state -------------------------------------------------------------------------------------

    private string StateOf(uint appId, AppState app, bool outOfDate)
    {
        // caller holds app.Sync
        if (Gate.Owner(appId) == ContentGate.Update || app.Stale || outOfDate)
        {
            return "refreshing";
        }

        if (app.Error.Length > 0 && app.Manifest == null)
        {
            return "error";
        }

        if (app.Manifest == null)
        {
            return app.Indexing ? "indexing" : "unavailable";
        }

        return app.Indexing ? "indexing" : "ready";
    }

    /// <summary>The manifest and its gzip when clients may be served right now; otherwise the state name that explains why not.</summary>
    public bool TryGetServing(uint appId, out ContentManifest manifest, out byte[] gzip, out string state)
    {
        var app = Load(appId);
        var outOfDate = OutOfDate(appId, app, out _, out _);
        lock (app.Sync)
        {
            state = StateOf(appId, app, outOfDate);
            manifest = app.Manifest!;
            gzip = app.Gzip;
            return app.Manifest != null && (state == "ready" || state == "indexing");
        }
    }

    /// <summary>
    /// True when a manifest is published and the installed copy (the build <see cref="GameUpdateService.Evaluate"/> believes, and steam.inf's client version)
    /// is not the one it was built from, so serving it would hand launchers the old game. Reads two small files, no hashing, and is reused for
    /// <see cref="ContentOptions.IdentityCache"/>. The build decides when both sides know it; the client version only when one of them does not.
    /// While a steamcmd update owns the folder the state is already "refreshing", so nothing is read.
    /// </summary>
    private bool OutOfDate(uint appId, AppState app, out string installedBuild, out uint installedVersion)
    {
        installedBuild = string.Empty;
        installedVersion = 0;
        if (Gate.Owner(appId) == ContentGate.Update)
        {
            return false;
        }

        ContentManifest? manifest;
        (string BuildId, uint ClientVersion, string VersionDate) current;
        bool fresh;
        lock (app.Sync)
        {
            manifest = app.Manifest;
            current = app.Identity;
            fresh = app.IdentityAt != long.MinValue && Environment.TickCount64 - app.IdentityAt < (long)Options.IdentityCache.TotalMilliseconds;
        }

        if (manifest == null)
        {
            return false;
        }

        if (!fresh)
        {
            try
            {
                current = _version(appId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }

            lock (app.Sync)
            {
                app.Identity = current;
                app.IdentityAt = Environment.TickCount64;
            }
        }

        installedBuild = current.BuildId;
        installedVersion = current.ClientVersion;
        return BuiltForAnotherBuild(manifest, current.BuildId, current.ClientVersion);
    }

    internal static bool BuiltForAnotherBuild(ContentManifest manifest, string installedBuild, uint installedVersion)
    {
        if (ulong.TryParse(manifest.BuildId, NumberStyles.None, CultureInfo.InvariantCulture, out var built) && built != 0
            && ulong.TryParse(installedBuild, NumberStyles.None, CultureInfo.InvariantCulture, out var installed) && installed != 0)
        {
            return built != installed;
        }

        return manifest.ClientVersion != 0 && installedVersion != 0 && manifest.ClientVersion != installedVersion;
    }

    public bool StillServing(uint appId, string manifestId) =>
        TryGetServing(appId, out var manifest, out _, out _) && manifest.ManifestId == manifestId;

    public bool IsSupported(uint appId) => _updates.TryResolveApp(appId, out _, out _);

    public bool GameOpen(uint appId)
    {
        if (!_updates.TryResolveApp(appId, out var game, out _))
        {
            return false;
        }

        var app = _apps.GetOrAdd(appId, _ => new AppState());
        var tick = Environment.TickCount64;
        lock (app.Sync)
        {
            if (app.ProbeAt != long.MinValue && tick - app.ProbeAt < (long)Options.ProbeCache.TotalMilliseconds)
            {
                return app.ProbeValue;
            }
        }

        bool open;
        try
        {
            var scan = _probe.Scan(game.InstallRoot, game.ExeRelativePath);
            open = scan.GameRunning || scan.CannotVerify || _liveServers() > 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            open = true;
        }

        lock (app.Sync)
        {
            app.ProbeAt = tick;
            app.ProbeValue = open;
        }

        return open;
    }

    /// <summary>Steam's state for the served build (see <see cref="ContentSteamState"/> and <see cref="GameUpdateService.Evaluate"/>), or null when the server cannot vouch for it.</summary>
    public SteamState? SteamStateOf(uint appId, string servedBuildId) =>
        _updates.TryResolveApp(appId, out var game, out _) ? _updates.PublishableSteamState(game, servedBuildId) : null;

    public int GlobalStreamLimit(uint appId) => GameOpen(appId) ? Options.GlobalStreamsGameOpen : Options.GlobalStreams;

    public ContentSnapshot GetSnapshot(uint appId, bool forAdmin = true)
    {
        var supported = _updates.TryResolveApp(appId, out var game, out var problem);
        var app = Load(appId);
        var outOfDate = OutOfDate(appId, app, out var installedBuild, out var installedVersion);
        ContentSnapshot snapshot;
        lock (app.Sync)
        {
            var manifest = app.Manifest;
            var progress = app.Progress;
            snapshot = new ContentSnapshot
            {
                AppId = appId,
                Supported = supported,
                Problem = problem,
                State = StateOf(appId, app, outOfDate),
                Published = manifest != null,
                ManifestId = manifest?.ManifestId ?? string.Empty,
                BuildId = manifest?.BuildId ?? string.Empty,
                ClientVersion = manifest?.ClientVersion ?? 0,
                VersionDate = manifest?.VersionDate ?? string.Empty,
                TotalBytes = manifest?.TotalBytes ?? 0,
                FileCount = manifest?.Files.Count ?? 0,
                LargestFileBytes = manifest?.LargestFile ?? 0,
                IndexedUtc = manifest?.IndexedUtc.ToString("o", CultureInfo.InvariantCulture) ?? string.Empty,
                IndexedAt = manifest != null ? manifest.IndexedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty,
                DurationSeconds = app.DurationSeconds,
                Indexing = app.Indexing,
                Stage = app.Indexing ? progress.Stage : string.Empty,
                FilesDone = app.Indexing ? progress.FilesDone : 0,
                FilesTotal = app.Indexing ? progress.FilesTotal : 0,
                BytesDone = app.Indexing ? progress.BytesDone : 0,
                BytesTotal = app.Indexing ? progress.BytesTotal : 0,
                ReusedBytes = app.Indexing ? progress.ReusedBytes : 0,
                ReadBytes = app.Indexing ? progress.ReadBytes : 0,
                CanCancel = app.Indexing && app.Cancel is { IsCancellationRequested: false },
                UpdateRunning = Gate.Owner(appId) == ContentGate.Update,
                Stale = app.Stale,
                OutOfDate = outOfDate,
                InstalledBuildId = outOfDate ? installedBuild : string.Empty,
                InstalledClientVersion = outOfDate ? installedVersion : 0,
                LastIndexFailed = app.Error.Length > 0 && app.Manifest != null,
                Message = app.Error.Length > 0 ? (app.Manifest != null ? (outOfDate ? "The last index failed (" + app.Error + "). Launchers wait until a Check succeeds." : "The last index failed (" + app.Error + ") and the previous one is still served. You can try again.") : app.Error) : app.Message
            };
        }

        if (!forAdmin)
        {
            return snapshot;
        }

        snapshot.GameOpen = supported && GameOpen(appId);
        snapshot.FreeBytes = supported ? _freeSpace(game.InstallRoot) : -1;
        return snapshot;
    }

    // ---- commands ----------------------------------------------------------------------------------

    /// <summary>Starts an index. With a game or dedicated server open it needs <paramref name="allowGameOpen"/> (the admin confirmed the warning).</summary>
    public GameUpdateStartResult StartIndex(uint appId, bool allowGameOpen, AdminActor actor)
    {
        if (!_updates.TryResolveApp(appId, out var game, out var problem))
        {
            return new GameUpdateStartResult(false, problem);
        }

        if (!allowGameOpen && GameOpenFresh(appId, game))
        {
            return new GameUpdateStartResult(false, "The game or a dedicated server is open, so the index is not updated. Close it and press Check.");
        }

        var app = Load(appId);
        if (!Gate.TryEnter(appId, ContentGate.Index))
        {
            return new GameUpdateStartResult(false, Gate.Owner(appId) == ContentGate.Update ? "A game update is running. Indexing starts when it is done." : "The index is already being built.");
        }

        var cancel = new CancellationTokenSource();
        ContentManifest? previous;
        lock (app.Sync)
        {
            previous = app.Manifest;
            app.Indexing = true;
            app.Error = string.Empty;
            app.Cancel = cancel;
            app.Progress = new ContentIndexProgress("scanning", 0, 0, 0, 0);
        }

        var thread = new Thread(() => RunIndex(appId, app, game, previous, cancel, actor)) { IsBackground = true, Name = "content-index" };
        lock (app.Sync)
        {
            app.Thread = thread;
        }

        thread.Start();
        return new GameUpdateStartResult(true, previous == null ? "Building the index. The first run reads the whole game and can take a long time." : "Updating the index (only changed files are read).");
    }

    /// <summary>
    /// The index part of Check: starts building the index when there is none (the first one) or when the published one is older than the installed copy,
    /// through the normal single job (one at a time, cancellable, refused with a game open). Null when the index is already current: nothing is read.
    /// </summary>
    public GameUpdateStartResult? EnsureCurrent(uint appId, AdminActor actor)
    {
        if (!_updates.TryResolveApp(appId, out _, out _))
        {
            return null;
        }

        var app = Load(appId);
        bool none;
        lock (app.Sync)
        {
            none = app.Manifest == null && !app.Indexing;
        }

        return none ? StartIndex(appId, allowGameOpen: false, actor) : ReindexIfOutOfDate(appId, actor);
    }

    /// <summary>
    /// Starts the re-index when the published one was built for another build than the installed copy (null when it is current or there is none: a first
    /// index is always the admin's call). Never runs beside another index or an update and, with a game open, is refused like any index. Called when the
    /// admin presses Check and once at server start; nothing polls.
    /// </summary>
    public GameUpdateStartResult? ReindexIfOutOfDate(uint appId, AdminActor actor)
    {
        if (!_updates.TryResolveApp(appId, out _, out _))
        {
            return null;
        }

        var app = Load(appId);
        lock (app.Sync)
        {
            app.IdentityAt = long.MinValue;
        }

        return OutOfDate(appId, app, out _, out _) ? StartIndex(appId, allowGameOpen: false, actor) : null;
    }

    private bool GameOpenFresh(uint appId, GameUpdateApp game)
    {
        var app = _apps.GetOrAdd(appId, _ => new AppState());
        lock (app.Sync)
        {
            app.ProbeAt = long.MinValue;
        }

        return GameOpen(appId);
    }

    public GameUpdateStartResult CancelIndex(uint appId)
    {
        var app = Load(appId);
        lock (app.Sync)
        {
            if (!app.Indexing || app.Cancel == null || app.Cancel.IsCancellationRequested)
            {
                return new GameUpdateStartResult(false, "No index is being built.");
            }

            app.Cancel.Cancel();
            return new GameUpdateStartResult(true, "Cancelling the index...");
        }
    }

    /// <summary>The running index thread, for tests that wait for it.</summary>
    public Thread? IndexThread(uint appId)
    {
        var app = Load(appId);
        lock (app.Sync)
        {
            return app.Thread;
        }
    }

    /// <summary>Called by the update job when it ends: the folder may have changed, so the published manifest is stale until re-indexed.</summary>
    public void OnUpdateFinished(uint appId, string kind)
    {
        if (kind == "cancelled")
        {
            return;
        }

        var app = Load(appId);
        bool hadManifest;
        lock (app.Sync)
        {
            hadManifest = app.Manifest != null;
            app.Stale = hadManifest;
        }

        if (hadManifest)
        {
            _ = Task.Run(() =>
            {
                try
                {
                for (var i = 0; i < 40 && !_stopping.IsCancellationRequested; i++)
                {
                    var result = StartIndex(appId, allowGameOpen: false, new AdminActor(string.Empty, 0));
                    if (result.Accepted || Gate.Owner(appId) != ContentGate.Update)
                    {
                        return;
                    }

                    Thread.Sleep(250);
                }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning("content re-index after update failed: {Type}", ex.GetType().Name);
                }
            });
        }
    }

    /// <summary>A drifted file was found while serving: ask for one background re-index, at most once per interval, never with a game open.</summary>
    public void ScheduleReindex(uint appId)
    {
        var app = Load(appId);
        lock (app.Sync)
        {
            if (app.Indexing || _now() - app.LastReindexScheduled < Options.ReindexMinInterval)
            {
                return;
            }

            app.LastReindexScheduled = _now();
        }

        StartIndex(appId, allowGameOpen: false, new AdminActor(string.Empty, 0));
    }

    // ---- the index thread ----------------------------------------------------------------------------

    private void RunIndex(uint appId, AppState app, GameUpdateApp game, ContentManifest? previous, CancellationTokenSource cancel, AdminActor actor)
    {
        var started = Stopwatch.StartNew();
        var kind = "failure";
        string message;
        try
        {
            var cachePath = Path.Combine(Folder(appId), VpkCacheFile);
            var loadedCache = VpkCache.Load(cachePath);
            var damagedCache = loadedCache == null && File.Exists(cachePath);
            var result = ContentIndexer.Run(appId, game.InstallRoot, previous, () => _version(appId), p => { lock (app.Sync) app.Progress = p; },
                () => cancel.IsCancellationRequested || _stopping.IsCancellationRequested, _now(), loadedCache);
            var seconds = (int)started.Elapsed.TotalSeconds;
            message = $"Indexed {result.Manifest.Files.Count} files ({result.Hashed} read, {result.Reused} unchanged).";
            if (result.ReusedBytes > 0)
            {
                message += $" Reused {result.ReusedBytes / (1024 * 1024)} MB from the game's own VPK checksums; read {result.ReadBytes / (1024 * 1024)} MB.";
            }
            else if (result.Note == ContentIndexer.NoteSpotCheck)
            {
                message += " A spot-check of the reused chunks did not match, so the whole game was read.";
            }
            else if (result.Note == ContentIndexer.NoteDirectory)
            {
                message += " The game's VPK checksum file could not be verified, so the whole game was read.";
            }

            Publish(appId, app, result.Manifest, seconds, message);
            SaveVpkCache(appId, result.Cache, cachePath, damagedCache);
            _logger.LogInformation("content index: {Files} files, {Read} MB read, {Reused} MB reused from VPK checksums", result.Manifest.Files.Count, result.ReadBytes / (1024 * 1024), result.ReusedBytes / (1024 * 1024));
            kind = "success";
        }
        catch (OperationCanceledException)
        {
            kind = "cancelled";
            message = OutOfDate(appId, app, out _, out _) ? "The index was cancelled. Launchers wait until a Check succeeds." : "The index was cancelled. The previous one stays published.";
            lock (app.Sync) app.Message = message;
        }
        catch (ContentIndexException ex)
        {
            message = ex.Message;
            lock (app.Sync) app.Error = message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("content index failed: {Type}", ex.GetType().Name);
            message = "The index could not be built.";
            lock (app.Sync) app.Error = message;
        }
        finally
        {

            lock (app.Sync)
            {
                app.Indexing = false;
                app.Cancel = null;
                if (kind == "success")
                {
                    app.Stale = false;
                }
            }

            Gate.Exit(appId, ContentGate.Index);
            try { _audit(actor, "game.index.done", "app:" + appId.ToString(CultureInfo.InvariantCulture), kind); } catch (Exception) { /* an audit failure never blocks the job */ }
        }
    }

    private const string VpkCacheFile = "vpk-cache.json.gz";

    // The cache of the index just published (written whole, only after a completed index; a cancelled or failed run leaves the previous file). Losing it only costs a full read next time.
    private void SaveVpkCache(uint appId, VpkCache? cache, string path, bool damaged)
    {
        try
        {
            if (cache != null && cache.Files.Count > 0)
            {
                Directory.CreateDirectory(Folder(appId));
                cache.Save(path);
            }
            else if (damaged)
            {
                File.Delete(path); // an unreadable cache is replaced by the new one, or removed when this run has none
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("content VPK cache could not be saved: {Type}", ex.GetType().Name);
            try { File.Delete(path); } catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { /* next time it is simply missing */ }
        }
    }

    private void Publish(uint appId, AppState app, ContentManifest manifest, int seconds, string message)
    {
        var gzip = manifest.ToGzip();
        if (gzip.Length > Options.MaxManifestGzipBytes)
        {
            throw new ContentIndexException("The manifest is larger than the allowed size.");
        }

        try
        {
            var folder = Folder(appId);
            Directory.CreateDirectory(folder);
            var gzPath = Path.Combine(folder, "manifest-" + manifest.ManifestId + ".json.gz");
            var temp = gzPath + ".tmp";
            File.WriteAllBytes(temp, gzip);
            File.Move(temp, gzPath, overwrite: true);
            var currentPath = Path.Combine(folder, "current.json");
            var tempCurrent = currentPath + ".tmp";
            File.WriteAllText(tempCurrent, JsonSerializer.Serialize(new Current { ManifestId = manifest.ManifestId, Message = message, DurationSeconds = seconds }));
            if (File.Exists(currentPath))
            {
                File.Replace(tempCurrent, currentPath, null);
            }
            else
            {
                File.Move(tempCurrent, currentPath);
            }

            // keep the current and the previous manifest only
            foreach (var old in new DirectoryInfo(folder).EnumerateFiles("manifest-*.json.gz").OrderByDescending(f => f.LastWriteTimeUtc).Skip(2))
            {
                try { old.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ContentIndexException("The manifest could not be saved.");
        }

        lock (app.Sync)
        {
            app.Manifest = manifest;
            app.Gzip = gzip;
            app.DurationSeconds = seconds;
            app.Message = message;
            app.Error = string.Empty;
            app.IdentityAt = long.MinValue;
        }
    }

    /// <summary>Publishes a ready-made manifest without touching the disk of the game (self-check seam).</summary>
    internal void PublishForTest(uint appId, ContentManifest manifest)
    {
        var app = Load(appId);
        lock (app.Sync)
        {
            app.Manifest = manifest;
            app.Gzip = manifest.ToGzip();
            app.Error = string.Empty;
            app.Stale = false;
            app.IdentityAt = long.MinValue;
        }
    }
}
