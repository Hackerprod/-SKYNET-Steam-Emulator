using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using SKYNET.Content;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Plugins;

/// <summary>Size caps of an import and an export. Counted on the bytes really inflated, never on zip header sizes.</summary>
public sealed class PluginLimits
{
    public int MaxEntries { get; init; } = 2000;
    public long MaxFileBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 128L * 1024 * 1024;
    /// <summary>Largest zip accepted by the admin page (checked against the upload before it is read).</summary>
    public long MaxZipBytes { get; init; } = 64L * 1024 * 1024;
    public double MaxEntryRatio { get; init; } = 100;
    public double MaxGlobalRatio { get; init; } = 50;
    public long RatioMinBytes { get; init; } = 1024 * 1024;
    public int MaxRelativePath { get; init; } = 200;
    /// <summary>How many previous versions are kept per plugin.</summary>
    public int KeepPrevious { get; init; } = 3;
}

/// <summary>The result of an import or a rollback. <see cref="Code"/> is stable (the page translates it); <see cref="Detail"/> is the English reason of a refusal.</summary>
public sealed record PluginOutcome(bool Success, string Code, string Detail, string Id, int Added, int Changed, int Removed, int Previous)
{
    public const string Imported = "imported";
    public const string RolledBack = "rolledback";
    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Busy = "busy";
    public const string NothingToRollBack = "norollback";

    public static PluginOutcome Fail(string code, string detail, string id = "") => new(false, code, detail, id, 0, 0, 0, 0);
}

public sealed record PluginExport(string Path, string FileName, int Files, int Skipped);

/// <summary>
/// Export and import of a plugin folder (<c>GC/&lt;appId&gt;</c>, <c>Backends/&lt;id&gt;</c>) as a zip, one mechanism for both kinds.
///
/// Import: read the zip with the hardened Workshop reader (links, encryption, zip64, entry count) and the shared path rules, check names
/// (one top folder named like the id, no case duplicates, extension allowlist, no reserved folders), inflate into
/// <c>Data\Plugins\staging</c> counting real bytes (size, ratio, CRC), validate the staged folder with the same loaders the server uses
/// (manifest, entry point, contracts DLL, syntax of every .ts), and only then swap it in. The swap renames the old folder aside and the
/// new one into place (both next to the target, so the same volume), keeps the old one under <c>Data\Plugins\previous</c> (the newest
/// <see cref="PluginLimits.KeepPrevious"/>) and can be undone by <see cref="Rollback"/>.
/// An interrupted swap is repaired by <see cref="Recover"/> from the leftover folder names alone, no journal.
/// </summary>
public sealed class PluginPackager
{
    private const string OldPrefix = "_old-";
    private const string IncomingPrefix = "_incoming-";
    private static readonly string[] ReservedFolders = PluginKindSpec.LocalOnlyFolders.Append("node_modules").Append(".git").Distinct().ToArray();
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const int UnixRegularFile0644 = 0x81A4;

    private readonly string _stagingRoot;
    private readonly string _previousRoot;
    private readonly ILogger? _logger;
    private readonly Dictionary<PluginKind, PluginKindSpec> _kinds = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PluginPackager(string dataRoot, ILogger? logger = null, PluginLimits? limits = null)
    {
        var root = Path.GetFullPath(Path.Combine(dataRoot, "Plugins"));
        _stagingRoot = Path.Combine(root, "staging");
        _previousRoot = Path.Combine(root, "previous");
        _logger = logger;
        Limits = limits ?? new PluginLimits();
    }

    public PluginLimits Limits { get; }

    /// <summary>How long a retried rename waits in total for a file lock (Windows holds a folder while anything inside it is open).</summary>
    internal int RenameAttempts { get; set; } = 6;

    /// <summary>Self-check seam: move folders by verified copy even on one volume (the path taken when the volumes differ).</summary>
    internal bool ForceCopy { get; set; }

    /// <summary>Self-check seam: called with a step name just before it happens; a throw simulates a crash at that point.</summary>
    internal Action<string>? TestHook { get; set; }

