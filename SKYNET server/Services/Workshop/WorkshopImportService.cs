using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;

namespace SKYNET_server.Services.Workshop;

public sealed class WorkshopImportRequest
{
    public uint AppId { get; set; } = WorkshopConstants.AllowedApp;
    /// <summary>The original Steam id, or 0 to allocate one in the local range.</summary>
    public ulong PublishedFileId { get; set; }
    public string Kind { get; set; } = WorkshopConstants.KindBotScript;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Tags { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    public string SourceNote { get; set; } = string.Empty;
    public uint TimeUpdated { get; set; }
    /// <summary>Optional preview image bytes (png or jpeg, validated by magic bytes and size).</summary>
    public byte[]? Preview { get; set; }
    /// <summary>Admin option, default off: drop entries whose file type is not allowed instead of refusing the whole import.</summary>
    public bool SkipDisallowedFiles { get; set; }
    /// <summary>Set when Title/Description/Tags/Preview come from Steam's details answer: the row records the source, the counters and the time.</summary>
    public WorkshopRemoteDetails? Remote { get; set; }
    /// <summary>Admin option for one call: text and preview the admin edited may be replaced (the lock bits of the fields written are cleared).</summary>
    public bool OverwriteEdits { get; set; }
}

public enum WorkshopImportStatus { Imported, Conflict, Invalid, NotAllowed }

public sealed class WorkshopImportResult
{
    public WorkshopImportStatus Status { get; init; }
    public string Message { get; init; } = string.Empty;
    public ulong PublishedFileId { get; init; }
    public int Revision { get; init; }
    /// <summary>The Steam id when the item is hosted under a local alias (<see cref="PublishedFileId"/> is the alias); 0 otherwise.</summary>
    public ulong SourceId { get; init; }
    public WorkshopPackageResult? Package { get; init; }
    public bool Success => Status == WorkshopImportStatus.Imported;
}

/// <summary>
/// One import path for folder, zip and steamcmd output: stage, validate and package, then commit the files and the
/// database row together. A failed import leaves the previous revision serving.
/// </summary>
public sealed class WorkshopImportService
{
    private readonly IDbContextFactory<SteamDbContext> _db;
    private readonly WorkshopStorage _storage;
    private readonly Func<ulong> _ownerProvider;
    private readonly WorkshopLimits _limits;
    private readonly ILogger _logger;
    private readonly object _gate = new();

    public WorkshopImportService(
        IDbContextFactory<SteamDbContext> db,
        WorkshopStorage storage,
        Func<ulong> ownerProvider,
        WorkshopLimits? limits = null,
        ILogger? logger = null)
    {
        _db = db;
        _storage = storage;
        _ownerProvider = ownerProvider;
        _limits = limits ?? WorkshopLimits.Default;
        _logger = logger ?? NullLogger.Instance;
    }

    public WorkshopStorage Storage => _storage;

    public WorkshopImportResult ImportFolder(string folderPath, WorkshopImportRequest request, string source = "folder")
    {
        try
        {
            using var src = new WorkshopFolderSource(folderPath);
            return Import(src, request, source);
        }
        catch (WorkshopImportException ex)
        {
            return Refused(ex.Message, request.PublishedFileId);
        }
    }

    public WorkshopImportResult ImportZip(string zipPath, WorkshopImportRequest request)
    {
        try
        {
            using var src = new WorkshopZipSource(zipPath, _limits);
            return Import(src, request, "zip");
        }
        catch (WorkshopImportException ex)
        {
            return Refused(ex.Message, request.PublishedFileId);
        }
    }

