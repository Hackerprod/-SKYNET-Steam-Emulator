using System.Text.Json.Serialization;

namespace SKYNET_server.Models;

/// <summary>
/// What a client sees of a workshop item in the query, item and subscription answers. Unlike <see cref="ApiWorkshopItem"/> it has no
/// vote/score fields and no Banned flag (banned items are never served). Times are unix seconds.
/// </summary>
public sealed class ApiHostedWorkshopItem
{
    public ulong PublishedFileId { get; set; }
    public uint CreatorAppId { get; set; }
    public uint ConsumerAppId { get; set; }
    public ulong OwnerSteamId { get; set; }
    public int FileType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>Comma separated, as stored (plus the implicit "Bot Script" tag of hosted bot scripts).</summary>
    public string Tags { get; set; } = string.Empty;
    public List<string> TagList { get; set; } = new();
    public List<ApiWorkshopKeyValue> KeyValueTags { get; set; } = new();
    public string FileName { get; set; } = string.Empty;
    public string Metadata { get; set; } = string.Empty;
    /// <summary>Server-relative URL of the preview image (no token), or empty when the item has none.</summary>
    public string PreviewUrl { get; set; } = string.Empty;
    public List<string> Previews { get; set; } = new();
    public int Visibility { get; set; }
    public bool AcceptedForUse { get; set; } = true;
    public uint TimeCreated { get; set; }
    public uint TimeUpdated { get; set; }
    public long FileSize { get; set; }
    public long TotalFilesSize { get; set; }
    public bool Hosted { get; set; }
    public string Kind { get; set; } = string.Empty;
    // Read-only snapshot of what Steam reported when the server downloaded the item (0 when unknown). No client can change it.
    public uint VotesUp { get; set; }
    public uint VotesDown { get; set; }
    public long Subscriptions { get; set; }
    public long Favorited { get; set; }
    public long Views { get; set; }
    public uint SteamTimeUpdated { get; set; }
    public uint SteamSnapshotAt { get; set; }
    /// <summary>Number of subscription rows of the item on this server (local count).</summary>
    public int Subscribers { get; set; }
    /// <summary>EItemStatistic values by number "0".."12": 0 and 3 = Steam subscriptions snapshot (local count when the snapshot is 0), 1 and 4 = favorited, 6 = views, the rest 0.</summary>
    public Dictionary<string, long> Stats { get; set; } = new();
    /// <summary>Present for hosted items only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApiWorkshopPackage? Package { get; set; }
}

public sealed class ApiWorkshopKeyValue
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class ApiWorkshopPackage
{
    public int Revision { get; set; }
    public long Size { get; set; }
    /// <summary>Lower-case hex SHA-256 of package.zip; also the strong ETag of the package endpoint.</summary>
    public string Sha256 { get; set; } = string.Empty;
    public int Files { get; set; }
}

public sealed class ApiWorkshopQueryResult
{
    public int Total { get; set; }
    /// <summary>Opaque cursor of the next page (base64 of the decimal offset), empty on the last page.</summary>
    public string NextCursor { get; set; } = string.Empty;
    public List<ApiHostedWorkshopItem> Items { get; set; } = new();
}
