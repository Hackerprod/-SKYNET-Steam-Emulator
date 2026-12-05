namespace SKYNET.Client.Services.Updates;

/// <summary>Reparse points (junctions, symlinks) anywhere on an existing path under the root would let a write leave the install.</summary>
internal static class PathSafety
{
    /// <summary>True when any existing component below <paramref name="root"/> (up to and including the file) is a reparse point. <paramref name="cache"/> remembers folders already seen.</summary>
    public static bool HasReparse(string root, string full, Dictionary<string, bool>? cache = null)
    {
        try
        {
            var stop = Path.GetFullPath(root).TrimEnd('\\', '/');
            var chain = new List<string>();
            var dir = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(dir) && dir.Length > stop.Length && dir.StartsWith(stop, StringComparison.OrdinalIgnoreCase))
            {
                chain.Add(dir);
                dir = Path.GetDirectoryName(dir);
            }
            chain.Reverse();
            foreach (var d in chain)
            {
                bool bad;
                if (cache == null || !cache.TryGetValue(d, out bad))
                {
                    bad = IsReparse(d);
                    if (cache != null) cache[d] = bad;
                }
                if (bad) return true;
            }
            return IsReparse(full);
        }
        catch (Exception) { return true; }
    }

    private static bool IsReparse(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
