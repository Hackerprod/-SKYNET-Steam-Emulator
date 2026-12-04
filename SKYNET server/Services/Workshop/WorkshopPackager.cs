using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SKYNET_server.Services.Workshop;

/// <summary>One file or directory offered by a source (folder, zip, steamcmd output) before validation.</summary>
public sealed class WorkshopSourceEntry
{
    public string RawPath { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    /// <summary>Size claimed by the source (zip header); -1 when unknown. Never trusted, only compared with what really inflates.</summary>
    public long DeclaredSize { get; init; } = -1;
    /// <summary>Compressed size from the zip header; -1 for plain files (no ratio rule).</summary>
    public long CompressedSize { get; init; } = -1;
    /// <summary>CRC-32 the source recorded for the content; the inflated bytes must match it (catches a header that lies about the size).</summary>
    public uint? ExpectedCrc32 { get; init; }
    public Func<Stream> Open { get; init; } = () => Stream.Null;
}

public interface IWorkshopSource : IDisposable
{
    /// <summary>A zip that wraps everything in one top-level folder has that folder stripped.</summary>
    bool StripSingleTopFolder { get; }
    IEnumerable<WorkshopSourceEntry> Enumerate();
}

public sealed record WorkshopPackageFile(string Path, long Size, string Sha256);

public sealed class WorkshopPackageResult
{
    public string PackagePath { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public long PackageSize { get; init; }
    public string PackageSha256 { get; init; } = string.Empty;
    public long TotalSize { get; init; }
    public int FileCount { get; init; }
    public List<WorkshopPackageFile> Files { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    /// <summary>First bytes of a root LICENSE file, for the admin review screen.</summary>
    public string LicenseText { get; init; } = string.Empty;
    /// <summary>Names of files dropped because their type is not allowed (only with the skip option); bounded to <see cref="WorkshopPackager.MaxDroppedListed"/>.</summary>
    public List<string> DroppedFiles { get; init; } = new();
    /// <summary>How many files were dropped in total (may exceed the listed names).</summary>
    public int DroppedCount { get; init; }
}

/// <summary>
/// The only writer of package.zip. Takes entries from any source, applies every rule, and writes a deterministic zip
/// (sorted entries, fixed timestamp, fixed attributes, UTF-8 flag on non-ASCII names) plus manifest.json.
/// All limits are counted on the bytes really inflated, never on header sizes.
/// </summary>
public static class WorkshopPackager
{
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const int UnixRegularFile0644 = 0x81A4;
    private static readonly string[] EntryScriptNames =
    {
        "hero_selection.lua", "bot_generic.lua", "ability_item_usage_generic.lua", "item_purchase_generic.lua"
    };

    public const int MaxDroppedListed = 50;

    /// <summary>
    /// With <paramref name="skipDisallowed"/> an entry whose type is not allowed is dropped (never opened, never written) and
    /// recorded in the manifest; every other rule (names, links, sizes, bombs, encryption) still refuses the whole import.
    /// </summary>
    public static WorkshopPackageResult Build(IWorkshopSource source, string kind, string outputDir, int revision, WorkshopLimits limits, bool skipDisallowed = false)
    {
        Directory.CreateDirectory(outputDir);
        var packagePath = Path.Combine(outputDir, "package.zip");
        var manifestPath = Path.Combine(outputDir, "manifest.json");

        // 1. Collect and validate every name before reading any content.
        var raw = new List<WorkshopSourceEntry>();
        foreach (var entry in source.Enumerate())
        {
            if (raw.Count >= limits.MaxEntries)
            {
                throw new WorkshopImportException($"too many entries (limit {limits.MaxEntries})");
            }

            raw.Add(entry);
        }

        var files = new List<(string Path, WorkshopSourceEntry Entry)>();
        var directories = new List<string>();
        foreach (var entry in raw)
        {
            var normalized = WorkshopPathRules.NormalizeRelativePath(entry.RawPath, entry.IsDirectory);
            if (entry.IsDirectory)
            {
                directories.Add(normalized);
            }
            else
            {
                files.Add((normalized, entry));
            }
        }

        if (source.StripSingleTopFolder && files.Count > 0)
        {
            var first = files[0].Path;
            var slash = first.IndexOf('/');
            if (slash > 0)
            {
                var prefix = first[..(slash + 1)];
                if (files.All(f => f.Path.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    files = files.Select(f => (f.Path[prefix.Length..], f.Entry)).ToList();
                }
            }
        }

        if (files.Count == 0)
        {
            throw new WorkshopImportException("the package has no files");
        }

        var droppedAll = new List<string>();
        var droppedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long droppedDeclared = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, entry) in files)
        {
            if (path.Length > limits.MaxRelativePath)
            {
                throw new WorkshopImportException($"path longer than {limits.MaxRelativePath} characters: '{WorkshopPathRules.Printable(path)}'");
            }

            if (skipDisallowed && !WorkshopPathRules.IsAllowedFile(path))
            {
                // The data of a skipped entry is never opened or read (so its CRC, bomb ratio or corruption are not evaluated:
                // it cannot reach the package). Its name and declared size still obey the hard rules.
                if (!droppedSeen.Add(path))
                {
                    throw new WorkshopImportException($"duplicate entry (case-insensitive): '{WorkshopPathRules.Printable(path)}'");
                }

                if (entry.DeclaredSize > limits.MaxFileBytes)
                {
                    throw new WorkshopImportException($"file too large: '{WorkshopPathRules.Printable(path)}'");
                }

                if (entry.DeclaredSize > 0 && (droppedDeclared += entry.DeclaredSize) > limits.MaxTotalBytes)
                {
                    throw new WorkshopImportException($"package too large (limit {limits.MaxTotalBytes} bytes)");
                }

                droppedAll.Add(WorkshopPathRules.Printable(path));
                continue;
            }

            WorkshopPathRules.RequireAllowedFile(path);
            if (!seen.Add(path))
            {
                throw new WorkshopImportException($"duplicate entry (case-insensitive): '{WorkshopPathRules.Printable(path)}'");
            }

            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                folders.Add(path[..i]);
            }
        }

        if (droppedAll.Count > 0)
        {
            var droppedSet = new HashSet<string>(files.Where(f => !WorkshopPathRules.IsAllowedFile(f.Path)).Select(f => f.Path), StringComparer.Ordinal);
            files = files.Where(f => !droppedSet.Contains(f.Path)).ToList();
            if (files.Count == 0)
            {
                throw new WorkshopImportException($"nothing is left after skipping {droppedAll.Count} file(s) of types that are not allowed");
            }
        }

        foreach (var path in seen)
        {
            if (folders.Contains(path))
            {
                throw new WorkshopImportException($"'{WorkshopPathRules.Printable(path)}' is both a file and a folder");
            }
        }

        if (string.Equals(kind, WorkshopConstants.KindBotScript, StringComparison.Ordinal) &&
            !files.Any(f => f.Path.IndexOf('/') < 0 && f.Path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)))
        {
            throw new WorkshopImportException("a bot script needs at least one .lua file in the root" +
                (droppedAll.Count > 0 ? $" (after skipping {droppedAll.Count} file(s) of types that are not allowed)" : string.Empty));
        }

