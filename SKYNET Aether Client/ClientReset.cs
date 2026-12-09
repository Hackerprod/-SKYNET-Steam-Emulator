using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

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

/// <summary>
/// The launcher's "reset client" (App.ResetClientData): the temporary data folder always, the data folder only when asked. Game files and server data are never touched. The folders are
/// parameters (the shell passes the real ones, a test its own); nothing else is deleted. A folder that is a drive root, has no parent or is a user or system folder (the profile, Documents,
/// AppData, Windows, Program Files, the temp folder itself) is refused: a wrong SKYNET_CLIENT_DIR must not become a recursive delete of it. Pool thread.
/// </summary>
internal static class ClientReset
{
    public static List<ResetLine> Run(string tempDir, string dataDir, bool removeConfiguration)
    {
        var report = new List<ResetLine> { Delete(tempDir, "Reset.TempData") };
        report.Add(removeConfiguration ? Delete(dataDir, "Reset.ConfigLogs") : new ResetLine("Reset.ConfigLogs", ResetOutcome.Kept));
        return report;
    }

    private static ResetLine Delete(string path, string descriptionKey)
    {
        if (IsUnsafe(path)) return new ResetLine(descriptionKey, ResetOutcome.Refused, path);
        try
        {
            Directory.Delete(path, recursive: true);
            return new ResetLine(descriptionKey, ResetOutcome.Removed);
        }
        catch (DirectoryNotFoundException) { return new ResetLine(descriptionKey, ResetOutcome.NotFound); }
        catch (Exception ex) { return new ResetLine(descriptionKey, ResetOutcome.Failed, ex.Message); }
    }

    /// <summary>True for an empty or relative path, a drive or UNC root, and the folders listed in the class comment.</summary>
    internal static bool IsUnsafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return true;
        var full = Norm(path);
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root) || string.Equals(root.TrimEnd('\\', '/'), full, StringComparison.OrdinalIgnoreCase) || Directory.GetParent(full) is null) return true;
        foreach (var f in Protected())
            if (!string.IsNullOrWhiteSpace(f) && string.Equals(Norm(f), full, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');

    private static IEnumerable<string> Protected()
    {
        foreach (var f in new[]
        {
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
        })
            yield return Environment.GetFolderPath(f);
        yield return Path.GetTempPath();
        yield return Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
    }
}
