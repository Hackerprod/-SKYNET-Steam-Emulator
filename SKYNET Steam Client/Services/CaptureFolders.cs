namespace SKYNET.Client.Services;

/// <summary>
/// Where the admin captures are written: a Captures folder beside the launcher, one subfolder per capture kind and one timestamped folder per capture.
/// </summary>
public static class CaptureFolders
{
    public static string Root => Path.Combine(LongPath.Normalize(AppContext.BaseDirectory), "Captures");

    /// <summary>Parent of the game coordinator captures.</summary>
    public static string GcRoot => Path.Combine(Root, "gc");

    /// <summary>Parent of the network captures.</summary>
    public static string NetworkRoot => Path.Combine(Root, "network");

    /// <summary>A new, not yet created folder for one network capture: timestamp and the game's name.</summary>
    public static string NewNetworkFolder(string gameName)
    {
        var safe = gameName;
        foreach (var c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
        return Path.Combine(NetworkRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + safe.Trim());
    }
}
