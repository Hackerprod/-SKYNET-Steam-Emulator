namespace SKYNET_server.Services.Workshop;

/// <summary>
/// Layout under Data\Workshop. Paths are built from numeric ids and revisions only and are checked to stay under the root.
/// <code>
/// 570\&lt;id&gt;\r&lt;rev&gt;\package.zip, manifest.json, preview.png|jpg
/// _staging\&lt;guid&gt;\      import work area
/// _steamcmd\&lt;guid&gt;\     one steamcmd job
/// </code>
/// </summary>
public sealed class WorkshopStorage
{
    public WorkshopStorage(string dataRoot)
    {
        Root = Path.GetFullPath(Path.Combine(dataRoot, "Workshop"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string StagingRoot => Path.Combine(Root, "_staging");
    public string SteamCmdRoot => Path.Combine(Root, "_steamcmd");

    public string ItemDirectory(uint appId, ulong id) =>
        EnsureUnderRoot(Path.Combine(Root, appId.ToString(System.Globalization.CultureInfo.InvariantCulture), WorkshopConstants.FormatId(id)));

    public string RevisionDirectory(uint appId, ulong id, int revision) =>
        EnsureUnderRoot(Path.Combine(ItemDirectory(appId, id), "r" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    public string NewStagingDirectory()
    {
        var path = Path.Combine(StagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public string NewSteamCmdJobDirectory()
    {
        var path = Path.Combine(SteamCmdRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public string EnsureUnderRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("path escapes the workshop root");
        }

        return full;
    }

    /// <summary>Removes work areas left by a crash. Called once at startup.</summary>
    public void CleanupStaleWorkAreas()
    {
        foreach (var area in new[] { StagingRoot, SteamCmdRoot })
        {
            try
            {
                if (Directory.Exists(area))
                {
                    foreach (var child in Directory.EnumerateDirectories(area))
                    {
                        TryDelete(child);
                    }
                }
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>Recursive delete that never follows a link: a junction is removed itself, its target is left alone.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            var info = new DirectoryInfo(path);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                info.Delete();
                return;
            }

            Directory.Delete(path, recursive: true);
        }
        catch { /* best effort */ }
    }
}
