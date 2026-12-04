using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Models;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

public enum WorkshopAccess { Ok, Unauthorized, Forbidden }

public enum WorkshopQueryMode { All, Subscribed, Favorited, Published, Ids }

/// <summary>Already validated parameters of <c>GET api/workshop/query</c>.</summary>
public sealed class WorkshopClientQuery
{
    public WorkshopQueryMode Mode { get; set; } = WorkshopQueryMode.All;
    public uint AppId { get; set; } = WorkshopConstants.AllowedApp;
    public string Kind { get; set; } = WorkshopConstants.KindBotScript;
    public int MatchingType { get; set; } = -1;
    public int Sort { get; set; } = 10;
    public int UserSort { get; set; } = 4;
    public string Search { get; set; } = string.Empty;
    public List<string> RequiredTags { get; set; } = new();
    public bool TagsAny { get; set; }
    public List<string> ExcludedTags { get; set; } = new();
    public List<ulong> Ids { get; set; } = new();
    public uint UpdatedFrom { get; set; }
    public uint UpdatedTo { get; set; }
    public ulong? AccountId { get; set; }
    public int Offset { get; set; }
    public int PageSize { get; set; } = WorkshopQueryLimits.PageSize;
    public bool TotalOnly { get; set; }
}

public static class WorkshopQueryLimits
{
    public const int PageSize = 50;
    public const int MaxIds = 4096;
    public const int MaxTags = 32;
    public const int MaxTextLength = 128;
    public const int MaxOffset = 1_000_000;
    public const string BotScriptTag = "Bot Script";

    /// <summary>EUGCMatchingUGCType values that mean "items": -1 all, 0 Items, 1 Items_Mtx, 2 Items_ReadyToUse, 10 UsableInGame.</summary>
    public static bool IsItemMatchingType(int type) => type is -1 or 0 or 1 or 2 or 10;
}

public sealed partial class SteamApiStateService
{
    private const ulong SteamIdBase = 76561197960265728UL;

    /// <summary>
    /// Who may use the client-facing workshop endpoints: a game client session of app 570. Dedicated-server, web, launcher and probe
    /// sessions and the pseudo owner are refused.
    /// </summary>
    public WorkshopAccess ResolveWorkshopClient(string token, out ulong steamId, out uint appId)
    {
        steamId = 0;
        appId = 0;
        lock (_sync)
        {
            if (!TryGetSession(token, out var session) || session.SteamId == 0)
            {
                return WorkshopAccess.Unauthorized;
            }

            if (!string.Equals(session.ProcessRole, "client", StringComparison.Ordinal) || session.WebSession ||
                session.AppId != WorkshopConstants.AllowedApp || IsWorkshopPseudoOwner(session.SteamId))
            {
                return WorkshopAccess.Forbidden;
            }

            steamId = session.SteamId;
            appId = session.AppId;
            return WorkshopAccess.Ok;
        }
    }

    /// <summary>The row of a servable HOSTED item for the package/preview endpoints (copy, no tracking), or null.</summary>
    public WorkshopItemRecord? GetServableHostedRow(ulong publishedFileId)
    {
        if (publishedFileId == 0)
        {
            return null;
        }

        using var db = _steamDbFactory.CreateDbContext();
        var row = db.WorkshopItems.AsNoTracking().SingleOrDefault(r => r.PublishedFileId == publishedFileId);
        return row != null && row.Hosted && IsServable(row, WorkshopConstants.AllowedApp) && string.Equals(row.Kind, WorkshopConstants.KindBotScript, StringComparison.Ordinal) ? row : null;
    }