        var warnings = new List<string>();
        if (string.Equals(kind, WorkshopConstants.KindBotScript, StringComparison.Ordinal) && !files.Any(f => IsDocumentedEntryScript(f.Path)))
        {
            warnings.Add("none of the documented entry scripts (hero_selection.lua, bot_generic.lua, ability_item_usage_generic.lua, item_purchase_generic.lua, mode_*_generic.lua, team_desc_*, bot_<hero>.lua) is in the root");
        }

        // 2. Stream every file through the counters into the deterministic zip.
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        var infos = new List<WorkshopPackageFile>(files.Count);
        long totalInflated = 0;
        long totalCompressed = 0;
        var licenseText = string.Empty;
        var tmpPackage = packagePath + ".tmp";
        try
        {
            using (var output = new FileStream(tmpPackage, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                var buffer = new byte[81920];
                foreach (var (path, entry) in files)
                {
                    if (entry.DeclaredSize > limits.MaxFileBytes)
                    {
                        throw new WorkshopImportException($"file too large: '{WorkshopPathRules.Printable(path)}'");
                    }

                    if (entry.CompressedSize > 0)
                    {
                        totalCompressed += entry.CompressedSize;
                    }

                    var captureLicense = IsLicenseName(path);
                    using var capture = captureLicense ? new MemoryStream() : null;
                    var crc = new WorkshopCrc32();
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var target = zip.CreateEntry(path, CompressionLevel.Optimal);
                    target.LastWriteTime = FixedTime;
                    target.ExternalAttributes = UnixRegularFile0644 << 16;
                    long count = 0;
                    try
                    {
                        using var input = entry.Open();
                        using var sink = target.Open();
                        int read;
                        // Full buffers only: the compressed bytes must not depend on how the source chunks its reads.
                        while ((read = ReadFull(input, buffer)) > 0)
                        {
                            count += read;
                            totalInflated += read;
                            if (count > limits.MaxFileBytes)
                            {
                                throw new WorkshopImportException($"file too large: '{WorkshopPathRules.Printable(path)}'");
                            }

                            if (totalInflated > limits.MaxTotalBytes)
                            {
                                throw new WorkshopImportException($"package too large (limit {limits.MaxTotalBytes} bytes)");
                            }

                            if (entry.DeclaredSize >= 0 && count > entry.DeclaredSize)
                            {
                                throw new WorkshopImportException($"entry '{WorkshopPathRules.Printable(path)}' inflates beyond its declared size");
                            }

                            if (entry.CompressedSize > 0 && count >= limits.RatioMinBytes && count > entry.CompressedSize * limits.MaxEntryRatio)
                            {
                                throw new WorkshopImportException($"compression ratio too high in '{WorkshopPathRules.Printable(path)}' (zip bomb)");
                            }

                            if (totalCompressed > 0 && totalInflated >= limits.RatioMinBytes && totalInflated > totalCompressed * limits.MaxGlobalRatio)
                            {
                                throw new WorkshopImportException("global compression ratio too high (zip bomb)");
                            }

                            sink.Write(buffer, 0, read);
                            hash.AppendData(buffer, 0, read);
                            crc.Append(buffer, 0, read);
                            if (capture != null && capture.Length < 16 * 1024)
                            {
                                capture.Write(buffer, 0, (int)Math.Min(read, 16 * 1024 - capture.Length));
                            }
                        }
                    }
                    catch (InvalidDataException)
                    {
                        throw new WorkshopImportException($"corrupt zip entry '{WorkshopPathRules.Printable(path)}'");
                    }

                    if (entry.DeclaredSize >= 0 && count != entry.DeclaredSize)
                    {
                        throw new WorkshopImportException($"entry '{WorkshopPathRules.Printable(path)}' does not match its declared size");
                    }

                    if (entry.ExpectedCrc32.HasValue && crc.Value != entry.ExpectedCrc32.Value)
                    {
                        throw new WorkshopImportException($"entry '{WorkshopPathRules.Printable(path)}' does not match its recorded CRC-32 (truncated or lying header)");
                    }

                    infos.Add(new WorkshopPackageFile(path, count, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()));
                    if (capture != null && licenseText.Length == 0)
                    {
                        licenseText = Encoding.UTF8.GetString(capture.ToArray());
                    }
                }
            }

            File.Move(tmpPackage, packagePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmpPackage); } catch { /* best effort */ }
            throw;
        }