    public WorkshopImportResult Import(IWorkshopSource source, WorkshopImportRequest request, string sourceName)
    {
        if (request.AppId != WorkshopConstants.AllowedApp)
        {
            return new WorkshopImportResult { Status = WorkshopImportStatus.NotAllowed, Message = "only app 570 is supported", PublishedFileId = request.PublishedFileId };
        }

        if (request.PublishedFileId > long.MaxValue)
        {
            return Refused("the item id is out of range", request.PublishedFileId);
        }

        if (!string.Equals(request.Kind, WorkshopConstants.KindBotScript, StringComparison.Ordinal))
        {
            return Refused("only the bot script kind is supported", request.PublishedFileId);
        }

        lock (_gate)
        {
            ulong id;
            ulong sourceId = 0;
            try
            {
                if (request.PublishedFileId == 0)
                {
                    id = AllocateLocalId();
                }
                else if (request.PublishedFileId >= WorkshopConstants.AliasThreshold)
                {
                    // The game cannot resolve ids at or above 2^31: host under a local alias, remember the Steam id.
                    sourceId = request.PublishedFileId;
                    id = ResolveAlias(sourceId);
                }
                else
                {
                    id = request.PublishedFileId;
                }
            }
            catch (InvalidOperationException ex)
            {
                return Refused(ex.Message, 0);
            }

            if (!WorkshopImportGuard.TryBegin(id))
            {
                return Refused("an import of this id is already running", id);
            }

            string? staging = null;
            try
            {
                int expectedRevision;
                var previousPreview = string.Empty;
                var previousRevision = 0;
                var previousLocks = 0;
                using (var db = _db.CreateDbContext())
                {
                    var existing = db.WorkshopItems.AsNoTracking().SingleOrDefault(r => r.PublishedFileId == id);
                    if (existing != null && !existing.Hosted)
                    {
                        return Conflict(id);
                    }

                    if (existing == null)
                    {
                        // No row means nothing is served from this id: files left by a delete that could not remove them are stale.
                        WorkshopStorage.TryDelete(_storage.ItemDirectory(WorkshopConstants.AllowedApp, id));
                    }

                    expectedRevision = (existing?.Revision ?? 0) + 1;
                    previousPreview = existing?.PreviewFile ?? string.Empty;
                    previousRevision = existing?.Revision ?? 0;
                    previousLocks = existing?.MetaLocks ?? 0;
                }

                staging = _storage.NewStagingDirectory();
                var package = WorkshopPackager.Build(source, request.Kind, staging, expectedRevision, _limits, request.SkipDisallowedFiles);
                var previewLocked = (previousLocks & WorkshopMetaLocks.Preview) != 0 && !request.OverwriteEdits;
                var newPreview = !previewLocked && request.Preview is { Length: > 0 };
                var previewFile = WritePreview(request, staging, id, previousRevision, previousPreview, previewLocked);
                var committed = Commit(id, sourceId, request, sourceName, package, previewFile, newPreview, staging, expectedRevision);
                if (committed != null)
                {
                    return committed;
                }

                staging = null; // moved into place
                var finalDirectory = _storage.RevisionDirectory(WorkshopConstants.AllowedApp, id, expectedRevision);
                package.PackagePath = Path.Combine(finalDirectory, "package.zip");
                package.ManifestPath = Path.Combine(finalDirectory, "manifest.json");
                _logger.LogInformation("Workshop item {Id} imported as revision {Revision} ({Files} files, {Bytes} bytes, source {Source})",
                    id, expectedRevision, package.FileCount, package.PackageSize, sourceName);
                return new WorkshopImportResult
                {
                    Status = WorkshopImportStatus.Imported,
                    Message = "imported",
                    PublishedFileId = id,
                    SourceId = sourceId,
                    Revision = expectedRevision,
                    Package = package
                };
            }
            catch (WorkshopImportException ex)
            {
                return Refused(ex.Message, id);
            }
            finally
            {
                if (staging != null)
                {
                    WorkshopStorage.TryDelete(staging);
                }

                WorkshopImportGuard.End(id);
            }
        }
    }

