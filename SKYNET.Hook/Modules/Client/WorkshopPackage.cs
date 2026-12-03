using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Safe extraction of a hosted Workshop package (a zip the server packaged). The server validated it already, but nothing from the server is trusted here: every entry name is validated again with the
/// same rules, only regular files are accepted (no symlink/reparse entries), limits are counted on the bytes really inflated, files are created with CreateNew inside a fresh temp directory
/// and the full destination path must stay under MAX_PATH. On any problem the temp directory is removed and nothing else is touched.
/// Integrity: the net472 ZipArchive verifies neither the CRC-32 of an entry nor the encryption flag, so integrity rests on the SHA-256 of the whole package, which the caller verifies BEFORE extracting.
/// ZipArchive loads the whole central directory when it opens, so the entry count is read from the end-of-central-directory record first and a package over the limit is refused unopened.
/// </summary>
internal static class WorkshopPackage
{
    internal sealed class Limits
    {
        public int MaxEntries = 5000, MaxRelativePath = 150, MaxFullPath = 258;
        public long MaxFileBytes = 64L * 1024 * 1024, MaxTotalBytes = 256L * 1024 * 1024, RatioMinBytes = 1024 * 1024;
        public double MaxEntryRatio = 100, MaxGlobalRatio = 50;
    }

    internal sealed class PackageException : Exception { public PackageException(string m) : base(m) { } }

