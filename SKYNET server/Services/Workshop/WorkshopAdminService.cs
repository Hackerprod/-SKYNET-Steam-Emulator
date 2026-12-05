using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;

namespace SKYNET_server.Services.Workshop;

/// <summary><paramref name="Conflict"/> is set only when an import stopped on a row a client registered at the same id (the page then scrolls to that list).</summary>
public sealed record WorkshopAdminResult(bool Success, string Message, ulong PublishedFileId = 0, bool Conflict = false);

public sealed class WorkshopAdminItem
{
    public ulong Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string License { get; init; } = string.Empty;
    public string SourceNote { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    /// <summary>The Steam id when hosted under a local alias (Id), else 0.</summary>
    public ulong SourceId { get; init; }
    public bool Public { get; init; }
    public bool Banned { get; init; }
    public int Revision { get; init; }
    public long PackageSize { get; init; }
    public long TotalSize { get; init; }
    public int FileCount { get; init; }
    public uint TimeUpdated { get; init; }
    public int Subscribers { get; init; }
    public bool PackagePresent { get; init; }
    /// <summary>Files dropped at import because their type is not allowed (from the manifest; the names are bounded).</summary>
    public int DroppedCount { get; init; }
    public IReadOnlyList<string> DroppedFiles { get; init; } = Array.Empty<string>();
    public string MetaSource { get; init; } = string.Empty;
    public int MetaLocks { get; init; }
    public int MetaRev { get; init; }
    public bool HasPreview { get; init; }
    public long SteamSubscriptions { get; init; }
    public long SteamFavorited { get; init; }
    public long SteamViews { get; init; }
    public long SteamSnapshotAt { get; init; }
    public ulong SteamCreatorId { get; init; }
    public long SteamFileSize { get; init; }
    /// <summary>The "Fetch metadata" button: only for rows that have a Steam id (an alias row with a source id, or an id outside the alias range).</summary>
    public bool CanFetchMetadata => WorkshopAdminService.CanFetchMetadata(Id, SourceId);
}

/// <summary>A row a client registered at an id in app 570 (not hosted). The admin can delete it or adopt it.</summary>
public sealed class WorkshopForeignRow
{
    public ulong Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public ulong OwnerSteamId { get; init; }
    public int Subscribers { get; init; }
}

public sealed class WorkshopFetchStatus
{
    public string State { get; init; } = "idle"; // idle | running | done
    public ulong ItemId { get; init; }
    public bool Success { get; init; }
    public string Outcome { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public DateTime StartedUtc { get; init; }
    public DateTime FinishedUtc { get; init; }
}

/// <summary>
/// What the admin page does with hosted items: list, edit text, show/hide, delete, resolve foreign rows, and run one steamcmd
/// fetch at a time in the background. The page checks the admin session; every method here also validates its input and
/// only ever touches app 570 rows. Imports go through <see cref="WorkshopImportService"/>, so the same validator applies.
/// </summary>
public sealed class WorkshopAdminService
{
    public const int MaxTitle = 128;
    public const int MaxDescription = 7999;
    public const int MaxLicense = 512;
    public const int MaxSourceNote = 2000;
    public const int MaxForeignRows = 50;

    private readonly IDbContextFactory<SteamDbContext> _db;
    private readonly WorkshopImportService _import;
    private readonly SteamCmdService _steamCmd;
    private readonly WorkshopMetadataClient? _metadata;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<WorkshopSuggestion> _suggestions;
    private readonly object _jobLock = new();
    private WorkshopFetchStatus _fetch = new();
    private Task _fetchTask = Task.CompletedTask;
    private readonly CancellationToken _stopping;

