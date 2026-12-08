namespace SKYNET_server.Services.Updates;

public enum DepotVerdict { Unknown, Complete, Incomplete }

/// <summary>The outcome of a comparison: <see cref="Complete"/> means every depot that could be compared is current; <see cref="Incomplete"/> lists the stale ones.</summary>
public sealed record DepotTruthResult(DepotVerdict Verdict, IReadOnlyList<string> StaleIds)
{
    public static readonly DepotTruthResult Unknown = new(DepotVerdict.Unknown, Array.Empty<string>());
    public static readonly DepotTruthResult Complete = new(DepotVerdict.Complete, Array.Empty<string>());
}

/// <summary>
/// Whether an acf's installed depots are the ones Steam publishes for the acf's own build. steamcmd can report success while it leaves some
/// depots on an older manifest, so its acf says "build N" without the files being build N. Only depots present in the acf and with a public
/// manifest in the snapshot are compared: a required depot missing from the acf is not detected, and with nothing to compare the answer is unknown.
/// </summary>
public static class DepotTruth
{
    public static DepotTruthResult Compare(IReadOnlyDictionary<string, string> installed, IReadOnlyDictionary<string, string>? snapshot)
    {
        if (snapshot == null || snapshot.Count == 0 || snapshot.Count > GameUpdateService.MaxDepots || installed.Count > GameUpdateService.MaxDepots)
        {
            return DepotTruthResult.Unknown;
        }

        var compared = 0;
        var stale = new List<string>();
        foreach (var (id, manifest) in installed)
        {
            if (!snapshot.TryGetValue(id, out var current))
            {
                continue;
            }

            compared++;
            if (!string.Equals(manifest, current, StringComparison.Ordinal))
            {
                stale.Add(id);
            }
        }

        if (compared == 0)
        {
            return DepotTruthResult.Unknown;
        }

        stale.Sort((a, b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b));
        return stale.Count == 0 ? DepotTruthResult.Complete : new DepotTruthResult(DepotVerdict.Incomplete, stale);
    }

    /// <summary>The <c>InstalledDepots</c> of an acf as depot id to manifest id; null when the text is not an acf.</summary>
    public static Dictionary<string, string>? InstalledOf(string acfText)
    {
        if (!ValveKeyValues.TryParse(acfText, out _, out var root))
        {
            return null;
        }

        var depots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, node) in root.Path("InstalledDepots")?.Children ?? new Dictionary<string, KvNode>())
        {
            if (node.Str("manifest") is { } manifest)
            {
                depots[id] = manifest;
            }
        }

        return depots;
    }
}
