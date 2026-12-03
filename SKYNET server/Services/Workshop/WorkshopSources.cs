using System.IO.Compression;
using System.Text;

namespace SKYNET_server.Services.Workshop;

/// <summary>A local folder: fully qualified local path only; reparse points (symlinks, junctions) are refused, never followed.</summary>
public sealed class WorkshopFolderSource : IWorkshopSource
{
    private readonly string _root;

    public WorkshopFolderSource(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
        {
            throw new WorkshopImportException("folder path is empty");
        }

        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new WorkshopImportException("the folder must be a fully qualified local path (no relative, UNC or device paths)");
        }

        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
        {
            throw new WorkshopImportException("the folder does not exist");
        }

        if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new WorkshopImportException("the folder is a link (reparse point)");
        }

        _root = full;
    }

    public bool StripSingleTopFolder => false;

    public IEnumerable<WorkshopSourceEntry> Enumerate() => Walk(new DirectoryInfo(_root), string.Empty);

    private static IEnumerable<WorkshopSourceEntry> Walk(DirectoryInfo directory, string prefix)
    {
        foreach (var info in directory.EnumerateFileSystemInfos())
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget != null)
            {
                throw new WorkshopImportException($"link (reparse point) refused: '{WorkshopPathRules.Printable(prefix + info.Name)}'");
            }

            var relative = prefix + info.Name;
            if (info is DirectoryInfo child)
            {
                yield return new WorkshopSourceEntry { RawPath = relative + "/", IsDirectory = true };
                foreach (var nested in Walk(child, relative + "/"))
                {
                    yield return nested;
                }
            }
            else if (info is FileInfo file)
            {
                yield return new WorkshopSourceEntry
                {
                    RawPath = relative,
                    DeclaredSize = file.Length,
                    Open = () =>
                    {
                        file.Refresh();
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            throw new WorkshopImportException($"link (reparse point) refused: '{WorkshopPathRules.Printable(relative)}'");
                        }

                        return new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
                    }
                };
            }
        }
    }

    public void Dispose() { }
}

/// <summary>A zip file: names are decoded as UTF-8, unix symlink/special entries refused, header sizes only compared, never trusted.</summary>
public sealed class WorkshopZipSource : IWorkshopSource
{
    private readonly FileStream _stream;
    private readonly ZipArchive _archive;
    private readonly List<WorkshopZipHeader> _headers;

    public WorkshopZipSource(string path, WorkshopLimits limits)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new WorkshopImportException("the zip file does not exist");
        }

        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            _headers = WorkshopZipHeaders.Read(_stream, limits.MaxEntries);
            _archive = new ZipArchive(_stream, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
            if (_archive.Entries.Count > limits.MaxEntries || _archive.Entries.Count != _headers.Count)
            {
                throw new WorkshopImportException($"too many entries (limit {limits.MaxEntries})");
            }
        }
        catch (InvalidDataException)
        {
            _stream.Dispose();
            throw new WorkshopImportException("the file is not a valid zip");
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    public bool StripSingleTopFolder => true;

    public IEnumerable<WorkshopSourceEntry> Enumerate()
    {
        var index = -1;
        foreach (var entry in _archive.Entries)
        {
            var header = _headers[++index];
            if (header.Encrypted)
            {
                throw new WorkshopImportException($"encrypted entry refused: '{WorkshopPathRules.Printable(entry.FullName)}'");
            }

            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType != 0 && unixType != 0x8000 && unixType != 0x4000)
            {
                throw new WorkshopImportException($"symlink or special file refused: '{WorkshopPathRules.Printable(entry.FullName)}'");
            }

            if ((entry.ExternalAttributes & 0x400) != 0)
            {
                throw new WorkshopImportException($"link (reparse point) refused: '{WorkshopPathRules.Printable(entry.FullName)}'");
            }

            var isDirectory = entry.FullName.EndsWith('/') || unixType == 0x4000;
            var captured = entry;
            yield return new WorkshopSourceEntry
            {
                RawPath = entry.FullName,
                IsDirectory = isDirectory,
                DeclaredSize = isDirectory ? -1 : entry.Length,
                CompressedSize = isDirectory ? -1 : Math.Max(1, entry.CompressedLength),
                ExpectedCrc32 = isDirectory ? null : header.Crc32,
                Open = () =>
                {
                    try
                    {
                        return captured.Open();
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        throw new WorkshopImportException($"cannot read entry '{WorkshopPathRules.Printable(captured.FullName)}' (encrypted or corrupt)");
                    }
                }
            };
        }
    }

    public void Dispose()
    {
        _archive.Dispose();
        _stream.Dispose();
    }
}