    private static readonly HashSet<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".lua", ".txt", ".md", ".json" };
    private static readonly HashSet<string> ExecutableLike = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "dll", "bat", "cmd", "com", "ps1", "psm1", "vbs", "vbe", "js", "jse", "wsf", "wsh", "lnk", "scr", "msi", "msp", "vpk", "cpl", "hta", "jar", "pif", "reg", "sys", "drv", "ocx", "url", "scf", "sh", "py", "so", "dylib", "html", "htm", "svg", "css",
    };
    private static readonly string[] Reserved = BuildReserved();
    private static string[] BuildReserved()
    {
        var l = new List<string> { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$" };
        for (var i = 0; i <= 9; i++) { l.Add("COM" + i); l.Add("LPT" + i); }
        foreach (var sup in new[] { "¹", "²", "³" }) { l.Add("COM" + sup); l.Add("LPT" + sup); }
        return l.ToArray();
    }

    /// <summary>Validates and normalizes (NFC) one relative entry name, separator '/'.</summary>
    internal static string NormalizeName(string raw, bool isDirectory)
    {
        if (string.IsNullOrEmpty(raw)) throw new PackageException("empty entry name");
        string n;
        try { n = raw.Normalize(NormalizationForm.FormC); } catch (ArgumentException) { throw new PackageException("invalid Unicode in an entry name"); }
        if (isDirectory) { n = n.TrimEnd('/'); if (n.Length == 0) throw new PackageException("absolute or empty entry name"); }
        foreach (var c in n)
        {
            if (c == '\\') throw new PackageException("backslash in an entry name");
            if (c == ':') throw new PackageException("':' (drive letter or stream) in an entry name");
            if (c < 0x20 || c == 0x7F || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*') throw new PackageException("illegal character in an entry name");
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.Control || cat == UnicodeCategory.OtherNotAssigned || cat == UnicodeCategory.PrivateUse || (c >= '‪' && c <= '‮') || (c >= '⁦' && c <= '⁩') || c == '‎' || c == '‏' || c == '﻿')
                throw new PackageException("control or invisible character in an entry name");
        }
        if (n[0] == '/') throw new PackageException("absolute entry name");
        foreach (var seg in n.Split('/'))
        {
            if (seg.Length == 0) throw new PackageException("empty path segment");
            if (seg == "." || seg == "..") throw new PackageException("'.' or '..' path segment");
            if (System.Text.RegularExpressions.Regex.IsMatch(seg, "~[0-9]")) throw new PackageException("8.3 short-name alias");
            var last = seg[seg.Length - 1];
            if (last == '.' || last == ' ') throw new PackageException("segment ends with a dot or a space");
            var dot = seg.IndexOf('.');
            var stem = (dot < 0 ? seg : seg.Substring(0, dot)).TrimEnd(' ');
            foreach (var r in Reserved) if (string.Equals(stem, r, StringComparison.OrdinalIgnoreCase)) throw new PackageException("reserved device name");
        }
        return n;
    }

    internal static void RequireAllowedFile(string path)
    {
        var name = path.Substring(path.LastIndexOf('/') + 1);
        if (name.StartsWith(".", StringComparison.Ordinal) && name.IndexOf('.', 1) < 0)
        {
            if (ExecutableLike.Contains(name.Substring(1))) throw new PackageException("file type not allowed");
            return;
        }
        var dot = name.LastIndexOf('.');
        if (dot < 0) return;
        if (!AllowedExtensions.Contains(name.Substring(dot))) throw new PackageException("file type not allowed");
    }

    internal static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch (FileNotFoundException) { return false; } catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Deletes a directory tree without ever following a link: a reparse point (junction, symlink) is removed itself, its target is never entered.</summary>
    internal static void SafeDelete(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var di = new DirectoryInfo(dir);
        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) { di.Delete(); return; }
        foreach (var f in di.GetFileSystemInfos())
        {
            if ((f.Attributes & FileAttributes.ReparsePoint) != 0) { if (f is DirectoryInfo) ((DirectoryInfo)f).Delete(); else { f.Attributes = FileAttributes.Normal; f.Delete(); } }
            else if (f is DirectoryInfo sub) SafeDelete(sub.FullName);
            else { if ((f.Attributes & FileAttributes.ReadOnly) != 0) f.Attributes = FileAttributes.Normal; f.Delete(); }
        }
        di.Delete();
    }

    internal static string Sha256Hex(string file, CancellationToken ct)
    {
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = SHA256.Create())
        {
            var buf = new byte[81920]; int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0) { ct.ThrowIfCancellationRequested(); sha.TransformBlock(buf, 0, n, null, 0); }
            sha.TransformFinalBlock(buf, 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    /// <summary>Entry count from the end-of-central-directory record (0xFFFF = zip64: refused as too many). Not a valid zip -> InvalidDataException.</summary>
    internal static int EocdEntries(FileStream fs)
    {
        var len = fs.Length; var n = (int)Math.Min(len, 22 + 65535);
        if (n < 22) throw new InvalidDataException("not a zip");
        var b = new byte[n]; fs.Position = len - n; var got = 0; while (got < n) { var r = fs.Read(b, got, n - got); if (r <= 0) break; got += r; }
        for (var i = n - 22; i >= 0; i--)
            if (b[i] == 0x50 && b[i + 1] == 0x4B && b[i + 2] == 5 && b[i + 3] == 6) { var c = b[i + 10] | (b[i + 11] << 8); fs.Position = 0; return c == 0xFFFF ? int.MaxValue : c; }
        throw new InvalidDataException("no end-of-central-directory record");
    }

    /// <summary>
    /// Extracts zipFile into the NEW directory tmpDir (it must not exist). finalDir is only used to check that the destination paths of the final location stay short enough.
    /// Returns the number of bytes written. On any failure tmpDir is removed and the exception (PackageException, InvalidDataException, IOException, OperationCanceledException) propagates.
    /// </summary>
    internal static long Extract(string zipFile, string tmpDir, string finalDir, Limits lim, CancellationToken ct)
    {
        if (Directory.Exists(tmpDir) || File.Exists(tmpDir)) throw new PackageException("the temp directory exists");
        Directory.CreateDirectory(tmpDir);
        try
        {
            if (IsReparse(tmpDir)) throw new PackageException("the temp directory is a reparse point");
            var tmpFull = Path.GetFullPath(tmpDir).TrimEnd('\\') + "\\";
            var finalFull = Path.GetFullPath(finalDir).TrimEnd('\\') + "\\";
            long total = 0, totalCompressed = 0;
            using (var fs = new FileStream(zipFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
            if (EocdEntries(fs) > lim.MaxEntries) throw new PackageException("too many entries");
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false, Encoding.UTF8))
            {
                // pass 1: names, kinds, counts (nothing is written yet)
                var files = new List<KeyValuePair<string, ZipArchiveEntry>>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var count = 0;
                foreach (var e in zip.Entries)
                {
                    if (++count > lim.MaxEntries) throw new PackageException("too many entries");
                    var isDir = e.FullName.EndsWith("/", StringComparison.Ordinal);
                    var attr = e.ExternalAttributes;
                    var unixType = (attr >> 16) & 0xF000;
                    if ((attr & 0x400) != 0) throw new PackageException("reparse-point entry");
                    if (unixType != 0 && unixType != 0x8000 && !(isDir && unixType == 0x4000)) throw new PackageException("non-regular entry (symlink or special file)");
                    var name = NormalizeName(e.FullName, isDir);
                    if (isDir) { if (e.Length != 0) throw new PackageException("directory entry with data"); folders.Add(name); continue; }
                    if ((attr & 0x10) != 0) throw new PackageException("directory attribute on a file entry");
                    if (name.Length > lim.MaxRelativePath) throw new PackageException("path too long");
                    RequireAllowedFile(name);
                    if (!seen.Add(name)) throw new PackageException("duplicate entry (case-insensitive)");
                    if (e.Length > lim.MaxFileBytes) throw new PackageException("file too large");
                    var rel = name.Replace('/', '\\');
                    if (tmpFull.Length + rel.Length > lim.MaxFullPath || finalFull.Length + rel.Length > lim.MaxFullPath) throw new PackageException("destination path too long");
                    for (var i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1)) folders.Add(name.Substring(0, i));
                    files.Add(new KeyValuePair<string, ZipArchiveEntry>(name, e));
                }
                if (files.Count == 0) throw new PackageException("the package has no files");
                foreach (var f in seen) if (folders.Contains(f)) throw new PackageException("a name is both a file and a folder");
                // pass 2: write
                var buf = new byte[81920];
                foreach (var kv in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var dest = Path.GetFullPath(Path.Combine(tmpDir, kv.Key.Replace('/', '\\')));
                    if (!dest.StartsWith(tmpFull, StringComparison.OrdinalIgnoreCase)) throw new PackageException("destination outside the temp directory");
                    var parent = Path.GetDirectoryName(dest)!;
                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                    if (IsReparse(parent)) throw new PackageException("a parent directory is a reparse point");
                    long written = 0; var comp = kv.Value.CompressedLength; totalCompressed += comp;
                    using (var outFile = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var input = kv.Value.Open())
                    {
                        int n;
                        while ((n = input.Read(buf, 0, buf.Length)) > 0)
                        {
                            written += n; total += n;
                            if (written > lim.MaxFileBytes) throw new PackageException("file too large (inflated)");
                            if (total > lim.MaxTotalBytes) throw new PackageException("package too large (inflated)");
                            if (comp > 0 && written >= lim.RatioMinBytes && written > comp * lim.MaxEntryRatio) throw new PackageException("compression ratio of an entry too high");
                            if (totalCompressed > 0 && total >= lim.RatioMinBytes && total > totalCompressed * lim.MaxGlobalRatio) throw new PackageException("compression ratio of the package too high");
                            outFile.Write(buf, 0, n);
                            if ((written & 0xFFFFF) < buf.Length) ct.ThrowIfCancellationRequested();
                        }
                    }
                    if (written != kv.Value.Length) throw new PackageException("an entry does not match its declared size");
                }
            }
            }
            return total;
        }
        catch
        {
            try { SafeDelete(tmpDir); } catch { }
            throw;
        }
    }
}