        string packageSha;
        long packageSize;
        using (var stream = File.OpenRead(packagePath))
        {
            packageSize = stream.Length;
            packageSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        var fileList = infos.Select(f => new { path = f.Path, size = f.Size, sha256 = f.Sha256 }).ToArray();
        // The dropped fields exist only when something was dropped: otherwise the manifest is byte-identical to the one without the option.
        object manifest = droppedAll.Count == 0
            ? new { rev = revision, kind, fileCount = infos.Count, totalSize = totalInflated, packageSize, packageSha256 = packageSha, files = fileList }
            : new { rev = revision, kind, fileCount = infos.Count, totalSize = totalInflated, packageSize, packageSha256 = packageSha, files = fileList, droppedCount = droppedAll.Count, dropped = droppedAll.Take(MaxDroppedListed).ToArray() };
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        return new WorkshopPackageResult
        {
            PackagePath = packagePath,
            ManifestPath = manifestPath,
            PackageSize = packageSize,
            PackageSha256 = packageSha,
            TotalSize = totalInflated,
            FileCount = infos.Count,
            Files = infos,
            Warnings = warnings,
            LicenseText = licenseText,
            DroppedFiles = droppedAll.Take(MaxDroppedListed).ToList(),
            DroppedCount = droppedAll.Count
        };
    }

    private static int ReadFull(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static bool IsDocumentedEntryScript(string path)
    {
        if (path.IndexOf('/') >= 0)
        {
            return false;
        }

        foreach (var name in EntryScriptNames)
        {
            if (string.Equals(path, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var lower = path.ToLowerInvariant();
        return (lower.StartsWith("mode_", StringComparison.Ordinal) && lower.EndsWith("_generic.lua", StringComparison.Ordinal)) ||
               lower.StartsWith("team_desc_", StringComparison.Ordinal) ||
               (lower.StartsWith("bot_", StringComparison.Ordinal) && lower.EndsWith(".lua", StringComparison.Ordinal));
    }

    private static bool IsLicenseName(string path) =>
        path.IndexOf('/') < 0 &&
        (path.Equals("LICENSE", StringComparison.OrdinalIgnoreCase) || path.Equals("LICENSE.txt", StringComparison.OrdinalIgnoreCase) ||
         path.Equals("LICENSE.md", StringComparison.OrdinalIgnoreCase) || path.Equals("COPYING", StringComparison.OrdinalIgnoreCase));
}