    public PluginPackager AddKind(PluginKindSpec spec)
    {
        _kinds[spec.Kind] = spec;
        return this;
    }

    // ---- startup repair ---------------------------------------------------------------------------------------------

    /// <summary>Removes abandoned staging folders and repairs swaps that were interrupted. Safe to call at any time while no swap runs.</summary>
    public void Recover()
    {
        _gate.Wait();
        try
        {
            TryDelete(_stagingRoot);
            foreach (var spec in _kinds.Values)
            {
                RecoverKind(spec);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RecoverKind(PluginKindSpec spec)
    {
        if (!Directory.Exists(spec.Root))
        {
            return;
        }

        foreach (var old in Directory.GetDirectories(spec.Root, OldPrefix + "*"))
        {
            var id = TagId(Path.GetFileName(old), OldPrefix);
            if (id == null || !spec.IsValidId(id))
            {
                continue;
            }

            try
            {
                var target = spec.FolderOf(id);
                if (!Directory.Exists(target))
                {
                    Retry(() => Directory.Move(old, target));
                    _logger?.LogWarning("Plugin {Kind} {Id}: an interrupted swap was undone, the previous folder is back", spec.Label, id);
                }
                else
                {
                    MoveDirectory(old, NewPreviousSlot(spec, id));
                    Trim(spec, id);
                    _logger?.LogWarning("Plugin {Kind} {Id}: a finished swap left its old folder behind, it is kept as a previous version", spec.Label, id);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Plugin {Kind} {Id}: could not repair {Folder}", spec.Label, id, old);
            }
        }

        foreach (var incoming in Directory.GetDirectories(spec.Root, IncomingPrefix + "*"))
        {
            var id = TagId(Path.GetFileName(incoming), IncomingPrefix);
            if (id == null || !spec.IsValidId(id))
            {
                continue;
            }

            try
            {
                var target = spec.FolderOf(id);
                if (Directory.Exists(target))
                {
                    CarryBack(spec, incoming, target);
                }

                TryDelete(incoming);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Plugin {Kind} {Id}: could not clean {Folder}", spec.Label, id, incoming);
            }
        }
    }

    private static string? TagId(string folderName, string prefix)
    {
        var dash = folderName.LastIndexOf('-');
        return dash <= prefix.Length ? null : folderName[prefix.Length..dash];
    }

    // ---- previous versions ------------------------------------------------------------------------------------------

    private string PreviousDir(PluginKindSpec spec, string id) => Path.Combine(_previousRoot, spec.Label + "-" + id);

    private IReadOnlyList<string> Slots(PluginKindSpec spec, string id)
    {
        var dir = PreviousDir(spec, id);
        return Directory.Exists(dir) ? Directory.GetDirectories(dir).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList() : Array.Empty<string>();
    }

    public int PreviousCount(PluginKind kind, string id) => _kinds.TryGetValue(kind, out var spec) && spec.IsValidId(id) ? Slots(spec, id).Count : 0;

    private string NewPreviousSlot(PluginKindSpec spec, string id)
    {
        var dir = PreviousDir(spec, id);
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var slot = Path.Combine(dir, stamp);
        for (var n = 1; Directory.Exists(slot); n++)
        {
            slot = Path.Combine(dir, stamp + "-" + n.ToString(CultureInfo.InvariantCulture));
        }

        return slot;
    }

    private void Trim(PluginKindSpec spec, string id)
    {
        // Only the previous folder is ever trimmed; the live folder is not in this list.
        foreach (var slot in Slots(spec, id).Skip(Limits.KeepPrevious))
        {
            TryDelete(slot);
        }
    }

    // ---- export -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes <c>&lt;id&gt;/...</c> of the plugin folder into a zip under the staging area. Only files an import would accept are included
    /// (so what is exported can always be imported); the count of the others is returned. The caller deletes the file.
    /// </summary>
    public PluginExport Export(PluginKind kind, string id)
    {
        var spec = Spec(kind, id);
        var folder = spec.FolderOf(id);
        if (!Directory.Exists(folder))
        {
            throw new PluginException("no such plugin");
        }

        var files = new List<(string Rel, string Full)>();
        var skipped = 0;
        Walk(folder, string.Empty, true);
        void Walk(string dir, string prefix, bool root)
        {
            foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget != null)
                {
                    continue;
                }

                var rel = prefix + info.Name;
                if (info is DirectoryInfo)
                {
                    if (ReservedFolders.Contains(info.Name, StringComparer.OrdinalIgnoreCase) || info.Name.StartsWith('.') || (root && string.Equals(info.Name, "tests", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    Walk(info.FullName, rel + "/", false);
                }
                else if (ContentPathRules.IsValidRelative(rel) && spec.AllowsFile(rel))
                {
                    if (!spec.ExcludedFromExport(rel) && !info.Name.StartsWith('.'))
                    {
                        files.Add((rel, info.FullName));
                    }
                }
                else
                {
                    skipped++;
                }
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        if (files.Count > Limits.MaxEntries)
        {
            throw new PluginException($"too many files to export (limit {Limits.MaxEntries})");
        }

        var scratch = NewScratch();
        var zipPath = Path.Combine(scratch, spec.Label + "-" + id + ".zip");
        long total = 0;
        try
        {
            using (var output = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                foreach (var (rel, full) in files)
                {
                    var length = new FileInfo(full).Length;
                    total += length;
                    if (length > Limits.MaxFileBytes || total > Limits.MaxTotalBytes)
                    {
                        throw new PluginException($"too large to export: '{rel}' (file limit {Limits.MaxFileBytes / 1024 / 1024} MiB, total limit {Limits.MaxTotalBytes / 1024 / 1024} MiB)");
                    }

                    var entry = zip.CreateEntry(id + "/" + rel, CompressionLevel.Optimal);
                    entry.LastWriteTime = FixedTime;
                    entry.ExternalAttributes = UnixRegularFile0644 << 16;
                    using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sink = entry.Open();
                    input.CopyTo(sink);
                }
            }

            return new PluginExport(zipPath, spec.Label + "-" + id + ".zip", files.Count, skipped);
        }
        catch
        {
            TryDelete(scratch);
            throw;
        }
    }

    // ---- import -----------------------------------------------------------------------------------------------------

    /// <summary>A throwaway folder under the staging area (the page streams an upload into it). Delete it with <see cref="Discard"/>.</summary>
    public string NewScratch()
    {
        var dir = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Discard(string scratch)
    {
        // Only a folder under the staging area is ever deleted here.
        var full = Path.GetFullPath(scratch);
        if (full.StartsWith(_stagingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(full);
        }
    }

    public PluginOutcome Import(PluginKind kind, string zipPath)
    {
        if (!_kinds.TryGetValue(kind, out var spec))
        {
            return PluginOutcome.Fail(PluginOutcome.Failed, "unknown plugin kind");
        }

        var scratch = NewScratch();
        try
        {
            string id;
            string staged;
            try
            {
                (id, staged) = Extract(spec, zipPath, scratch);
                spec.Validate(id, staged);
            }
            catch (Exception ex) when (ex is PluginException or WorkshopImportException)
            {
                return PluginOutcome.Fail(PluginOutcome.Refused, ex.Message);
            }

            return Locked(() =>
            {
                RecoverKind(spec);
                if (!TryPrepare(spec, id, staged, out var prepareFailure))
                {
                    return PluginOutcome.Fail(PluginOutcome.Failed, prepareFailure, id);
                }

                var (added, changed, removed) = Compare(spec, spec.FolderOf(id), staged);
                Swap(spec, id, staged, null);
                return new PluginOutcome(true, PluginOutcome.Imported, string.Empty, id, added, changed, removed, Slots(spec, id).Count);
            }, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PluginException)
        {
            _logger?.LogWarning(ex, "Plugin import failed");
            return PluginOutcome.Fail(PluginOutcome.Failed, ex.Message);
        }
        finally
        {
            TryDelete(scratch);
        }
    }

    /// <summary>Puts the newest previous version back; the version that was live becomes the newest previous one (so a rollback can be undone).</summary>
    public PluginOutcome Rollback(PluginKind kind, string id)
    {
        if (!_kinds.TryGetValue(kind, out var spec) || !spec.IsValidId(id))
        {
            return PluginOutcome.Fail(PluginOutcome.Failed, "unknown plugin", id);
        }

        var scratch = NewScratch();
        try
        {
            return Locked(() =>
            {
                RecoverKind(spec);
                var slot = Slots(spec, id).FirstOrDefault();
                if (slot == null)
                {
                    return PluginOutcome.Fail(PluginOutcome.NothingToRollBack, string.Empty, id);
                }

                // The slot is moved into a folder named like the id first, so it is validated exactly like an import.
                var staged = Path.Combine(scratch, id);
                MoveDirectory(slot, staged);
                try
                {
                    spec.Validate(id, staged);
                }
                catch (PluginException ex)
                {
                    MoveDirectory(staged, slot);
                    return PluginOutcome.Fail(PluginOutcome.Refused, ex.Message, id);
                }

                if (!TryPrepare(spec, id, staged, out var prepareFailure))
                {
                    MoveDirectory(staged, slot); // the previous version goes back where it was
                    return PluginOutcome.Fail(PluginOutcome.Failed, prepareFailure, id);
                }

                var (added, changed, removed) = Compare(spec, spec.FolderOf(id), staged);
                Swap(spec, id, staged, slot);
                return new PluginOutcome(true, PluginOutcome.RolledBack, string.Empty, id, added, changed, removed, Slots(spec, id).Count);
            }, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Plugin rollback failed");
            return PluginOutcome.Fail(PluginOutcome.Failed, ex.Message, id);
        }
        finally
        {
            TryDelete(scratch);
        }
    }

    // Whatever goes wrong while the kind adjusts the staged folder (an odd manifest, a file error) is a failed import, never a crash.
    private bool TryPrepare(PluginKindSpec spec, string id, string staged, out string failure)
    {
        try
        {
            spec.PrepareStaged(id, staged, spec.FolderOf(id));
            failure = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is not SimulatedCrash and not OutOfMemoryException)
        {
            _logger?.LogWarning(ex, "Plugin {Kind} {Id}: could not prepare the staged folder", spec.Label, id);
            failure = "the manifest could not be adjusted (" + ex.Message + ")";
            return false;
        }
    }

    private PluginOutcome Locked(Func<PluginOutcome> action, string id)
    {
        if (!_gate.Wait(TimeSpan.FromSeconds(60)))
        {
            return PluginOutcome.Fail(PluginOutcome.Busy, string.Empty, id);
        }

        try
        {
            return action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private PluginKindSpec Spec(PluginKind kind, string id)
    {
        if (!_kinds.TryGetValue(kind, out var spec) || !spec.IsValidId(id))
        {
            throw new PluginException("unknown plugin");
        }

        return spec;
    }

    // ---- reading the zip --------------------------------------------------------------------------------------------

    private (string Id, string Folder) Extract(PluginKindSpec spec, string zipPath, string scratch)
    {
        var limits = new WorkshopLimits { MaxEntries = Limits.MaxEntries };
        using var source = new WorkshopZipSource(zipPath, limits);
        string? top = null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(string Rel, WorkshopSourceEntry Entry)>();
        var count = 0;
        foreach (var entry in source.Enumerate())
        {
            if (++count > Limits.MaxEntries)
            {
                throw new PluginException($"too many entries (limit {Limits.MaxEntries})");
            }

            var path = WorkshopPathRules.NormalizeRelativePath(entry.RawPath, entry.IsDirectory);
            if (!ContentPathRules.IsValidRelative(path))
            {
                throw new PluginException($"invalid entry name '{WorkshopPathRules.Printable(path)}'");
            }

            if (!names.Add(path))
            {
                throw new PluginException($"duplicate entry (case-insensitive): '{WorkshopPathRules.Printable(path)}'");
            }

            var slash = path.IndexOf('/');
            var first = slash < 0 ? path : path[..slash];
            top ??= first;
            if (!string.Equals(first, top, StringComparison.Ordinal))
            {
                throw new PluginException("the zip must contain exactly one top folder named like the plugin id");
            }

            if (entry.IsDirectory)
            {
                continue;
            }

            if (slash < 0)
            {
                throw new PluginException("the zip must contain exactly one top folder named like the plugin id");
            }

            var rel = path[(slash + 1)..];
            if (rel.Length > Limits.MaxRelativePath)
            {
                throw new PluginException($"path longer than {Limits.MaxRelativePath} characters: '{WorkshopPathRules.Printable(rel)}'");
            }

            var segments = rel.Split('/');
            for (var i = 0; i < segments.Length; i++)
            {
                if (segments[i].StartsWith('.') || (i < segments.Length - 1 && ReservedFolders.Contains(segments[i], StringComparer.OrdinalIgnoreCase)))
                {
                    throw new PluginException($"reserved or hidden name in '{WorkshopPathRules.Printable(rel)}'");
                }
            }

            if (spec.ExcludedFromExport(rel))
            {
                throw new PluginException($"game data is not part of a package: '{WorkshopPathRules.Printable(rel)}'");
            }

            if (!spec.AllowsFile(rel))
            {
                throw new PluginException(rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? $"a .dll is only accepted as contracts/<name>.dll of a coordinator: '{WorkshopPathRules.Printable(rel)}'"
                    : $"file type not allowed: '{WorkshopPathRules.Printable(rel)}'");
            }

            for (var i = rel.IndexOf('/'); i >= 0; i = rel.IndexOf('/', i + 1))
            {
                folders.Add(rel[..i]);
            }

            files.Add((rel, entry));
        }

        if (top == null || files.Count == 0)
        {
            throw new PluginException("the zip has no files");
        }

        if (!spec.IsValidId(top))
        {
            throw new PluginException($"'{WorkshopPathRules.Printable(top)}' is not a valid plugin id for this kind");
        }

        foreach (var (rel, _) in files)
        {
            if (folders.Contains(rel))
            {
                throw new PluginException($"'{WorkshopPathRules.Printable(rel)}' is both a file and a folder");
            }
        }

        var folder = Path.Combine(scratch, top);
        Directory.CreateDirectory(folder);
        long totalInflated = 0;
        long totalCompressed = 0;
        var buffer = new byte[81920];
        foreach (var (rel, entry) in files)
        {
            if (entry.DeclaredSize > Limits.MaxFileBytes)
            {
                throw new PluginException($"file too large: '{WorkshopPathRules.Printable(rel)}'");
            }

            if (!ContentPathRules.TryResolve(folder, rel, out var full))
            {
                throw new PluginException($"entry escapes the plugin folder: '{WorkshopPathRules.Printable(rel)}'");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (entry.CompressedSize > 0)
            {
                totalCompressed += entry.CompressedSize;
            }

            var crc = new WorkshopCrc32();
            long count2 = 0;
            try
            {
                using var input = entry.Open();
                using var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    count2 += read;
                    totalInflated += read;
                    if (count2 > Limits.MaxFileBytes)
                    {
                        throw new PluginException($"file too large: '{WorkshopPathRules.Printable(rel)}'");
                    }

                    if (totalInflated > Limits.MaxTotalBytes)
                    {
                        throw new PluginException($"package too large (limit {Limits.MaxTotalBytes / 1024 / 1024} MiB unpacked)");
                    }

                    if (entry.DeclaredSize >= 0 && count2 > entry.DeclaredSize)
                    {
                        throw new PluginException($"entry '{WorkshopPathRules.Printable(rel)}' inflates beyond its declared size");
                    }

                    if (entry.CompressedSize > 0 && count2 >= Limits.RatioMinBytes && count2 > entry.CompressedSize * Limits.MaxEntryRatio)
                    {
                        throw new PluginException($"compression ratio too high in '{WorkshopPathRules.Printable(rel)}' (zip bomb)");
                    }

                    if (totalCompressed > 0 && totalInflated >= Limits.RatioMinBytes && totalInflated > totalCompressed * Limits.MaxGlobalRatio)
                    {
                        throw new PluginException("global compression ratio too high (zip bomb)");
                    }

                    output.Write(buffer, 0, read);
                    crc.Append(buffer, 0, read);
                }
            }
            catch (InvalidDataException)
            {
                throw new PluginException($"corrupt zip entry '{WorkshopPathRules.Printable(rel)}'");
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 80 or 183) // the file already exists
            {
                throw new PluginException($"conflicting names: '{WorkshopPathRules.Printable(rel)}'");
            }

            if (entry.DeclaredSize >= 0 && count2 != entry.DeclaredSize)
            {
                throw new PluginException($"entry '{WorkshopPathRules.Printable(rel)}' does not match its declared size");
            }

            if (entry.ExpectedCrc32.HasValue && crc.Value != entry.ExpectedCrc32.Value)
            {
                throw new PluginException($"entry '{WorkshopPathRules.Printable(rel)}' does not match its recorded CRC-32 (truncated or lying header)");
            }
        }

        return (top, folder);
    }

    // ---- the swap ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces the plugin folder with <paramref name="content"/> (a folder named like the id). Nothing is deleted before the new folder
    /// is in place: old aside, new in, and the old kept as a previous version. Any failure puts everything back.
    /// <paramref name="originSlot"/> is the previous slot the content came from (rollback): a failed swap returns it there.
    /// </summary>
    private void Swap(PluginKindSpec spec, string id, string content, string? originSlot)
    {
        var target = spec.FolderOf(id);
        var tag = id + "-" + Guid.NewGuid().ToString("N")[..8];
        var incoming = Path.Combine(spec.Root, IncomingPrefix + tag);
        var old = Path.Combine(spec.Root, OldPrefix + tag);
        Directory.CreateDirectory(spec.Root);
        var hadOld = Directory.Exists(target);
        var carried = new List<string>();
        try
        {
            Step("incoming");
            MoveDirectory(content, incoming);
            if (hadOld)
            {
                // node_modules, bin, obj and Data belong to this install: they stay with whatever version is live.
                foreach (var name in spec.LocalOnlyPaths)
                {
                    var from = Path.Combine(target, name);
                    if (Directory.Exists(from) && !Directory.Exists(Path.Combine(incoming, name)))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(incoming, name))!);
                        Retry(() => Directory.Move(from, Path.Combine(incoming, name)));
                        carried.Add(name);
                    }
                }

                Step("old-aside");
                spec.RunSwap(id, () =>
                {
                    Retry(() => Directory.Move(target, old));
                    Step("old-aside-done");
                    Retry(() => Directory.Move(incoming, target));
                    return 0;
                });
            }
            else
            {
                spec.RunSwap(id, () =>
                {
                    Step("new-app-before-in");
                    Retry(() => Directory.Move(incoming, target));
                    return 0;
                });
            }
        }
        catch (Exception failure) when (failure is not SimulatedCrash)
        {
            // Put everything back. When even that fails (target missing while the old folder is aside) the leftovers stay
            // where they are and Recover finishes the job.
            if (!Directory.Exists(target) && Directory.Exists(old))
            {
                try
                {
                    Retry(() => Directory.Move(old, target));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogError(ex, "Plugin {Kind} {Id}: could not put the old folder back; the next start repairs it", spec.Label, id);
                }
            }

            if (Directory.Exists(target) || !hadOld)
            {
                foreach (var name in carried)
                {
                    try { Directory.Move(Path.Combine(incoming, name), Path.Combine(target, name)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Recover finishes it */ }
                }

                try
                {
                    if (originSlot != null && Directory.Exists(incoming))
                    {
                        MoveDirectory(incoming, originSlot);
                    }
                    else if (originSlot != null && Directory.Exists(content))
                    {
                        MoveDirectory(content, originSlot);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "Plugin {Kind} {Id}: could not return the previous version to its slot", spec.Label, id);
                }

                TryDelete(incoming);
            }

            spec.AfterChange(id);
            throw;
        }

        Step("new-in");
        spec.AfterChange(id);
        if (hadOld)
        {
            try
            {
                MoveDirectory(old, NewPreviousSlot(spec, id));
                Trim(spec, id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The new version is live. The old folder stays next to it and is filed as a previous version by the next Recover.
                _logger?.LogWarning(ex, "Plugin {Kind} {Id}: could not file the old version under previous versions", spec.Label, id);
            }
        }
    }

    private void Step(string name) => TestHook?.Invoke(name);

    /// <summary>Self-check only: thrown from <see cref="TestHook"/> to stop a swap dead at one step, as a killed process would, without the cleanup of a failure.</summary>
    internal sealed class SimulatedCrash : Exception { }

    // Local-only folders that were already carried into an incoming folder go back to the live folder.
    private void CarryBack(PluginKindSpec spec, string incoming, string target)
    {
        foreach (var name in spec.LocalOnlyPaths)
        {
            var from = Path.Combine(incoming, name);
            var to = Path.Combine(target, name);
            if (Directory.Exists(from) && !Directory.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Retry(() => Directory.Move(from, to));
            }
        }
    }

    // ---- comparing --------------------------------------------------------------------------------------------------

    private static (int Added, int Changed, int Removed) Compare(PluginKindSpec spec, string current, string staged)
    {
        var after = Fingerprints(spec, staged);
        var before = Directory.Exists(current) ? Fingerprints(spec, current) : new Dictionary<string, string>();
        var added = after.Keys.Count(k => !before.ContainsKey(k));
        var removed = before.Keys.Count(k => !after.ContainsKey(k));
        var changed = after.Count(p => before.TryGetValue(p.Key, out var hash) && hash != p.Value);
        return (added, changed, removed);
    }

    private static Dictionary<string, string> Fingerprints(PluginKindSpec spec, string folder)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
            var first = rel.Split('/')[0];
            if (ReservedFolders.Contains(first, StringComparer.OrdinalIgnoreCase) || spec.ExcludedFromExport(rel) || !spec.AllowsFile(rel))
            {
                continue;
            }

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            result[rel] = Convert.ToHexString(SHA256.HashData(stream));
        }

        return result;
    }

    // ---- file system helpers ----------------------------------------------------------------------------------------

    /// <summary>Runs a rename again a few times: a file open inside a folder (Windows) makes the rename fail for a moment.</summary>
    private void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < RenameAttempts)
            {
                Thread.Sleep(50 << (attempt - 1));
            }
        }
    }

    /// <summary>A rename on the same volume; copy, verify every file by hash and delete the source when the volumes differ or the rename keeps failing.</summary>
    private void MoveDirectory(string source, string destination)
    {
        if (!ForceCopy && string.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(destination)), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Retry(() => Directory.Move(source, destination));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogInformation(ex, "Rename of {Source} failed; copying instead", source);
                if (Directory.Exists(destination))
                {
                    throw;
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        try
        {
            CopyVerified(source, destination);
        }
        catch
        {
            TryDelete(destination);
            throw;
        }

        Retry(() => Directory.Delete(source, recursive: true));
    }

    private static void CopyVerified(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(destination, Path.GetRelativePath(source, file));
            File.Copy(file, copy);
            if (new FileInfo(file).Length != new FileInfo(copy).Length || !Same(file, copy))
            {
                throw new IOException($"copy of '{Path.GetRelativePath(source, file)}' does not match the original");
            }
        }
    }

    private static bool Same(string a, string b)
    {
        using var first = File.OpenRead(a);
        using var second = File.OpenRead(b);
        return SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }

    private static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}
