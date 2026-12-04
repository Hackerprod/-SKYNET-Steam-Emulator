namespace SKYNET_server.Services.Workshop;

/// <summary>
/// Reads the one value the server wants from steamcmd's <c>appworkshop_570.acf</c> (Valve text format): the item's
/// <c>timeupdated</c> under <c>WorkshopItemsInstalled</c>. A missing, oversized or malformed file gives "no value", never an error.
/// </summary>
public static class WorkshopAcf
{
    public const long MaxBytes = 1024 * 1024;

    public static string PathFor(string jobDirectory) => Path.Combine(jobDirectory, "steamapps", "workshop", "appworkshop_570.acf");

    public static bool TryReadTimeUpdated(string path, ulong itemId, out uint timeUpdated)
    {
        timeUpdated = 0;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            return TryParseTimeUpdated(File.ReadAllText(path), itemId, out timeUpdated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryParseTimeUpdated(string text, ulong itemId, out uint timeUpdated)
    {
        timeUpdated = 0;
        var wanted = WorkshopConstants.FormatId(itemId);
        var path = new List<string>(); // keys of the open blocks
        string? pendingKey = null;
        var i = 0;
        var depthLimit = 16;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '{')
            {
                if (pendingKey == null || path.Count >= depthLimit)
                {
                    return false;
                }

                path.Add(pendingKey);
                pendingKey = null;
                i++;
            }
            else if (c == '}')
            {
                if (path.Count == 0)
                {
                    return false;
                }

                path.RemoveAt(path.Count - 1);
                pendingKey = null;
                i++;
            }
            else if (c == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0 || end - i > 4096)
                {
                    return false;
                }

                var token = text.Substring(i + 1, end - i - 1);
                i = end + 1;
                if (pendingKey == null)
                {
                    pendingKey = token;
                    continue;
                }

                // key/value pair
                if (pendingKey == "timeupdated" && path.Count >= 2 && path[^1] == wanted && path[^2] == "WorkshopItemsInstalled" &&
                    uint.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value != 0)
                {
                    timeUpdated = value;
                    return true;
                }

                pendingKey = null;
            }
            else
            {
                return false; // not the format
            }
        }

        return false;
    }
}