    // Returns a refusal result, or null when committed (the staging folder was moved into its revision folder).
    private WorkshopImportResult? Commit(ulong id, ulong sourceId, WorkshopImportRequest request, string sourceName, WorkshopPackageResult package, string previewFile, bool newPreview, string staging, int expectedRevision)
    {
        var owner = _ownerProvider();
        var revisionDirectory = _storage.RevisionDirectory(WorkshopConstants.AllowedApp, id, expectedRevision);
        using var db = _db.CreateDbContext();
        using var transaction = db.Database.BeginTransaction();
        var row = db.WorkshopItems.SingleOrDefault(r => r.PublishedFileId == id);
        if (row != null && !row.Hosted)
        {
            return Conflict(id);
        }

        if ((row?.Revision ?? 0) + 1 != expectedRevision)
        {
            throw new WorkshopImportException("the item changed during the import, try again");
        }

        var now = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (row == null)
        {
            row = new WorkshopItemRecord
            {
                PublishedFileId = id,
                CreatorAppId = WorkshopConstants.AllowedApp,
                ConsumerAppId = WorkshopConstants.AllowedApp,
                OwnerSteamId = owner,
                FileType = 0,
                Visibility = WorkshopConstants.VisibilityPrivate, // born hidden (licence gate)
                AcceptedForUse = true,
                TimeCreated = now,
                Hosted = true
            };
            db.WorkshopItems.Add(row);
        }

        row.Kind = request.Kind;
        row.Revision = expectedRevision;
        row.ContentSha256 = package.PackageSha256;
        row.FileCount = package.FileCount;
        row.FileSize = package.PackageSize;
        row.TotalFilesSize = package.TotalSize;
        row.FileName = "package.zip";
        row.PreviewFile = previewFile;
        row.Source = sourceName;
        row.SourceId = sourceId;
        row.TimeUpdated = request.TimeUpdated != 0 ? request.TimeUpdated : now;
        row.OwnerSteamId = owner;
        row.VotesUp = 0;
        row.VotesDown = 0;
        row.Score = 0;
        ApplyText(row, request.Title, request.Description, request.Remote != null, request.OverwriteEdits, WorkshopConstants.FormatId(sourceId != 0 ? sourceId : id));
        if (newPreview)
        {
            row.MetaLocks &= ~WorkshopMetaLocks.Preview; // only the admin's own upload sets this lock; here it was either unlocked or overwritten
        }

        var tags = WorkshopMetaText.Sanitize(request.Tags, WorkshopMetaText.TagsBytes, false);
        if (tags.Length > 0 || row.Tags.Length == 0) row.Tags = tags.Length > 0 ? tags : WorkshopConstants.KindBotScript;
        if (request.Remote != null)
        {
            ApplySnapshot(row, request.Remote, now);
        }

        row.MetaRev++;
        if (request.License.Length > 0) row.License = Limit(request.License, 512);
        if (request.SourceNote.Length > 0) row.SourceNote = Limit(request.SourceNote, 2000);

        var itemDirectory = Path.GetDirectoryName(revisionDirectory)!;
        Directory.CreateDirectory(itemDirectory);
        WorkshopStorage.TryDelete(revisionDirectory); // leftover of a crashed import (the database never referenced it)
        Directory.Move(staging, revisionDirectory);
        try
        {
            db.SaveChanges();
            transaction.Commit();
        }
        catch
        {
            WorkshopStorage.TryDelete(revisionDirectory);
            throw;
        }

        // Only the latest revision is kept.
        foreach (var other in Directory.EnumerateDirectories(itemDirectory, "r*"))
        {
            if (!string.Equals(Path.GetFullPath(other), revisionDirectory, StringComparison.OrdinalIgnoreCase))
            {
                WorkshopStorage.TryDelete(other);
            }
        }

        return null;
    }

    // A new preview is validated (header, dimensions) and stored; without one the previous revision's preview is carried over,
    // so a re-import never drops an image the item already had.
    private string WritePreview(WorkshopImportRequest request, string staging, ulong id, int previousRevision, string previousPreview, bool previewLocked)
    {
        var preview = previewLocked ? null : request.Preview;
        if (preview == null || preview.Length == 0)
        {
            return CarryOverPreview(staging, id, previousRevision, previousPreview);
        }

        if (preview.Length > _limits.MaxPreviewBytes)
        {
            throw new WorkshopImportException("preview image too large");
        }

        var reject = WorkshopImageHeader.Reject(preview, out var extension);
        if (reject != null)
        {
            throw new WorkshopImportException("preview refused: " + reject);
        }

        var name = "preview." + extension;
        File.WriteAllBytes(Path.Combine(staging, name), preview);
        return name;
    }

