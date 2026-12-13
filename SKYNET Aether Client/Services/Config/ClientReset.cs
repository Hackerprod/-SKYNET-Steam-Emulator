using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Config;

internal enum ResetOutcome { Removed, NotFound, Failed, Refused, Kept }

/// <summary>One line of the reset report: which thing (a <c>Reset.*</c> description key), what happened, and the OS message of a failure or the refused path.</summary>
internal sealed record ResetLine(string DescriptionKey, ResetOutcome Outcome, string? Detail = null)
{
    /// <summary>The line as a message, rendered when it is shown (so it follows the language).</summary>
    public LocText Text => Outcome switch
    {
        ResetOutcome.Removed => new LocText("Reset.Removed", new LocText(DescriptionKey)),
        ResetOutcome.NotFound => new LocText("Reset.NotFound", new LocText(DescriptionKey)),
        ResetOutcome.Kept => new LocText("Reset.Kept", new LocText(DescriptionKey)),
        ResetOutcome.Refused => new LocText("Reset.Failed", new LocText(DescriptionKey), new LocText("Client.Reset.Refused", Detail ?? "")),
        _ => new LocText("Reset.Failed", new LocText(DescriptionKey), Detail ?? ""),
    };
}

/// <summary>Which of the client's two folders a path must be to be deleted.</summary>
internal enum ResetKind { Temp, Data }

/// <summary>
/// The launcher's "reset client" (App.ResetClientData): the temporary data folder always, the data folder only when asked. Game files and server data are never touched. The folders are
/// parameters (the shell passes the real ones, a test its own). Instead of a list of folders that must never be deleted, a folder is deletable only when it IS the expected one, by
/// construction: the path is canonicalised first (a <c>\\?\</c>, <c>\\?\UNC\</c> or <c>\\.\</c> prefix stripped, then <c>GetFullPath</c>, trailing separators trimmed; it must be a fully
/// qualified drive or UNC path with a parent), its last name must be <c>SKYNETSteamClient</c> (the temp folder) or <c>client</c> (the data folder, <c>%APPDATA%\SKYNET\client</c>; a
/// <c>SKYNET_CLIENT_DIR</c> copy must keep that name to be reset), and a data folder that has any content must hold at least one of the client's own files or folders (<c>config.json*</c>,
/// <c>launcher.log*</c>, <c>aether-client.log*</c>, <c>aether-signed-out*</c>, <c>aether-run</c>, <c>diagnostics</c>): a foreign <c>client</c> folder is refused, but one that holds a <c>config.json</c> is deleted. An empty or missing
/// folder is fine. The canonical string that was checked is the one that is deleted; a junction or link in that place is removed, never its target's content. Pool thread.
/// </summary>
internal static class ClientReset
{
    public const string TempLeaf = "SKYNETSteamClient";
    public const string DataLeaf = "client";

    public static List<ResetLine> Run(string tempDir, string dataDir, bool removeConfiguration)
    {
        var report = new List<ResetLine> { Delete(tempDir, "Reset.TempData", ResetKind.Temp) };
        report.Add(removeConfiguration ? Delete(dataDir, "Reset.ConfigLogs", ResetKind.Data) : new ResetLine("Reset.ConfigLogs", ResetOutcome.Kept));
        return report;
    }

    private static ResetLine Delete(string path, string descriptionKey, ResetKind kind)
    {
        if (!Check(path, kind, out var canonical)) return new ResetLine(descriptionKey, ResetOutcome.Refused, path);
        try
        {
            Directory.Delete(canonical, recursive: true);
            return new ResetLine(descriptionKey, ResetOutcome.Removed);
        }
        catch (DirectoryNotFoundException) { return new ResetLine(descriptionKey, ResetOutcome.NotFound); }
        catch (Exception ex) { return new ResetLine(descriptionKey, ResetOutcome.Failed, ex.Message); }
    }

    /// <summary>True when <paramref name="path"/> may be deleted as this kind of folder (see the class comment). Touches the disk only to list a data folder's top-level names.</summary>
    internal static bool IsExpected(string? path, ResetKind kind) => Check(path, kind, out _);

    private static bool Check(string? path, ResetKind kind, out string canonical)
    {
        canonical = "";
        var full = Canonical(path);
        if (full is null) return false;
        var leaf = Path.GetFileName(full);
        if (!string.Equals(leaf, kind == ResetKind.Temp ? TempLeaf : DataLeaf, StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(Path.GetDirectoryName(full))) return false;   // a drive root or a UNC share root has no parent
        if (kind == ResetKind.Data && !HoldsOnlyOursOrNothing(full)) return false;
        canonical = full;
        return true;
    }

    /// <summary>The fully qualified path without an extended prefix and without a trailing separator, or null when it is not one (relative, drive-relative, a device name).</summary>
    internal static string? Canonical(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var p = StripPrefix(path);
            if (!Path.IsPathFullyQualified(p)) return null;
            var full = StripPrefix(Path.GetFullPath(p)).TrimEnd('\\', '/');
            return full.Length == 0 || !Path.IsPathFullyQualified(full) ? null : full;
        }
        catch (Exception) { return null; }
    }

    private static string StripPrefix(string p)
    {
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + p[8..];
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal)) return p[4..];
        return p;
    }

    private static bool HoldsOnlyOursOrNothing(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return true;
            var any = false;
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                any = true;
                if (IsOwn(Path.GetFileName(entry))) return true;
            }
            return !any;
        }
        catch (Exception) { return false; }
    }

    private static bool IsOwn(string name) =>
        name.Equals("aether-run", StringComparison.OrdinalIgnoreCase) || name.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("config.json", StringComparison.OrdinalIgnoreCase) || name.StartsWith("launcher.log", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("aether-client.log", StringComparison.OrdinalIgnoreCase) || name.Equals("aether-signed-out", StringComparison.OrdinalIgnoreCase)
        || name.Equals("aether-signed-out.lock", StringComparison.OrdinalIgnoreCase) || name.Equals("aether-signed-out.tmp", StringComparison.OrdinalIgnoreCase);
}
