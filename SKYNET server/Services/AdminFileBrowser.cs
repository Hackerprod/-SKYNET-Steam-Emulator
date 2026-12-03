namespace SKYNET_server.Services;

/// <summary>
/// Server-side folder browser used by the admin page to pick the Dota 2 dota2.exe on the machine running the server.
/// The capability is deliberate and admin-only (callers must check the admin session first). It only ever lists
/// directory names and a file called dota2.exe; it never reads file contents, follows UNC/network paths or accepts
/// anything but a fully qualified local path.
/// </summary>
public static class AdminFileBrowser
{
    public const int MaxEntries = 500;
    private const string ExeName = "dota2.exe";

    public sealed class Entry
    {
        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        /// <summary>drive, dir or file</summary>
        public string Type { get; init; } = "dir";
    }

    public sealed class Listing
    {
        public string Path { get; init; } = string.Empty;
        /// <summary>Empty when the parent is the drive list.</summary>
        public string Parent { get; init; } = string.Empty;
        public List<Entry> Entries { get; init; } = new();
        public bool Truncated { get; init; }
    }

    /// <summary>Returns null and the error when the raw path is not acceptable; otherwise the canonical full path.</summary>
    private static bool TryCanonicalize(string? raw, out string full, out string error)
    {
        full = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Path is empty.";
            return false;
        }

        if (raw.IndexOf('\0') >= 0 || raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || raw.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            error = "Invalid characters in path.";
            return false;
        }

        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Network, device and extended paths are not allowed.";
            return false;
        }

        if (!Path.IsPathFullyQualified(raw) || raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || (raw[2] != '\\' && raw[2] != '/'))
        {
            error = "Use a full path such as C:\\Games.";
            return false;
        }

        if (raw.IndexOf(':', 2) >= 0)
        {
            error = "Alternate data streams are not allowed.";
            return false;
        }

        foreach (var segment in raw.Substring(3).Split('\\', '/'))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            if (segment == "." || segment == ".." || segment.EndsWith('.') || segment.EndsWith(' '))
            {
                error = "Relative or ambiguous path segments are not allowed.";
                return false;
            }
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            error = "Invalid path.";
            return false;
        }

        if (canonical.StartsWith(@"\\", StringComparison.Ordinal) || canonical.Length < 3 || canonical[1] != ':')
        {
            error = "Network, device and extended paths are not allowed.";
            return false;
        }

        if (!IsLocalReadyDrive(canonical))
        {
            error = "Drive is not available (network or not ready).";
            return false;
        }

        full = canonical;
        return true;
    }

    private static bool IsLocalReadyDrive(string fullPath)
    {
        try
        {
            var drive = new DriveInfo(fullPath.Substring(0, 1));
            return (drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable) && drive.IsReady;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool TryBrowse(string? path, out Listing? listing, out string error)
    {
        listing = null;
        error = string.Empty;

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

                    drives.Add(new Entry { Name = drive.Name.TrimEnd('\\'), FullPath = drive.Name, Type = "drive" });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            listing = new Listing { Path = string.Empty, Parent = string.Empty, Entries = drives };
            return true;
        }

        if (!TryCanonicalize(path, out var full, out error))
        {
            return false;
        }

        if (!Directory.Exists(full))
        {
            error = "Folder does not exist.";
            return false;
        }

        var entries = new List<Entry>();
        var truncated = false;
        try
        {
            var names = new DirectoryInfo(full).EnumerateDirectories()
                .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .Select(d => d.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                if (entries.Count >= MaxEntries)
                {
                    truncated = true;
                    break;
                }

                entries.Add(new Entry { Name = name, FullPath = Path.Combine(full, name), Type = "dir" });
            }

            var exe = Path.Combine(full, ExeName);
            if (File.Exists(exe))
            {
                entries.Add(new Entry { Name = ExeName, FullPath = exe, Type = "file" });
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            error = "Cannot read this folder.";
            return false;
        }

        var isRoot = string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase);
        var parent = isRoot ? string.Empty : Directory.GetParent(full)?.FullName ?? string.Empty;
        listing = new Listing { Path = full, Parent = parent, Entries = entries, Truncated = truncated };
        return true;
    }

    /// <summary>
    /// Validates a dota2.exe chosen by the client and derives the Dota root from it (never trusting a client root):
    /// root\game\bin\win64\dota2.exe, and the pak must exist.
    /// </summary>
    public static bool ValidateDotaExe(string? exePath, out string root, out string error)
    {
        root = string.Empty;
        if (!TryCanonicalize(exePath, out var full, out error))
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(full), ExeName, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            error = "Select dota2.exe.";
            return false;
        }

        var win64 = Directory.GetParent(full);
        var bin = win64?.Parent;
        var game = bin?.Parent;
        var rootDir = game?.Parent;
        if (win64 == null || bin == null || game == null || rootDir == null
            || !win64.Name.Equals("win64", StringComparison.OrdinalIgnoreCase)
            || !bin.Name.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || !game.Name.Equals("game", StringComparison.OrdinalIgnoreCase))
        {
            error = "dota2.exe must be inside <Dota 2>\\game\\bin\\win64.";
            return false;
        }

        if (FindPak(rootDir.FullName) == null)
        {
            error = "game\\dota\\pak01_dir.vpk was not found next to this dota2.exe.";
            return false;
        }

        root = rootDir.FullName.TrimEnd('\\', '/');
        return true;
    }

    /// <summary>Same candidates the catalog import accepts for a stored root.</summary>
    public static string? FindPak(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        try
        {
            return new[]
            {
                Path.Combine(root, "game", "dota", "pak01_dir.vpk"),
                Path.Combine(root, "dota", "pak01_dir.vpk"),
                Path.Combine(root, "pak01_dir.vpk")
            }.FirstOrDefault(File.Exists);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
