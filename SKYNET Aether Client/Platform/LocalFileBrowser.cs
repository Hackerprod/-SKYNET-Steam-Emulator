namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// Local filesystem enumeration behind the client's own file explorer (<see cref="FileExplorerPicker"/>). Mirrors the
/// shape of the server's <c>AdminFileBrowser.TryBrowse</c> (per-entry try/catch, <see cref="MaxEntries"/> cap, extension
/// filter) but deliberately does not port <c>TryCanonicalize</c>'s validation: that method defends a real trust boundary
/// (an anonymous HTTP query string reaching an admin-gated endpoint on a different machine). This class has no such
/// boundary -- every path it is ever given is either the empty string (drive list) or a <c>FullPath</c> this same
/// enumeration itself produced one call earlier (the picker never lets the user type a path), so there is nothing a
/// traversal/null-byte/UNC check could catch that the user's own clicks could not already have produced.
/// </summary>
internal static class LocalFileBrowser
{
    // Same cap AdminFileBrowser.cs uses; not shared code (different project/assembly), just the same number for the same reason.
    internal const int MaxEntries = 500;

    internal enum BrowseError { None, NotFound, AccessDenied, DriveNotReady }

    /// <param name="Type">"drive", "dir" or "file".</param>
    internal sealed record Entry(string Name, string FullPath, string Type, long? SizeBytes, DateTime? ModifiedUtc);

    /// <param name="Parent">Empty when the parent is the drive list.</param>
    internal sealed record Listing(string Path, string Parent, List<Entry> Entries, bool Truncated);

    /// <param name="extensions">Lower-case, no dot. Null/empty lists no file entries at all (dirs only, the tree's lazy-expand). A non-empty set lists files whose extension is in the set.</param>
    internal static (bool Ok, Listing? Listing, BrowseError Error) TryBrowse(string? path, IReadOnlySet<string>? extensions)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var drives = new List<Entry>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if ((drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) || !drive.IsReady)
                    {
                        continue;
                    }

                    drives.Add(new Entry(drive.Name.TrimEnd('\\'), drive.Name, "drive", null, null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return (true, new Listing(string.Empty, string.Empty, drives, false), BrowseError.None);
        }

        // path only ever comes from our own GetDrives()/EnumerateDirectories() output, so a drive-letter check (not the
        // server's full TryCanonicalize) is enough to tell "gone missing since" (removed USB, disconnected share drive)
        // from an ordinary NotFound/AccessDenied.
        if (path.Length >= 2 && path[1] == ':')
        {
            try
            {
                var drive = new DriveInfo(path.Substring(0, 1));
                if (!drive.IsReady)
                {
                    return (false, null, BrowseError.DriveNotReady);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                return (false, null, BrowseError.DriveNotReady);
            }
        }

        if (!Directory.Exists(path))
        {
            return (false, null, BrowseError.NotFound);
        }

        var entries = new List<Entry>();
        var truncated = false;
        try
        {
            // Sorting by Name only (no I/O) so the per-entry try/catch below is the first thing that touches each
            // entry's own attributes/stat: one bad entry is then just omitted, not fatal to the rest of the listing.
            // Residual limitation, not fixed here (same as the server's own AdminFileBrowser.TryBrowse):
            // EnumerateDirectories()'s own enumerator can still throw while advancing past a single malformed/ACL-
            // restricted child before yielding it, which still hits the outer catch below and fails the whole listing.
            var dirs = new DirectoryInfo(path).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                if (entries.Count >= MaxEntries)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    if ((dir.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    entries.Add(new Entry(dir.Name, dir.FullName, "dir", null, dir.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // this one entry's stat failed; it is just missing from the list, the rest of the listing still succeeds
                }
            }

            if (extensions is { Count: > 0 })
            {
                var files = new DirectoryInfo(path).EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    if (entries.Count >= MaxEntries)
                    {
                        truncated = true;
                        break;
                    }

                    try
                    {
                        if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                        {
                            continue;
                        }

                        var ext = file.Extension.Length > 0 ? file.Extension.TrimStart('.').ToLowerInvariant() : string.Empty;
                        if (ext.Length == 0 || !extensions.Contains(ext))
                        {
                            continue;
                        }

                        entries.Add(new Entry(file.Name, file.FullName, "file", file.Length, file.LastWriteTimeUtc));
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                    {
                        // same per-entry isolation as directories, above
                    }
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return (false, null, BrowseError.AccessDenied);
        }

        var full = Path.GetFullPath(path);
        var isRoot = string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase);
        var parent = isRoot ? string.Empty : Directory.GetParent(full)?.FullName ?? string.Empty;
        return (true, new Listing(full, parent, entries, truncated), BrowseError.None);
    }
}
