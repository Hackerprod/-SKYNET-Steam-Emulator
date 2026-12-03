using Microsoft.EntityFrameworkCore;
using SKYNET_server.Models;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    private const int MaxWorkshopTitleLength = 128;
    private const int MaxWorkshopDescriptionLength = 7999;
    private const int MaxWorkshopTagsLength = 1024;
    private const int MaxWorkshopFileNameLength = 259;
    private const int MaxWorkshopMetadataLength = 4096;
    private const int MaxWorkshopUrlLength = 255;

    public List<ApiWorkshopSubscription>? GetWorkshopSubscriptions(string token)
    {
        if (!TryResolveCurrentSessionIdentity(token, out var steamId, out var appId))
        {
            return null;
        }

        return GetWorkshopSubscriptionsLocked(steamId, appId);
    }

    public ApiWorkshopItem? GetWorkshopItem(string token, ulong publishedFileId)
    {
        if (publishedFileId == 0 ||
            !TryResolveCurrentSessionIdentity(token, out _, out var appId))
        {
            return null;
        }

        using var db = _steamDbFactory.CreateDbContext();
        var item = db.WorkshopItems.AsNoTracking().SingleOrDefault(record =>
            record.PublishedFileId == publishedFileId &&
            record.ConsumerAppId == appId);
        return item == null || !IsServable(item, appId) ? null : MapWorkshopItem(item);
    }

    /// <summary>Like <see cref="GetWorkshopItem"/>, but a hosted row answers with the vote-free DTO that carries its package.</summary>
    public object? GetWorkshopItemForClient(string token, ulong publishedFileId)
    {
        if (publishedFileId == 0 || !TryResolveCurrentSessionIdentity(token, out _, out var appId))
        {
            return null;
        }

        using var db = _steamDbFactory.CreateDbContext();
        var item = db.WorkshopItems.AsNoTracking().SingleOrDefault(record => record.PublishedFileId == publishedFileId && record.ConsumerAppId == appId);
        if (item == null || !IsServable(item, appId))
        {
            return null;
        }

        return item.Hosted ? MapClientItem(item, LocalSubscriberCount(db, item.PublishedFileId)) : MapWorkshopItem(item);
    }

    /// <summary>
    /// The one visibility rule for what a client may see of a workshop row. Rows a client registered keep the old rule
    /// (same app); hosted rows are born hidden and are served only while public and not banned.
    /// </summary>
    internal static bool IsServable(WorkshopItemRecord record, uint appId) =>
        record.ConsumerAppId == appId &&
        (!record.Hosted || (record.Visibility == WorkshopConstants.VisibilityPublic && !record.Banned && record.Revision > 0 && record.ContentSha256.Length > 0));

    public ApiWorkshopItem? PutWorkshopItem(string token, ulong publishedFileId, ApiWorkshopItem payload)
    {
        if (publishedFileId == 0 ||
            payload == null ||
            !TryResolveCurrentSessionIdentity(token, out var steamId, out var appId))
        {
            return null;
        }

        using var db = _steamDbFactory.CreateDbContext();
        // Ids the server hands out itself (local range, an import in progress) can never be created or taken by a client.
        if (WorkshopConstants.IsLocalId(publishedFileId) || WorkshopImportGuard.IsImporting(publishedFileId) ||
            IsWorkshopPseudoOwner(steamId))
        {
            return null;
        }

        var record = db.WorkshopItems.SingleOrDefault(item => item.PublishedFileId == publishedFileId);
        // Hosted rows are never touched by a client, whoever owns them (defence in depth next to the owner rule).
        if (record != null &&
            (record.Hosted || record.OwnerSteamId != steamId || record.ConsumerAppId != appId))
        {
            return null;
        }

        var now = checked((uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (record == null)
        {
            record = new WorkshopItemRecord
            {
                PublishedFileId = publishedFileId,
                ConsumerAppId = appId,
                OwnerSteamId = steamId,
                TimeCreated = payload.TimeCreated != 0 ? payload.TimeCreated : now
            };
            db.WorkshopItems.Add(record);
        }

        record.CreatorAppId = payload.CreatorAppId != 0 ? payload.CreatorAppId : appId;
        record.ConsumerAppId = appId;
        record.OwnerSteamId = steamId;
        record.FileType = payload.FileType;
        record.Title = NormalizeWorkshopText(payload.Title, MaxWorkshopTitleLength);
        record.Description = NormalizeWorkshopText(payload.Description, MaxWorkshopDescriptionLength);
        record.Tags = NormalizeWorkshopText(payload.Tags, MaxWorkshopTagsLength);
        record.FileName = NormalizeWorkshopText(payload.FileName, MaxWorkshopFileNameLength);
        record.Metadata = NormalizeWorkshopText(payload.Metadata, MaxWorkshopMetadataLength);
        record.PreviewUrl = NormalizeWorkshopText(payload.PreviewUrl, MaxWorkshopUrlLength);
        record.Visibility = Math.Clamp(payload.Visibility, 0, 3);
        record.Banned = payload.Banned;
        record.AcceptedForUse = payload.AcceptedForUse;
        record.TimeUpdated = payload.TimeUpdated != 0 ? payload.TimeUpdated : now;
        record.FileSize = Math.Max(0, payload.FileSize);
        record.TotalFilesSize = Math.Max(record.FileSize, payload.TotalFilesSize);
        record.VotesUp = payload.VotesUp;
        record.VotesDown = payload.VotesDown;
        record.Score = float.IsFinite(payload.Score) ? Math.Clamp(payload.Score, 0f, 1f) : 0f;
        db.SaveChanges();
        return MapWorkshopItem(record);
    }

    public ApiWorkshopMutationResult SubscribeWorkshopItem(string token, ulong publishedFileId)
    {
        if (publishedFileId == 0 ||
            !TryResolveCurrentSessionIdentity(token, out var steamId, out var appId))
        {
            return new ApiWorkshopMutationResult();
        }

        using var db = _steamDbFactory.CreateDbContext();
        var item = db.WorkshopItems.SingleOrDefault(record =>
            record.PublishedFileId == publishedFileId &&
            record.ConsumerAppId == appId);
        if (item == null || item.Banned || !IsServable(item, appId))
        {
            return new ApiWorkshopMutationResult();
        }

        var subscription = db.WorkshopSubscriptions.SingleOrDefault(record =>
            record.SteamId == steamId &&
            record.AppId == appId &&
            record.PublishedFileId == publishedFileId);
        if (subscription == null)
        {
            subscription = new WorkshopSubscriptionRecord
            {
                SteamId = steamId,
                AppId = appId,
                PublishedFileId = publishedFileId,
                SubscribedAtUtc = DateTime.UtcNow
            };
            db.WorkshopSubscriptions.Add(subscription);
            db.SaveChanges();
        }

        return new ApiWorkshopMutationResult
        {
            Success = true,
            Subscription = MapWorkshopSubscription(subscription, item, item.Hosted ? MapClientItem(item, LocalSubscriberCount(db, item.PublishedFileId)) : null)
        };
    }

    public ApiWorkshopMutationResult UnsubscribeWorkshopItem(string token, ulong publishedFileId)
    {
        if (publishedFileId == 0 ||
            !TryResolveCurrentSessionIdentity(token, out var steamId, out var appId))
        {
            return new ApiWorkshopMutationResult();
        }

        using var db = _steamDbFactory.CreateDbContext();
        var subscription = db.WorkshopSubscriptions.SingleOrDefault(record =>
            record.SteamId == steamId &&
            record.AppId == appId &&
            record.PublishedFileId == publishedFileId);
        if (subscription != null)
        {
            db.WorkshopSubscriptions.Remove(subscription);
            db.SaveChanges();
        }

        return new ApiWorkshopMutationResult { Success = true };
    }

    private List<ApiWorkshopSubscription> GetWorkshopSubscriptionsLocked(ulong steamId, uint appId)
    {
        using var db = _steamDbFactory.CreateDbContext();
        var query =
            from subscription in db.WorkshopSubscriptions.AsNoTracking()
            join item in db.WorkshopItems.AsNoTracking()
                on subscription.PublishedFileId equals item.PublishedFileId
            where subscription.SteamId == steamId &&
                  subscription.AppId == appId &&
                  item.ConsumerAppId == appId
            orderby subscription.SubscribedAtUtc, subscription.PublishedFileId
            select new { Subscription = subscription, Item = item };

        return query
            .AsEnumerable()
            .Where(row => IsServable(row.Item, appId))
            .Select(row => MapWorkshopSubscription(row.Subscription, row.Item, row.Item.Hosted ? MapClientItem(row.Item, LocalSubscriberCount(db, row.Item.PublishedFileId)) : null))
            .ToList();
    }

    private static ApiWorkshopSubscription MapWorkshopSubscription(
        WorkshopSubscriptionRecord subscription,
        WorkshopItemRecord item,
        ApiHostedWorkshopItem? hosted = null) => new()
    {
        PublishedFileId = subscription.PublishedFileId,
        SubscribedAtUtc = subscription.SubscribedAtUtc,
        DisabledLocally = subscription.DisabledLocally,
        Item = MapWorkshopItem(item),
        Hosted = hosted
    };

    private static ApiWorkshopItem MapWorkshopItem(WorkshopItemRecord record) => new()
    {
        PublishedFileId = record.PublishedFileId,
        CreatorAppId = record.CreatorAppId,
        ConsumerAppId = record.ConsumerAppId,
        OwnerSteamId = record.OwnerSteamId,
        FileType = record.FileType,
        Title = record.Title,
        Description = record.Description,
        Tags = record.Tags,
        FileName = record.FileName,
        Metadata = record.Metadata,
        PreviewUrl = record.PreviewUrl,
        Visibility = record.Visibility,
        Banned = record.Banned,
        AcceptedForUse = record.AcceptedForUse,
        TimeCreated = record.TimeCreated,
        TimeUpdated = record.TimeUpdated,
        FileSize = record.FileSize,
        TotalFilesSize = record.TotalFilesSize,
        VotesUp = record.VotesUp,
        VotesDown = record.VotesDown,
        Score = record.Score
    };

    private static string NormalizeWorkshopText(string? value, int maxLength)
    {
        var normalized = (value ?? string.Empty).Replace("\0", string.Empty).Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }
}

public sealed partial class SteamApiStateService
{
    internal static bool IsWorkshopPseudoOwner(ulong steamId) => steamId == WorkshopConstants.PseudoOwnerSteamId;

    /// <summary>
    /// Makes sure the hidden owner of hosted items exists as a user (so persona lookups of the item owner resolve) and returns its id.
    /// It has no web account, cannot open a session and is left out of every social list.
    /// </summary>
    public ulong EnsureWorkshopPseudoOwner()
    {
        lock (_sync)
        {
            if (!_state.Users.ContainsKey(WorkshopConstants.PseudoOwnerSteamId))
            {
                var user = CreateUserLocked(
                    WorkshopConstants.PseudoOwnerSteamId,
                    WorkshopConstants.PseudoOwnerAccountId,
                    WorkshopConstants.AllowedApp,
                    WorkshopConstants.PseudoOwnerName);
                user.PersonaState = 0;
            }

            return WorkshopConstants.PseudoOwnerSteamId;
        }
    }
}