    public ApiWorkshopQueryResult QueryWorkshop(ulong steamId, WorkshopClientQuery q)
    {
        var result = new ApiWorkshopQueryResult();
        if (q.AppId != WorkshopConstants.AllowedApp || !WorkshopQueryLimits.IsItemMatchingType(q.MatchingType) ||
            q.Mode == WorkshopQueryMode.Favorited)
        {
            return result;
        }

        using var db = _steamDbFactory.CreateDbContext();
        var counts = db.WorkshopSubscriptions.AsNoTracking()
            .Where(s => s.AppId == WorkshopConstants.AllowedApp)
            .GroupBy(s => s.PublishedFileId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionary(g => g.Id, g => g.Count);
        int Subs(WorkshopItemRecord r) => counts.TryGetValue(r.PublishedFileId, out var c) ? c : 0;

        List<(WorkshopItemRecord Row, DateTime SubscribedAt)> candidates;
        switch (q.Mode)
        {
            case WorkshopQueryMode.All:
                if (!string.Equals(q.Kind, WorkshopConstants.KindBotScript, StringComparison.Ordinal))
                {
                    return result;
                }

                candidates = db.WorkshopItems.AsNoTracking()
                    .Where(r => r.Hosted && r.ConsumerAppId == WorkshopConstants.AllowedApp && r.Visibility == WorkshopConstants.VisibilityPublic && !r.Banned && r.Kind == WorkshopConstants.KindBotScript)
                    .AsEnumerable().Where(r => IsServable(r, q.AppId)).Select(r => (r, default(DateTime))).ToList();
                break;

            case WorkshopQueryMode.Subscribed:
            {
                if (!AccountMatches(steamId, q.AccountId)) return result;
                var rows =
                    from s in db.WorkshopSubscriptions.AsNoTracking()
                    join i in db.WorkshopItems.AsNoTracking() on s.PublishedFileId equals i.PublishedFileId
                    where s.SteamId == steamId && s.AppId == WorkshopConstants.AllowedApp && i.ConsumerAppId == WorkshopConstants.AllowedApp
                    select new { i, s.SubscribedAtUtc };
                candidates = rows.AsEnumerable().Where(x => IsServable(x.i, q.AppId) && !x.i.Banned).Select(x => (x.i, x.SubscribedAtUtc)).ToList();
                break;
            }

            case WorkshopQueryMode.Published:
                if (!AccountMatches(steamId, q.AccountId)) return result;
                candidates = db.WorkshopItems.AsNoTracking()
                    .Where(r => !r.Hosted && r.OwnerSteamId == steamId && r.ConsumerAppId == WorkshopConstants.AllowedApp)
                    .AsEnumerable().Where(r => IsServable(r, q.AppId) && !r.Banned).Select(r => (r, default(DateTime))).ToList();
                break;

            case WorkshopQueryMode.Ids:
            {
                var ids = q.Ids.Distinct().Take(WorkshopQueryLimits.MaxIds).ToList();
                var found = new Dictionary<ulong, WorkshopItemRecord>();
                foreach (var chunk in ids.Chunk(400))
                {
                    foreach (var r in db.WorkshopItems.AsNoTracking().Where(r => chunk.Contains(r.PublishedFileId)))
                    {
                        found[r.PublishedFileId] = r;
                    }
                }

                var mine = db.WorkshopSubscriptions.AsNoTracking().Where(s => s.SteamId == steamId && s.AppId == WorkshopConstants.AllowedApp)
                    .Select(s => s.PublishedFileId).ToHashSet();
                candidates = new();
                foreach (var id in ids)
                {
                    if (found.TryGetValue(id, out var r) && IsServable(r, q.AppId) && !r.Banned &&
                        (r.Hosted || r.OwnerSteamId == steamId || mine.Contains(id)))
                    {
                        candidates.Add((r, default));
                    }
                }

                break;
            }

            default:
                return result;
        }

        if (q.Mode != WorkshopQueryMode.Ids)
        {
            candidates = candidates.Where(c => MatchesFilters(c.Row, q)).ToList();
            candidates = SortCandidates(candidates, q, Subs);
        }

        result.Total = candidates.Count;
        if (!q.TotalOnly)
        {
            var offset = Math.Clamp(q.Offset, 0, WorkshopQueryLimits.MaxOffset);
            var size = Math.Clamp(q.PageSize, 1, WorkshopQueryLimits.PageSize);
            result.Items = candidates.Skip(offset).Take(size).Select(c => MapClientItem(c.Row, Subs(c.Row))).ToList();
            var next = offset + result.Items.Count;
            result.NextCursor = next < candidates.Count ? EncodeWorkshopCursor(next) : string.Empty;
        }

        return result;
    }

    private static bool AccountMatches(ulong steamId, ulong? accountId) =>
        accountId == null || accountId.Value == steamId - SteamIdBase;

    public static string EncodeWorkshopCursor(int offset) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(offset.ToString(CultureInfo.InvariantCulture)));