    private string CarryOverPreview(string staging, ulong id, int previousRevision, string previousPreview)
    {
        if (previousRevision <= 0 || (previousPreview != "preview.png" && previousPreview != "preview.jpg"))
        {
            return string.Empty;
        }

        try
        {
            var source = Path.Combine(_storage.RevisionDirectory(WorkshopConstants.AllowedApp, id, previousRevision), previousPreview);
            var info = new FileInfo(source);
            if (!info.Exists || info.Length == 0 || info.Length > _limits.MaxPreviewBytes)
            {
                return string.Empty;
            }

            File.Copy(source, Path.Combine(staging, previousPreview), overwrite: true);
            return previousPreview;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Precedence for the two texts: a field the admin edited (lock bit) stays unless this call overwrites edits; Steam text fills the
    /// rest; a placeholder title is the last resort. Text that is not from Steam was typed by the admin: it is itself an edit and sets the lock.
    /// </summary>
    internal static void ApplyText(WorkshopItemRecord row, string? rawTitle, string? rawDescription, bool fromSteam, bool overwrite, string placeholderId)
    {
        var title = WorkshopMetaText.Sanitize(rawTitle, WorkshopMetaText.TitleBytes, false);
        if (title.Length > 0 && ((row.MetaLocks & WorkshopMetaLocks.Title) == 0 || overwrite))
        {
            row.Title = title;
            row.MetaLocks = fromSteam ? row.MetaLocks & ~WorkshopMetaLocks.Title : row.MetaLocks | WorkshopMetaLocks.Title;
        }
        else if (row.Title.Length == 0)
        {
            row.Title = "Workshop item " + placeholderId;
        }

        var description = WorkshopMetaText.Sanitize(rawDescription, WorkshopMetaText.DescriptionBytes, true);
        if (description.Length > 0 && ((row.MetaLocks & WorkshopMetaLocks.Description) == 0 || overwrite))
        {
            row.Description = description;
            row.MetaLocks = fromSteam ? row.MetaLocks & ~WorkshopMetaLocks.Description : row.MetaLocks | WorkshopMetaLocks.Description;
        }

        if (!fromSteam && row.MetaSource.Length == 0 && (title.Length > 0 || description.Length > 0))
        {
            row.MetaSource = "manual";
        }
    }

    internal static void ApplySnapshot(WorkshopItemRecord row, WorkshopRemoteDetails remote, uint now)
    {
        row.MetaSource = "steam";
        row.SteamSubscriptions = remote.Subscriptions;
        row.SteamFavorited = remote.Favorited;
        row.SteamViews = remote.Views;
        row.SteamSnapshotAt = now;
        row.SteamCreatorId = remote.CreatorSteamId;
        row.SteamFileSize = remote.FileSize;
        if (remote.TimeCreated != 0) row.TimeCreated = remote.TimeCreated;
    }

    /// <summary>Content without a Steam id gets the next free id of the alias range too (the game only resolves ids below 2^31).</summary>
    private ulong AllocateLocalId()
    {
        using var db = _db.CreateDbContext();
        return NextAliasId(db);
    }

    private static ulong NextAliasId(SteamDbContext db)
    {
        var highest = db.WorkshopItems.AsNoTracking()
            .Where(r => r.PublishedFileId >= WorkshopConstants.AliasBase && r.PublishedFileId <= WorkshopConstants.AliasMax)
            .Select(r => r.PublishedFileId)
            .AsEnumerable()
            .DefaultIfEmpty(WorkshopConstants.AliasBase - 1)
            .Max();
        if (highest >= WorkshopConstants.AliasMax)
        {
            throw new InvalidOperationException("the alias id range (2000000001..2147483647) is exhausted; delete hosted items to free ids");
        }

        return highest + 1;
    }

    /// <summary>
    /// The alias of a Steam id at or above 2^31: the hosted row that already records it, else max(rows in the alias range) + 1.
    /// The alias of a deleted item can be reused when it was the highest one (nothing refers to it any more: its subscriptions went with it).
    /// </summary>
    private ulong ResolveAlias(ulong sourceId)
    {
        using var db = _db.CreateDbContext();
        var known = db.WorkshopItems.AsNoTracking()
            .Where(r => r.Hosted && r.SourceId == sourceId)
            .Select(r => r.PublishedFileId)
            .AsEnumerable()
            .DefaultIfEmpty(0UL)
            .Min();
        if (known != 0)
        {
            return known;
        }

        return NextAliasId(db);
    }

    /// <summary>Admin action: delete a row a client registered at this id (and its subscriptions) so an import can use the id.</summary>
    public bool DeleteForeignRow(ulong id)
    {
        using var db = _db.CreateDbContext();
        var row = db.WorkshopItems.SingleOrDefault(r => r.PublishedFileId == id);
        if (row == null || row.Hosted || row.ConsumerAppId != WorkshopConstants.AllowedApp)
        {
            return false;
        }

        db.WorkshopSubscriptions.RemoveRange(db.WorkshopSubscriptions.Where(s => s.PublishedFileId == id));
        db.WorkshopItems.Remove(row);
        db.SaveChanges();
        return true;
    }

    /// <summary>Admin action: the client-registered row becomes hosted, owned by the pseudo user and hidden; subscriptions stay.</summary>
    public bool AdoptForeignRow(ulong id)
    {
        using var db = _db.CreateDbContext();
        var row = db.WorkshopItems.SingleOrDefault(r => r.PublishedFileId == id);
        if (row == null || row.Hosted || row.ConsumerAppId != WorkshopConstants.AllowedApp)
        {
            return false;
        }

        row.Hosted = true;
        row.Kind = WorkshopConstants.KindBotScript;
        row.Revision = 0;
        row.OwnerSteamId = _ownerProvider();
        row.Visibility = WorkshopConstants.VisibilityPrivate;
        row.VotesUp = 0;
        row.VotesDown = 0;
        row.Score = 0;
        db.SaveChanges();
        return true;
    }

    private static WorkshopImportResult Conflict(ulong id) => new()
    {
        Status = WorkshopImportStatus.Conflict,
        PublishedFileId = id,
        Message = "a row registered by a client already exists at this id; delete it or adopt it first (nothing was changed)"
    };

    private static WorkshopImportResult Refused(string message, ulong id) =>
        new() { Status = WorkshopImportStatus.Invalid, Message = message, PublishedFileId = id };

    private static string Limit(string value, int max)
    {
        var clean = value.Replace("\0", string.Empty).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
