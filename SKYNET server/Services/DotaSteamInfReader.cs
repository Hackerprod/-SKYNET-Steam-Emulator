using System.Globalization;

namespace SKYNET_server.Services;

/// <summary>
/// Resolves the Dota build number from the installation selected in Dota Cosmetics.
/// The reader accepts a Dota root, its game directory, or game\dota, so the server
/// owns path normalization and the GC only consumes the persisted build number.
/// </summary>
internal static class DotaSteamInfReader
{
    public static bool TryReadClientVersion(string? dotaPath, out uint clientVersion, out string steamInfPath, out string error)
    {
        clientVersion = 0;
        steamInfPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(dotaPath))
        {
            error = "Dota path is not configured.";
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(dotaPath.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid Dota path: {ex.Message}";
            return false;
        }

        var candidates = new[]
        {
            Path.Combine(root, "game", "dota", "steam.inf"),
            Path.Combine(root, "dota", "steam.inf"),
            Path.Combine(root, "steam.inf")
        };
        steamInfPath = candidates.FirstOrDefault(File.Exists) ?? string.Empty;
        if (steamInfPath.Length == 0)
        {
            error = $"steam.inf was not found under '{root}'.";
            return false;
        }

        try
        {
            using var stream = new FileStream(steamInfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var entry = line.Trim();
                if (entry.Length == 0 || entry.StartsWith('#') || entry.StartsWith(';') || entry.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                var separator = entry.IndexOf('=');
                if (separator <= 0 || !string.Equals(entry[..separator].Trim(), "ClientVersion", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = entry[(separator + 1)..].Trim();
                if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out clientVersion) && clientVersion > 0)
                {
                    return true;
                }

                error = $"ClientVersion in '{steamInfPath}' is not a positive unsigned integer.";
                clientVersion = 0;
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not read '{steamInfPath}': {ex.Message}";
            return false;
        }

        error = $"ClientVersion is missing from '{steamInfPath}'.";
        return false;
    }

    /// <summary>
    /// The build date of the Dota copy (<c>VersionDate=Dec 03 2026</c> in the same steam.inf): the day only, as UTC, parsed with the
    /// invariant culture as "MMM dd yyyy" or "MMM d yyyy". False when the file or the key is missing or the text is not a date.
    /// </summary>
    public static bool TryReadVersionDate(string? dotaPath, out DateTime dateUtc)
    {
        dateUtc = default;
        if (string.IsNullOrWhiteSpace(dotaPath))
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(dotaPath.Trim().Trim('"'));
            var steamInf = new[] { Path.Combine(root, "game", "dota", "steam.inf"), Path.Combine(root, "dota", "steam.inf"), Path.Combine(root, "steam.inf") }.FirstOrDefault(File.Exists);
            if (steamInf == null)
            {
                return false;
            }

            using var stream = new FileStream(steamInf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var lines = 0; lines < 200 && reader.ReadLine() is { } line; lines++)
            {
                var separator = line.IndexOf('=');
                if (separator > 0 && string.Equals(line[..separator].Trim(), "VersionDate", StringComparison.OrdinalIgnoreCase))
                {
                    return DateTime.TryParseExact(line[(separator + 1)..].Trim(), new[] { "MMM dd yyyy", "MMM d yyyy" }, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dateUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // an unreadable steam.inf simply means the date is unknown
        }

        return false;
    }
}