    public static bool TryDecodeWorkshopCursor(string text, out int offset)
    {
        offset = 0;
        try
        {
            var bytes = Convert.FromBase64String(text);
            return bytes.Length is > 0 and <= 9 && int.TryParse(Encoding.ASCII.GetString(bytes), NumberStyles.None, CultureInfo.InvariantCulture, out offset)
                && offset <= WorkshopQueryLimits.MaxOffset;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Tag list of a row: its stored comma separated tags, the internal kind marker dropped, "Bot Script" added for hosted bot scripts.</summary>
    internal static List<string> WorkshopTagList(WorkshopItemRecord record)
    {
        var list = new List<string>();
        foreach (var raw in record.Tags.Split(','))
        {
            var tag = raw.Trim();
            if (tag.Length == 0 || tag.Length > 64 || tag.Equals(WorkshopConstants.KindBotScript, StringComparison.OrdinalIgnoreCase) ||
                list.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(tag);
        }

        if (record.Hosted && record.Kind == WorkshopConstants.KindBotScript && !list.Contains(WorkshopQueryLimits.BotScriptTag, StringComparer.OrdinalIgnoreCase))
        {
            list.Insert(0, WorkshopQueryLimits.BotScriptTag);
        }

        return list;
    }

    private static bool MatchesFilters(WorkshopItemRecord row, WorkshopClientQuery q)
    {
        var tags = WorkshopTagList(row);
        if (q.RequiredTags.Count > 0)
        {
            bool Has(string t) => tags.Contains(t, StringComparer.OrdinalIgnoreCase);
            if (q.TagsAny ? !q.RequiredTags.Any(Has) : !q.RequiredTags.All(Has))
            {
                return false;
            }
        }

        if (q.ExcludedTags.Any(t => tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (q.UpdatedFrom != 0 && row.TimeUpdated < q.UpdatedFrom) return false;
        if (q.UpdatedTo != 0 && row.TimeUpdated > q.UpdatedTo) return false;

        // Plain substring match in memory: the text is never part of a SQL pattern, so % and _ are ordinary characters.
        if (q.Search.Length > 0 &&
            !(row.Title.Contains(q.Search, StringComparison.OrdinalIgnoreCase) ||
              row.Description.Contains(q.Search, StringComparison.OrdinalIgnoreCase) ||
              tags.Any(t => t.Contains(q.Search, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Single place where the Steam snapshot of a hosted row is read: the counters an admin fetch stored (0 when there was none; the
    /// game then sees the local subscriber count for stat 0), the update time Steam reported, and when the snapshot was taken.
    /// </summary>
    private static (long Subscriptions, long Favorited, long Views, uint SteamTimeUpdated, uint SnapshotAt) SteamSnapshot(WorkshopItemRecord row) =>
        (Math.Max(0, row.SteamSubscriptions), Math.Max(0, row.SteamFavorited), Math.Max(0, row.SteamViews),
         row.MetaSource == "steam" ? row.TimeUpdated : 0u, (uint)Math.Clamp(row.SteamSnapshotAt, 0, uint.MaxValue));

    private static List<(WorkshopItemRecord Row, DateTime SubscribedAt)> SortCandidates(
        List<(WorkshopItemRecord Row, DateTime SubscribedAt)> items, WorkshopClientQuery q, Func<WorkshopItemRecord, int> subs)
    {
        // Served order: Steam votes up desc (0 when unknown), last update desc, title (ordinal ignore case), id.
        IOrderedEnumerable<(WorkshopItemRecord Row, DateTime SubscribedAt)> Served(IEnumerable<(WorkshopItemRecord Row, DateTime SubscribedAt)> source) =>
            source.OrderByDescending(x => x.Row.VotesUp).ThenByDescending(x => x.Row.TimeUpdated).ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId);
        IOrderedEnumerable<(WorkshopItemRecord Row, DateTime SubscribedAt)> Tail(IOrderedEnumerable<(WorkshopItemRecord Row, DateTime SubscribedAt)> ordered) =>
            ordered.ThenByDescending(x => x.Row.VotesUp).ThenByDescending(x => x.Row.TimeUpdated).ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId);
        long Steam(WorkshopItemRecord r) => SteamSnapshot(r).Subscriptions;

        switch (q.Mode)
        {
            case WorkshopQueryMode.Subscribed:
                return q.UserSort switch
                {
                    2 => items.OrderBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId).ToList(),
                    3 => items.OrderByDescending(x => x.Row.TimeUpdated).ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId).ToList(),
                    // 4 SubscriptionDateDesc and every other value: the ascending snapshot order inverted.
                    _ => items.OrderByDescending(x => x.SubscribedAt).ThenByDescending(x => x.Row.PublishedFileId).ToList()
                };
            case WorkshopQueryMode.Published:
                return q.UserSort == 2
                    ? items.OrderBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId).ToList()
                    : items.OrderByDescending(x => x.Row.TimeUpdated).ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId).ToList();
        }

        return q.Sort switch
        {
            // 12 RankedByTotalUniqueSubscriptions: Steam subscriptions snapshot, then the local count.
            12 => Tail(items.OrderByDescending(x => Steam(x.Row)).ThenByDescending(x => subs(x.Row))).ToList(),
            // 1 RankedByPublicationDate
            1 => Tail(items.OrderByDescending(x => x.Row.TimeCreated)).ToList(),
            // 19 RankedByLastUpdatedDate
            19 => items.OrderByDescending(x => x.Row.TimeUpdated).ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Row.PublishedFileId).ToList(),
            // 9 RankedByTotalVotesAsc
            9 => Tail(items.OrderBy(x => x.Row.VotesUp)).ToList(),
            // 11 RankedByTextSearch (the text already filtered), 3/13..18 trend and playtime types and anything unknown
            // 0 RankedByVote, 10 RankedByVotesUp (the default)
            0 or 10 => Served(items).ToList(),
            // 11 RankedByTextSearch (the text already filtered), trend and playtime types and anything unknown
            _ => Tail(items.OrderByDescending(x => Steam(x.Row)).ThenByDescending(x => subs(x.Row))).ToList()
        };
    }

    internal static ApiHostedWorkshopItem MapClientItem(WorkshopItemRecord r, int localSubscribers)
    {
        var snapshot = SteamSnapshot(r);
        var tagList = WorkshopTagList(r);
        var stat0 = snapshot.Subscriptions > 0 ? snapshot.Subscriptions : localSubscribers;
        var stats = new Dictionary<string, long>();
        for (var i = 0; i <= 12; i++)
        {
            stats[i.ToString(CultureInfo.InvariantCulture)] = i switch
            {
                0 or 3 => stat0,
                1 or 4 => snapshot.Favorited,
                6 => snapshot.Views,
                _ => 0
            };
        }

        var hasPreview = r.Hosted && r.PreviewFile.Length > 0;
        var previewUrl = r.Hosted ? $"/api/workshop/items/{WorkshopConstants.FormatId(r.PublishedFileId)}/preview?rev={r.Revision.ToString(CultureInfo.InvariantCulture)}&m={r.MetaRev.ToString(CultureInfo.InvariantCulture)}" : string.Empty;
        return new ApiHostedWorkshopItem
        {
            PublishedFileId = r.PublishedFileId,
            CreatorAppId = r.CreatorAppId,
            ConsumerAppId = r.ConsumerAppId,
            OwnerSteamId = r.OwnerSteamId,
            FileType = r.FileType,
            Title = r.Title,
            Description = r.Description,
            Tags = string.Join(",", tagList),
            TagList = tagList,
            KeyValueTags = new(),
            FileName = r.FileName,
            Metadata = r.Metadata,
            PreviewUrl = r.Hosted ? previewUrl : r.PreviewUrl,
            Previews = hasPreview ? new List<string> { previewUrl } : new List<string>(),
            Visibility = r.Visibility,
            AcceptedForUse = r.AcceptedForUse,
            TimeCreated = r.TimeCreated,
            TimeUpdated = r.TimeUpdated,
            FileSize = r.FileSize,
            TotalFilesSize = r.TotalFilesSize,
            Hosted = r.Hosted,
            Kind = r.Kind,
            VotesUp = r.Hosted ? r.VotesUp : 0,
            VotesDown = r.Hosted ? r.VotesDown : 0,
            Subscriptions = snapshot.Subscriptions,
            Favorited = snapshot.Favorited,
            Views = snapshot.Views,
            SteamTimeUpdated = snapshot.SteamTimeUpdated,
            SteamSnapshotAt = snapshot.SnapshotAt,
            Subscribers = localSubscribers,
            Stats = stats,
            Package = r.Hosted ? new ApiWorkshopPackage { Revision = r.Revision, Size = r.FileSize, Sha256 = r.ContentSha256, Files = r.FileCount } : null
        };
    }

    private int LocalSubscriberCount(Persistence.SteamDbContext db, ulong id) =>
        db.WorkshopSubscriptions.AsNoTracking().Count(s => s.AppId == WorkshopConstants.AllowedApp && s.PublishedFileId == id);
}
