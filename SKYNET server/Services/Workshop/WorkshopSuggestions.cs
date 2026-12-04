using System.Globalization;

namespace SKYNET_server.Services.Workshop;

/// <summary>One entry of the read-only "Suggested bot scripts" list (appsettings.json, Workshop:Suggestions).</summary>
public sealed record WorkshopSuggestion(ulong Id, string Name, string Description);

public enum WorkshopSuggestionStatus { Add, Downloading, HostedPublic, HostedHidden }

/// <summary>A suggestion with its current state; HostedId is the id the item is hosted under (a local alias for large Steam ids).</summary>
public sealed record WorkshopSuggestionState(WorkshopSuggestion Suggestion, WorkshopSuggestionStatus Status, ulong HostedId);

public static class WorkshopSuggestions
{
    public const int MaxEntries = 20;
    public const int MaxName = 60;
    public const int MaxDescription = 120;

    /// <summary>Reads the list: invalid ids (not digits, zero, beyond uint64), duplicates and empty names are skipped, the list is capped.</summary>
    public static IReadOnlyList<WorkshopSuggestion> FromConfiguration(IConfiguration? configuration)
    {
        var list = new List<WorkshopSuggestion>();
        var section = configuration?.GetSection("Workshop:Suggestions");
        if (section == null || !section.Exists())
        {
            return list;
        }

        var seen = new HashSet<ulong>();
        foreach (var child in section.GetChildren())
        {
            if (list.Count >= MaxEntries)
            {
                break;
            }

            if (!TryParseId(child["Id"], out var id) || !seen.Add(id))
            {
                continue;
            }

            var name = WorkshopAdminService.CleanText(child["Name"], MaxName, false);
            if (name.Length == 0)
            {
                seen.Remove(id);
                continue;
            }

            list.Add(new WorkshopSuggestion(id, name, WorkshopAdminService.CleanText(child["Description"], MaxDescription, false)));
        }

        return list;
    }

    /// <summary>Digits only (no sign, no spaces), non-zero, within uint64.</summary>
    public static bool TryParseId(string? text, out ulong id)
    {
        id = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 20 || !text.All(char.IsAsciiDigit))
        {
            return false;
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;
    }

    /// <summary>Hosted (by Steam id or by hosted id) wins over a running job; a running job wins over Add.</summary>
    public static IReadOnlyList<WorkshopSuggestionState> Compute(IReadOnlyList<WorkshopSuggestion> suggestions, IReadOnlyList<WorkshopAdminItem> items, WorkshopFetchStatus fetch) =>
        suggestions.Select(s =>
        {
            var item = items.FirstOrDefault(i => i.SourceId == s.Id || i.Id == s.Id);
            if (item != null)
            {
                return new WorkshopSuggestionState(s, item.Public ? WorkshopSuggestionStatus.HostedPublic : WorkshopSuggestionStatus.HostedHidden, item.Id);
            }

            return fetch.State == "running" && fetch.ItemId == s.Id
                ? new WorkshopSuggestionState(s, WorkshopSuggestionStatus.Downloading, 0)
                : new WorkshopSuggestionState(s, WorkshopSuggestionStatus.Add, 0);
        }).ToList();
}
