namespace SKYNET_server.Services.Workshop;

/// <summary>The build of this server's own Dota copy (the one "Auto detect" reads), or none when it cannot be read.</summary>
public sealed record WorkshopDotaBuild(DateTime DateUtc, uint ClientVersion);

/// <summary>
/// Information only: where an item's last update falls against the build date of the server's Dota copy. It filters nothing and changes
/// no behaviour, never warns, and says which Dota copy it means (the server's, not the players' clients).
/// </summary>
public static class WorkshopCompatibility
{
    /// <summary>A day either side of the build date counts as "around" (the build date has no time and its time zone is not known).</summary>
    public const int MarginDays = 1;

    public static string Position(uint itemUpdatedUnix, DateTime buildDateUtc)
    {
        var item = DateTimeOffset.FromUnixTimeSeconds(itemUpdatedUnix).UtcDateTime.Date;
        var build = buildDateUtc.Date;
        return item < build.AddDays(-MarginDays) ? "before" : item > build.AddDays(MarginDays) ? "after" : "around";
    }

    /// <summary>The sentence shown on the item row; empty when the item has no update date.</summary>
    public static string Describe(uint itemUpdatedUnix, WorkshopDotaBuild? build)
    {
        if (itemUpdatedUnix == 0)
        {
            return string.Empty;
        }

        var updated = DateTimeOffset.FromUnixTimeSeconds(itemUpdatedUnix).UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (build == null)
        {
            return $"Item last updated {updated}. Dota version of this server unknown.";
        }

        var buildText = build.DateUtc.ToString("MMM dd yyyy", System.Globalization.CultureInfo.InvariantCulture) + (build.ClientVersion > 0 ? $" (client {build.ClientVersion})" : string.Empty);
        return $"Item last updated {updated}. This server's Dota copy: build {buildText}. Item updated {Position(itemUpdatedUnix, build.DateUtc)} this server's Dota build.";
    }
}
