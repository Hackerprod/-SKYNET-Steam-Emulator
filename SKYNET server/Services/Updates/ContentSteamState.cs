using System.Globalization;

namespace SKYNET_server.Services.Updates;

public sealed record SteamDepotState(string Id, string Manifest, long Size);

/// <summary>What Steam's own state file says about the served build, for a launcher that records an update in a Steam library.</summary>
public sealed record SteamState(ulong BuildId, long SizeOnDisk, IReadOnlyList<SteamDepotState> Depots)
{
    /// <summary>Steam's resting values: a finished install has no target build.</summary>
    public int StateFlags => 4;
    public ulong TargetBuildId => 0;
}

/// <summary>
/// Reads the <c>appmanifest_&lt;appId&gt;.acf</c> of the server's own copy (steamcmd's inner file, the library file beside a Steam-style
/// folder, or the configured one) and keeps it only when it describes exactly the served build and is complete: same build id,
/// StateFlags 4, UpdateResult 0 and a clean list of installed depots. Anything else gives null, so the launcher is never told something
/// the server cannot vouch for. Every value is a plain decimal; nothing about the machine (paths, owner) is published.
/// </summary>
public static class ContentSteamState
{
    public const int MaxDepots = 64;
    /// <summary>No depot, nor all of them together, can be larger than this (1 PiB).</summary>
    public const long MaxSize = 1L << 50;
    private const long MaxFileBytes = 1024 * 1024;

    public static SteamState? Read(IEnumerable<string> acfPaths, string servedBuildId)
    {
        if (!ulong.TryParse(servedBuildId, NumberStyles.None, CultureInfo.InvariantCulture, out var build) || build == 0)
        {
            return null;
        }

        foreach (var path in acfPaths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length > MaxFileBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                string text;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    text = reader.ReadToEnd();
                }

                var state = Parse(text, build);
                if (state != null)
                {
                    return state;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    public static SteamState? Parse(string text, ulong servedBuild)
    {
        if (!ValveKeyValues.TryParse(text, out _, out var root)
            || !root.TryULong(out var build, "buildid") || build != servedBuild
            || !root.TryULong(out var flags, "StateFlags") || flags != 4
            || !root.TryULong(out var result, "UpdateResult") || result != 0)
        {
            return null;
        }

        var installed = root.Path("InstalledDepots");
        if (installed?.Children == null || installed.Children.Count == 0 || installed.Children.Count > MaxDepots)
        {
            return null;
        }

        var depots = new List<SteamDepotState>();
        long sum = 0;
        foreach (var (key, node) in installed.Children)
        {
            if (!IsDecimal(key, 10) || node.Children == null
                || node.Str("manifest") is not { } manifest || !IsDecimal(manifest, 20) || !ulong.TryParse(manifest, NumberStyles.None, CultureInfo.InvariantCulture, out _)
                || node.Str("size") is not { } sizeText || !IsDecimal(sizeText, 18) || !long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > MaxSize)
            {
                return null;
            }

            try { sum = checked(sum + size); } catch (OverflowException) { return null; }
            if (sum > MaxSize) { return null; }
            depots.Add(new SteamDepotState(key, manifest, size));
        }

        return new SteamState(build, sum, depots);
    }

    private static bool IsDecimal(string text, int maxLength)
    {
        if (text.Length == 0 || text.Length > maxLength)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }
}