    public WorkshopAdminService(
        IDbContextFactory<SteamDbContext> db,
        WorkshopImportService import,
        SteamCmdService steamCmd,
        WorkshopMetadataClient? metadata,
        ILogger<WorkshopAdminService>? logger = null,
        CancellationToken stopping = default,
        IReadOnlyList<WorkshopSuggestion>? suggestions = null)
    {
        _suggestions = suggestions ?? Array.Empty<WorkshopSuggestion>();
        _stopping = stopping;
        if (stopping.CanBeCanceled)
        {
            // Shutdown waits (bounded) for the running job: the callback in the runner kills steamcmd and the job folder is removed.
            stopping.Register(() =>
            {
                try { FetchTask.Wait(TimeSpan.FromSeconds(15)); } catch { /* shutting down */ }
            });
        }

        _db = db;
        _import = import;
        _steamCmd = steamCmd;
        _metadata = metadata;
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public WorkshopLimits Limits => WorkshopLimits.Default;

    // ---- list ---------------------------------------------------------------------------------------
    public IReadOnlyList<WorkshopAdminItem> ListHosted()
    {
        using var db = _db.CreateDbContext();
        var rows = db.WorkshopItems.AsNoTracking()
            .Where(r => r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp)
            .OrderByDescending(r => r.TimeUpdated)
            .ToList();
        var counts = SubscriberCounts(db, rows.Select(r => r.PublishedFileId).ToList());
        return rows.Select(r => new WorkshopAdminItem
        {
            Id = r.PublishedFileId,
            Title = r.Title,
            Description = r.Description,
            License = r.License,
            SourceNote = r.SourceNote,
            Source = r.Source,
            SourceId = r.SourceId,
            Public = r.Visibility == WorkshopConstants.VisibilityPublic,
            Banned = r.Banned,
            Revision = r.Revision,
            PackageSize = r.FileSize,
            TotalSize = r.TotalFilesSize,
            FileCount = r.FileCount,
            TimeUpdated = r.TimeUpdated,
            Subscribers = counts.GetValueOrDefault(r.PublishedFileId),
            PackagePresent = PackageExists(r),
            DroppedCount = ReadDropped(r).Count,
            DroppedFiles = ReadDropped(r).Names,
            MetaSource = r.MetaSource,
            MetaLocks = r.MetaLocks,
            MetaRev = r.MetaRev,
            HasPreview = r.PreviewFile.Length > 0,
            SteamSubscriptions = r.SteamSubscriptions,
            SteamFavorited = r.SteamFavorited,
            SteamViews = r.SteamViews,
            SteamSnapshotAt = r.SteamSnapshotAt,
            SteamCreatorId = r.SteamCreatorId,
            SteamFileSize = r.SteamFileSize
        }).ToList();
    }

    public IReadOnlyList<WorkshopForeignRow> ListForeignRows()
    {
        using var db = _db.CreateDbContext();
        var rows = db.WorkshopItems.AsNoTracking()
            .Where(r => !r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp)
            .OrderBy(r => r.PublishedFileId)
            .Take(MaxForeignRows)
            .ToList();
        var counts = SubscriberCounts(db, rows.Select(r => r.PublishedFileId).ToList());
        return rows.Select(r => new WorkshopForeignRow
        {
            Id = r.PublishedFileId,
            Title = r.Title,
            OwnerSteamId = r.OwnerSteamId,
            Subscribers = counts.GetValueOrDefault(r.PublishedFileId)
        }).ToList();
    }

    public int CountForeignRows()
    {
        using var db = _db.CreateDbContext();
        return db.WorkshopItems.AsNoTracking().Count(r => !r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp);
    }

    private static Dictionary<ulong, int> SubscriberCounts(SteamDbContext db, List<ulong> ids) =>
        ids.Count == 0
            ? new Dictionary<ulong, int>()
            : db.WorkshopSubscriptions.AsNoTracking()
                .Where(s => ids.Contains(s.PublishedFileId))
                .GroupBy(s => s.PublishedFileId)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToDictionary(x => x.Id, x => x.Count);

    /// <summary>The dropped-file record of the current revision's manifest (empty when absent or unreadable).</summary>
    private (int Count, IReadOnlyList<string> Names) ReadDropped(WorkshopItemRecord row)
    {
        if (row.Revision <= 0)
        {
            return (0, Array.Empty<string>());
        }

        try
        {
            var path = Path.Combine(_import.Storage.RevisionDirectory(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision), "manifest.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024)
            {
                return (0, Array.Empty<string>());
            }

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            var count = document.RootElement.TryGetProperty("droppedCount", out var c) && c.TryGetInt32(out var n) ? n : 0;
            var names = new List<string>();
            if (document.RootElement.TryGetProperty("dropped", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray().Take(WorkshopPackager.MaxDroppedListed))
                {
                    names.Add(WorkshopPathRules.Printable(entry.GetString() ?? string.Empty));
                }
            }

            return (count, names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return (0, Array.Empty<string>());
        }
    }

    /// <summary>The stored preview of a hosted row for the admin thumbnail: only the stored name (png/jpg) is ever opened. Null when there is none.</summary>
    public (byte[]? Bytes, string? ContentType) ReadPreview(ulong id)
    {
        try
        {
            using var db = _db.CreateDbContext();
            var row = FindHosted(db, id);
            var type = row?.PreviewFile switch { "preview.png" => "image/png", "preview.jpg" => "image/jpeg", _ => null };
            if (row == null || type == null || row.Revision <= 0)
            {
                return (null, null);
            }

            var path = Path.Combine(_import.Storage.RevisionDirectory(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision), row.PreviewFile);
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0 && info.Length <= Limits.MaxPreviewBytes ? (File.ReadAllBytes(path), type) : (null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    private bool PackageExists(WorkshopItemRecord row)
    {
        if (row.Revision <= 0)
        {
            return false;
        }

        try
        {
            return File.Exists(Path.Combine(_import.Storage.RevisionDirectory(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision), "package.zip"));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // ---- input helpers -------------------------------------------------------------------------------
    /// <summary>Optional id field: empty means "allocate a local id"; otherwise digits only (see <see cref="SteamCmdService.TryParseItemId"/>).</summary>
    public static bool TryParseOptionalId(string? text, out ulong id)
    {
        id = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        return SteamCmdService.TryParseItemId(text.Trim(), out id);
    }

    /// <summary>
    /// Admin-typed text through the one sanitiser: valid code points, no control or bidi characters (a title keeps no line breaks,
    /// multiline turns CRLF into LF), trimmed, and cut to <paramref name="max"/> UTF-8 bytes on a code-point boundary.
    /// </summary>
    public static string CleanText(string? value, int max, bool multiline) => WorkshopMetaText.Sanitize(value, max, multiline);

    // ---- imports (folder and zip; the fetch path is below) -----------------------------------------------
    public WorkshopAdminResult ImportFolder(string? folder, string? idText, string? title, string? license, string? sourceNote, bool skipDisallowed = false)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.Length > 400)
        {
            return new WorkshopAdminResult(false, "Choose a folder first.");
        }

        if (!TryParseOptionalId(idText, out var id))
        {
            return new WorkshopAdminResult(false, "The item id must be a number (leave it empty for a local id).");
        }

        var result = _import.ImportFolder(folder.Trim(), BuildRequest(id, title, license, sourceNote, skipDisallowed));
        return Describe(result);
    }

    /// <summary>The zip is a file already written to a server-chosen path; the uploaded file name never reaches the file system.</summary>
    public WorkshopAdminResult ImportZip(string zipPath, string? idText, string? title, string? license, string? sourceNote, bool skipDisallowed = false)
    {
        if (!TryParseOptionalId(idText, out var id))
        {
            return new WorkshopAdminResult(false, "The item id must be a number (leave it empty for a local id).");
        }

        return Describe(_import.ImportZip(zipPath, BuildRequest(id, title, license, sourceNote, skipDisallowed)));
    }

    private static WorkshopImportRequest BuildRequest(ulong id, string? title, string? license, string? sourceNote, bool skipDisallowed = false) => new()
    {
        SkipDisallowedFiles = skipDisallowed,
        PublishedFileId = id,
        Title = CleanText(title, MaxTitle, false),
        License = CleanText(license, MaxLicense, false),
        SourceNote = CleanText(sourceNote, MaxSourceNote, true)
    };

    /// <summary>"2000000001", or "Steam id 3246316298, hosted as 2000000001" for an aliased item.</summary>
    public static string DescribeId(ulong hostedId, ulong sourceId) =>
        sourceId == 0 ? WorkshopConstants.FormatId(hostedId) : $"Steam id {WorkshopConstants.FormatId(sourceId)}, hosted as {WorkshopConstants.FormatId(hostedId)}";

    private static WorkshopAdminResult Describe(WorkshopImportResult result) => result.Status switch
    {
        WorkshopImportStatus.Imported => new WorkshopAdminResult(true,
            $"Imported item {DescribeId(result.PublishedFileId, result.SourceId)} as revision {result.Revision} ({result.Package?.FileCount ?? 0} files{DescribeDropped(result.Package)}). It is hidden until you show it.", result.PublishedFileId),
        WorkshopImportStatus.Conflict => new WorkshopAdminResult(false,
            $"Item {result.PublishedFileId}: a row a client registered already uses this id. Delete it or adopt it in the list below; nothing was changed.", result.PublishedFileId, Conflict: true),
        _ => new WorkshopAdminResult(false, "Import refused: " + result.Message, result.PublishedFileId)
    };

    /// <summary>", N skipped: a, b, c" (first names only), or empty when nothing was dropped.</summary>
    private static string DescribeDropped(WorkshopPackageResult? package)
    {
        if (package == null || package.DroppedCount == 0)
        {
            return string.Empty;
        }

        var shown = package.DroppedFiles.Take(10).ToList();
        var more = package.DroppedCount - shown.Count;
        return $"; {package.DroppedCount} skipped (type not allowed): " + string.Join(", ", shown) + (more > 0 ? $" and {more} more" : string.Empty);
    }

    // ---- edit / visibility / delete ---------------------------------------------------------------------------
    public WorkshopAdminResult Update(ulong id, string? title, string? description, string? license, string? sourceNote)
    {
        var cleanTitle = CleanText(title, MaxTitle, false);
        if (cleanTitle.Length == 0)
        {
            return new WorkshopAdminResult(false, "The title cannot be empty.", id);
        }

        using var db = _db.CreateDbContext();
        var row = FindHosted(db, id);
        if (row == null)
        {
            return new WorkshopAdminResult(false, "Item not found.", id);
        }

        // An edit locks the field, but only when the text really changed (a browser sends CRLF, the stored text has LF).
        var cleanDescription = CleanText(description, MaxDescription, true);
        var textChanged = false;
        if (WorkshopMetaText.NormalizeForCompare(cleanTitle) != WorkshopMetaText.NormalizeForCompare(row.Title))
        {
            row.MetaLocks |= WorkshopMetaLocks.Title;
            textChanged = true;
        }

        if (WorkshopMetaText.NormalizeForCompare(cleanDescription) != WorkshopMetaText.NormalizeForCompare(row.Description))
        {
            row.MetaLocks |= WorkshopMetaLocks.Description;
            textChanged = true;
        }

        if (textChanged)
        {
            row.MetaRev++;
            if (row.MetaSource.Length == 0) row.MetaSource = "manual";
        }

        row.Title = cleanTitle;
        row.Description = cleanDescription;
        row.License = CleanText(license, MaxLicense, false);
        row.SourceNote = CleanText(sourceNote, MaxSourceNote, true);
        db.SaveChanges();
        return new WorkshopAdminResult(true, "Saved.", id);
    }

    /// <summary>Show needs a package and a non-banned item (items from manual imports are born hidden).</summary>
    public WorkshopAdminResult SetVisibility(ulong id, bool makePublic)
    {
        using var db = _db.CreateDbContext();
        var row = FindHosted(db, id);
        if (row == null)
        {
            return new WorkshopAdminResult(false, "Item not found.", id);
        }

        if (makePublic)
        {
            if (row.Revision <= 0 || row.ContentSha256.Length == 0 || !PackageExists(row))
            {
                return new WorkshopAdminResult(false, "This item has no package yet; import it first.", id);
            }

            if (row.Banned)
            {
                return new WorkshopAdminResult(false, "This item is banned.", id);
            }
        }

        row.Visibility = makePublic ? WorkshopConstants.VisibilityPublic : WorkshopConstants.VisibilityPrivate;
        db.SaveChanges();
        return new WorkshopAdminResult(true, makePublic ? "The item is public." : "The item is hidden.", id);
    }

    /// <summary>Removes the item, its subscriptions and its files. Refused while an import of the same id runs.</summary>
    public WorkshopAdminResult Delete(ulong id)
    {
        if (!WorkshopImportGuard.TryBegin(id))
        {
            return new WorkshopAdminResult(false, "An import of this item is running; try again when it is done.", id);
        }

        try
        {
            using var db = _db.CreateDbContext();
            var row = FindHosted(db, id);
            if (row == null)
            {
                return new WorkshopAdminResult(false, "Item not found.", id);
            }

            db.WorkshopSubscriptions.RemoveRange(db.WorkshopSubscriptions.Where(s => s.PublishedFileId == id));
            db.WorkshopItems.Remove(row);
            db.SaveChanges();
            var directory = _import.Storage.ItemDirectory(WorkshopConstants.AllowedApp, id);
            WorkshopStorage.TryDelete(directory);
            return Directory.Exists(directory)
                ? new WorkshopAdminResult(true, "Item deleted, but some files could not be removed; they are cleaned at the next import of this id.", id)
                : new WorkshopAdminResult(true, "Item deleted.", id);
        }
        finally
        {
            WorkshopImportGuard.End(id);
        }
    }

    private static WorkshopItemRecord? FindHosted(SteamDbContext db, ulong id) =>
        id == 0 ? null : db.WorkshopItems.SingleOrDefault(r => r.PublishedFileId == id && r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp);

    // ---- conflicts ---------------------------------------------------------------------------------------------
    // The page works on app 570 only: a client row of another app is never touched from here.
    public WorkshopAdminResult DeleteForeignRow(ulong id)
    {
        using (var db = _db.CreateDbContext())
        {
            if (!db.WorkshopItems.AsNoTracking().Any(r => r.PublishedFileId == id && !r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp))
            {
                return new WorkshopAdminResult(false, "No client-registered row with this id.", id);
            }
        }

        return _import.DeleteForeignRow(id)
            ? new WorkshopAdminResult(true, "The client-registered row and its subscriptions were deleted.", id)
            : new WorkshopAdminResult(false, "No client-registered row with this id.", id);
    }

    public WorkshopAdminResult AdoptForeignRow(ulong id) =>
        _import.AdoptForeignRow(id)
            ? new WorkshopAdminResult(true, "Adopted: the row is now hosted and hidden. Import its package, then show it.", id)
            : new WorkshopAdminResult(false, "No client-registered row with this id.", id);

    // ---- steamcmd fetch (one job at a time, in the background) -----------------------------------------------------------
    public WorkshopFetchStatus FetchStatus
    {
        get
        {
            lock (_jobLock)
            {
                return _fetch;
            }
        }
    }

    /// <summary>The status for the page load: a finished result is shown once and then cleared (it would otherwise reappear on every load).</summary>
    public WorkshopFetchStatus TakeFetchStatus()
    {
        lock (_jobLock)
        {
            var current = _fetch;
            if (current.State == "done")
            {
                _fetch = new WorkshopFetchStatus();
            }

            return current;
        }
    }

    /// <summary>Waits for the running fetch job (used by the self-check).</summary>
    internal Task FetchTask
    {
        get
        {
            lock (_jobLock)
            {
                return _fetchTask;
            }
        }
    }

    /// <summary>Starts a fetch. Returns at once: the id is validated here, a second job answers "busy", the rest runs in the background.</summary>
    public WorkshopAdminResult StartFetch(string? idText, string? license, string? sourceNote, bool skipDisallowed = false) =>
        StartFetchCore(idText, license, sourceNote, skipDisallowed, false);

    // ---- suggested scripts (read-only list from the configuration) --------------------------------------------------------
    public IReadOnlyList<WorkshopSuggestion> Suggestions => _suggestions;

    public IReadOnlyList<WorkshopSuggestionState> SuggestionStates() =>
        _suggestions.Count == 0 ? Array.Empty<WorkshopSuggestionState>() : WorkshopSuggestions.Compute(_suggestions, ListHosted(), FetchStatus);

    /// <summary>One click on "Add": only an id of the configured list is accepted; the job fetches with the skip option on and makes the item public when the import succeeded.</summary>
    public WorkshopAdminResult AddSuggestion(string? idText)
    {
        if (!WorkshopSuggestions.TryParseId(idText?.Trim(), out var id) || !_suggestions.Any(s => s.Id == id))
        {
            return new WorkshopAdminResult(false, "This item is not in the suggested list.");
        }

        using (var db = _db.CreateDbContext())
        {
            if (db.WorkshopItems.AsNoTracking().Any(r => r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp && (r.PublishedFileId == id || r.SourceId == id)))
            {
                return new WorkshopAdminResult(false, "This item is already hosted.", id);
            }
        }

        return StartFetchCore(id.ToString(System.Globalization.CultureInfo.InvariantCulture), string.Empty, string.Empty, true, true);
    }

    private WorkshopAdminResult StartFetchCore(string? idText, string? license, string? sourceNote, bool skipDisallowed, bool publishOnSuccess)
    {
        var text = idText?.Trim();
        if (!SteamCmdService.TryParseItemId(text, out var id))
        {
            return new WorkshopAdminResult(false, "The item id must be a number.");
        }

        if (!_steamCmd.IsConfigured)
        {
            // Fail before any network call: the details lookup alone can take seconds.
            return new WorkshopAdminResult(false, "steamcmd is not configured: steamcmd was not found at the configured path.", id);
        }

        var cleanLicense = CleanText(license, MaxLicense, false);
        var cleanNote = CleanText(sourceNote, MaxSourceNote, true);
        lock (_jobLock)
        {
            if (_fetch.State == "running")
            {
                return new WorkshopAdminResult(false, $"Busy: item {_fetch.ItemId} is still being fetched (one job at a time).", id);
            }

            _fetch = new WorkshopFetchStatus { State = "running", ItemId = id, Message = "Running steamcmd...", StartedUtc = DateTime.UtcNow };
            var started = _fetch.StartedUtc;
            _fetchTask = Task.Run(async () =>
            {
                WorkshopFetchStatus done;
                try
                {
                    var (request, metadataNote) = await BuildFetchRequestAsync(id, cleanLicense, cleanNote, skipDisallowed).ConfigureAwait(false);
                    var result = _steamCmd.Fetch(true, WorkshopConstants.AllowedApp, WorkshopConstants.FormatId(id), request, _stopping);
                    var message = DescribeFetch(result);
                    if (publishOnSuccess)
                    {
                        // The admin clicked Add on a suggestion: a successful import is made public here; a failed one publishes nothing.
                        message = result.Success ? PublishSuggested(result, message)
                            : result.Outcome == SteamCmdOutcome.Failed ? "Could not add this item: steamcmd could not download it, try again later."
                            : "Could not add this item: " + message;
                    }

                    done = new WorkshopFetchStatus
                    {
                        State = "done",
                        ItemId = id,
                        Success = result.Success,
                        Outcome = result.Outcome.ToString(),
                        Message = message + (result.Success && metadataNote.Length > 0 ? " " + metadataNote : string.Empty),
                        StartedUtc = started,
                        FinishedUtc = DateTime.UtcNow
                    };
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Workshop fetch of {Id} failed: {Type}", id, ex.GetType().Name);
                    done = new WorkshopFetchStatus
                    {
                        State = "done",
                        ItemId = id,
                        Outcome = nameof(SteamCmdOutcome.Failed),
                        Message = "The fetch failed unexpectedly.",
                        StartedUtc = started,
                        FinishedUtc = DateTime.UtcNow
                    };
                }

                lock (_jobLock)
                {
                    _fetch = done;
                }
            });
        }

        return new WorkshopAdminResult(true, $"Fetching item {id} with steamcmd...", id);
    }

    private string PublishSuggested(SteamCmdFetchResult result, string message)
    {
        var hostedId = result.Import?.PublishedFileId ?? result.PublishedFileId;
        var shown = SetVisibility(hostedId, true);
        var head = message.EndsWith(" It is hidden until you show it.", StringComparison.Ordinal) ? message[..^" It is hidden until you show it.".Length] : message;
        return shown.Success ? head + " It is public now." : head + " It stays hidden: " + shown.Message;
    }

    // The details call is optional (failure means the admin fills the fields by hand later); the preview needs the allowlist.
    // The note says, in plain words, what was not fetched and why.
    private async Task<(WorkshopImportRequest Request, string Note)> BuildFetchRequestAsync(ulong id, string license, string note, bool skipDisallowed)
    {
        var request = new WorkshopImportRequest { PublishedFileId = id, License = license, SourceNote = note, SkipDisallowedFiles = skipDisallowed };
        if (_metadata == null)
        {
            return (request, string.Empty);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        cancellation.CancelAfter(TimeSpan.FromSeconds(30));
        var answer = await _metadata.FetchDetailsAsync(id, cancellation.Token).ConfigureAwait(false);
        var details = answer.Details;
        if (details == null)
        {
            _logger.LogInformation("Workshop metadata for {Id}: {Reason}", id, answer.Reason);
            return (request, "Title and description were not fetched (" + answer.Reason + "); edit them by hand.");
        }

        request.Remote = details;
        request.Title = details.Title;
        request.Description = details.Description;
        request.Tags = details.Tags;
        request.TimeUpdated = details.TimeUpdated;
        var notes = new List<string>();
        if (details.Banned)
        {
            notes.Add("Steam lists this item as banned");
        }

        if (details.PreviewUrl.Length > 0)
        {
            var preview = await _metadata.FetchPreviewAsync(details.PreviewUrl, Limits.MaxPreviewBytes, cancellation.Token).ConfigureAwait(false);
            request.Preview = preview.Bytes;
            if (preview.Bytes == null)
            {
                notes.Add(preview.Reason);
            }
        }

        return (request, notes.Count == 0 ? string.Empty : char.ToUpperInvariant(notes[0][0]) + string.Join("; ", notes)[1..] + ".");
    }

    // ---- manual preview upload ---------------------------------------------------------------------------------------------
    /// <summary>Stores an image the admin uploaded as the item's preview (png/jpeg, same checks as a downloaded one) and locks it against Steam.</summary>
    public WorkshopAdminResult SetPreview(ulong id, byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return new WorkshopAdminResult(false, "Choose an image first.", id);
        }

        if (bytes.Length > Limits.MaxPreviewBytes)
        {
            return new WorkshopAdminResult(false, $"The image is over the {Limits.MaxPreviewBytes / (1024 * 1024)} MB cap.", id);
        }

        var reject = WorkshopImageHeader.Reject(bytes, out var extension);
        if (reject != null)
        {
            return new WorkshopAdminResult(false, "Preview refused: " + reject + ".", id);
        }

        if (!WorkshopImportGuard.TryBegin(id))
        {
            return new WorkshopAdminResult(false, "An import of this item is running, try again when it is done.", id);
        }

        try
        {
            using var db = _db.CreateDbContext();
            var row = FindHosted(db, id);
            if (row == null)
            {
                return new WorkshopAdminResult(false, "Item not found.", id);
            }

            string name;
            try
            {
                name = _import.Storage.WritePreview(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision, bytes, extension);
            }
            catch (WorkshopImportException ex)
            {
                return new WorkshopAdminResult(false, "No change made: " + ex.Message + ".", id);
            }

            row.PreviewFile = name;
            row.MetaLocks |= WorkshopMetaLocks.Preview;
            row.MetaRev++;
            if (row.MetaSource.Length == 0) row.MetaSource = "manual";
            db.SaveChanges();
            return new WorkshopAdminResult(true, "Preview saved. Steam will not replace it unless you overwrite your edits.", id);
        }
        finally
        {
            WorkshopImportGuard.End(id);
        }
    }

    // ---- "Fetch metadata" (admin button): the details call and the preview for one existing row, never automatic ----------------
    /// <summary>Allowed for a row with a Steam id: an aliased row (SourceId set) or an id outside the local alias range; hidden for purely local items.</summary>
    public static bool CanFetchMetadata(ulong id, ulong sourceId) =>
        sourceId != 0 || id < WorkshopConstants.AliasBase || id > WorkshopConstants.AliasMax;

    /// <summary>Starts the metadata fetch in the same single job slot as the steamcmd fetch. Returns at once; the result is the fetch status.</summary>
    public WorkshopAdminResult StartMetadataFetch(ulong id, bool overwriteEdits)
    {
        if (_metadata == null)
        {
            return new WorkshopAdminResult(false, "Fetching metadata is not available on this server.", id);
        }

        ulong lookupId;
        using (var db = _db.CreateDbContext())
        {
            var row = FindHosted(db, id);
            if (row == null)
            {
                return new WorkshopAdminResult(false, "Item not found.", id);
            }

            if (!CanFetchMetadata(row.PublishedFileId, row.SourceId))
            {
                return new WorkshopAdminResult(false, "This item has no Steam id (it is purely local); edit its title and description by hand.", id);
            }

            lookupId = row.SourceId != 0 ? row.SourceId : row.PublishedFileId;
        }

        lock (_jobLock)
        {
            if (_fetch.State == "running")
            {
                return new WorkshopAdminResult(false, $"Busy: item {_fetch.ItemId} is still being fetched (one job at a time).", id);
            }

            _fetch = new WorkshopFetchStatus { State = "running", ItemId = id, Message = "Asking Steam for the item details...", StartedUtc = DateTime.UtcNow };
            var started = _fetch.StartedUtc;
            _fetchTask = Task.Run(async () =>
            {
                WorkshopAdminResult outcome;
                try
                {
                    outcome = await RunMetadataFetchAsync(id, lookupId, overwriteEdits).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Workshop metadata fetch of {Id} failed: {Type}", id, ex.GetType().Name);
                    outcome = new WorkshopAdminResult(false, "The metadata fetch failed unexpectedly.", id);
                }

                lock (_jobLock)
                {
                    _fetch = new WorkshopFetchStatus
                    {
                        State = "done",
                        ItemId = id,
                        Success = outcome.Success,
                        Outcome = outcome.Success ? "Metadata" : "MetadataFailed",
                        Message = outcome.Message,
                        StartedUtc = started,
                        FinishedUtc = DateTime.UtcNow
                    };
                }
            });
        }

        return new WorkshopAdminResult(true, $"Fetching metadata for item {id}...", id);
    }

    private async Task<WorkshopAdminResult> RunMetadataFetchAsync(ulong id, ulong lookupId, bool overwrite)
    {
        // Commit() deletes other revision folders and rewrites the row; the preview write targets the current revision folder.
        // The same guard keeps the two apart (a folder or zip import does not use the steamcmd slot).
        if (!WorkshopImportGuard.TryBegin(id))
        {
            return new WorkshopAdminResult(false, "An import of this item is running, try again when it is done.", id);
        }

        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            var answer = await _metadata!.FetchDetailsAsync(lookupId, cancellation.Token).ConfigureAwait(false);
            if (answer.Details == null)
            {
                _logger.LogInformation("Workshop metadata for {Id}: {Reason}", id, answer.Reason);
                return new WorkshopAdminResult(false, "No metadata: " + answer.Reason + ".", id);
            }

            var details = answer.Details;
            using var db = _db.CreateDbContext();
            var row = FindHosted(db, id);
            if (row == null)
            {
                return new WorkshopAdminResult(false, "Item not found.", id);
            }

            var notes = new List<string>();
            var previewLocked = (row.MetaLocks & WorkshopMetaLocks.Preview) != 0 && !overwrite;
            WorkshopPreviewResult? preview = null;
            if (previewLocked)
            {
                notes.Add("preview kept (uploaded by you)");
            }
            else if (details.PreviewUrl.Length > 0)
            {
                preview = await _metadata.FetchPreviewAsync(details.PreviewUrl, Limits.MaxPreviewBytes, cancellation.Token).ConfigureAwait(false);
                if (preview.Bytes == null) notes.Add(preview.Reason);
            }
            else
            {
                notes.Add("preview skipped: Steam lists none");
            }

            // File first, row second: a missing revision folder fails here and nothing was changed.
            var storedPreview = row.PreviewFile;
            if (preview?.Bytes != null)
            {
                try
                {
                    storedPreview = _import.Storage.WritePreview(WorkshopConstants.AllowedApp, row.PublishedFileId, row.Revision, preview.Bytes, preview.Extension);
                }
                catch (WorkshopImportException ex)
                {
                    return new WorkshopAdminResult(false, "No change made: " + ex.Message + ".", id);
                }
            }

            // The download above can take seconds: an edit the admin made meanwhile must win. The row and its locks are read again
            // right before the write, and only the fields still unlocked are applied.
            using var freshDb = _db.CreateDbContext();
            var fresh = FindHosted(freshDb, id);
            if (fresh == null)
            {
                return new WorkshopAdminResult(false, "Item not found.", id);
            }

            var lockedTitle = (fresh.MetaLocks & WorkshopMetaLocks.Title) != 0 && !overwrite;
            var lockedDescription = (fresh.MetaLocks & WorkshopMetaLocks.Description) != 0 && !overwrite;
            WorkshopImportService.ApplyText(fresh, details.Title, details.Description, fromSteam: true, overwrite, WorkshopConstants.FormatId(lookupId));
            if (details.Tags.Length > 0) fresh.Tags = details.Tags;
            WorkshopImportService.ApplySnapshot(fresh, details, checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            if (details.TimeUpdated != 0) fresh.TimeUpdated = details.TimeUpdated;
            if (preview?.Bytes != null)
            {
                // A new image was really written (even under the same name): the preview is Steam's again, so its lock goes.
                fresh.PreviewFile = storedPreview;
                fresh.MetaLocks &= ~WorkshopMetaLocks.Preview;
            }

            fresh.MetaRev++;
            freshDb.SaveChanges();
            if (lockedTitle) notes.Insert(0, "title kept (edited by you)");
            if (lockedDescription) notes.Insert(lockedTitle ? 1 : 0, "description kept (edited by you)");
            if (details.Banned) notes.Add("Steam lists this item as banned; its visibility here was not changed");
            var text = "Metadata updated from Steam.";
            return new WorkshopAdminResult(true, notes.Count == 0 ? text : text + " " + char.ToUpperInvariant(notes[0][0]) + string.Join("; ", notes)[1..] + ".", id);
        }
        finally
        {
            WorkshopImportGuard.End(id);
        }
    }

    private static string DescribeFetch(SteamCmdFetchResult result) => result.Outcome switch
    {
        SteamCmdOutcome.Imported => $"Fetched item {DescribeId(result.Import?.PublishedFileId ?? result.PublishedFileId, result.Import?.SourceId ?? 0)} as revision {result.Import?.Revision} ({result.Import?.Package?.FileCount ?? 0} files{DescribeDropped(result.Import?.Package)}). It is hidden until you show it.",
        SteamCmdOutcome.Busy => "Busy: another steamcmd job is running.",
        SteamCmdOutcome.DiskSpace => "Disk space: " + result.Message,
        SteamCmdOutcome.TooLarge => "Too large: " + result.Message,
        SteamCmdOutcome.TimedOut => "Timed out: " + result.Message,
        SteamCmdOutcome.NotConfigured => "steamcmd is not configured: " + result.Message,
        SteamCmdOutcome.Conflict => $"Item {result.PublishedFileId}: a client-registered row uses this id. Delete or adopt it in the list below, then fetch again.",
        SteamCmdOutcome.Rejected => "The downloaded content was refused: " + result.Message,
        SteamCmdOutcome.InvalidId or SteamCmdOutcome.NotAllowed => result.Message,
        _ => "Fetch failed: " + result.Message
    };
}
