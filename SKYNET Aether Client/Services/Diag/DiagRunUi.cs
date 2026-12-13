using System.Net;
using SKYNET.Client.Diag;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Play;
using SKYNET.Aether.Client.Ui;
namespace SKYNET.Aether.Client.Services.Diag;

/// <summary>
/// What a diagnosed run shows (the WPF launcher's two surfaces, nothing more): the muted line under the running game and, once the run ended with a problem, the "Problem detected" dialog.
/// No engine types, so the harness compiles it. Both read only what <see cref="LaunchBridge"/> took from the launcher's feed (<see cref="GameRun.Diag"/>, <see cref="GameRun.FinalDiag"/>); the wording is
/// <see cref="DiagText"/>, rendered at draw time so it follows the language.
/// </summary>
internal static class DiagRunUi
{
    /// <summary>
    /// The card line (server <c>ui-hint ui-hint--below</c>, muted, with the same text as its tooltip), or "" when the run is not diagnosed. Id <c>diag-&lt;id&gt;</c> is a harness handle, not pressable.
    /// </summary>
    public static string CardLine(GameRun run, string idPart)
    {
        if (!run.DiagOn) return "";
        var text = WebUtility.HtmlEncode(DiagText.CardLine(run.Diag));
        return "<p id=\"diag-" + idPart + "\" class=\"ui-hint ui-hint--below\" title=\"" + text + "\">" + text + "</p>";
    }

    /// <summary>
    /// True when <paramref name="dir"/> (a path read from the status file, so untrusted) is an existing local folder inside <paramref name="root"/> (the diagnostics folder): no <c>..</c>, no UNC or
    /// device prefix, compared as a full path by directory prefix (so <c>diagnostics2</c> is outside), case-insensitive, and a junction or symbolic link on the way must lead back inside the root.
    /// </summary>
    internal static bool OpenableBundle(string? dir, string root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(root)) return false;
            var p = dir.Trim();
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal)) p = p.Substring(4);
            if (p.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return false;
            if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal)) return false;
            if (p.Split('\\', '/').Contains("..")) return false;
            if (!Path.IsPathRooted(p)) return false;
            var full = Path.GetFullPath(p).TrimEnd('\\', '/');
            var realRoot = Real(Path.GetFullPath(root).TrimEnd('\\', '/'), 0);
            if (realRoot == null || !Inside(realRoot, full)) return false;
            var real = Real(full, 0);
            return real != null && Inside(realRoot, real) && Directory.Exists(real);
        }
        catch (Exception) { return false; }
    }

    private static bool Inside(string root, string path) => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The path with every junction or symbolic link on it replaced by its final target (null when one cannot be resolved or the chain is too deep).</summary>
    private static string? Real(string path, int depth)
    {
        if (depth > 8) return null;
        var rest = "";
        for (var cur = path; !string.IsNullOrEmpty(cur); cur = Path.GetDirectoryName(cur))
        {
            var attrs = File.Exists(cur) || Directory.Exists(cur) ? File.GetAttributes(cur) : (FileAttributes)(-1);
            if (attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReparsePoint) != 0)
            {
                var target = new DirectoryInfo(cur).ResolveLinkTarget(true);
                if (target == null) return null;
                return Real(Path.GetFullPath(rest.Length == 0 ? target.FullName : Path.Combine(target.FullName, rest)).TrimEnd('\\', '/'), depth + 1);
            }
            var name = Path.GetFileName(cur);
            if (name.Length == 0) break;   // the drive root
            rest = rest.Length == 0 ? name : Path.Combine(name, rest);
        }
        return path;
    }

    /// <summary>
    /// The end of a diagnosed run: a problem of medium or high confidence asks one dialog. With a report folder that still exists: the text, "a small report was saved", OPEN DIAGNOSTICS FOLDER (calls
    /// <paramref name="openFolder"/> with the folder) and CLOSE; without one: the text and CLOSE only. Anything else (not diagnosed, ok, low confidence, no readable report): nothing. UI thread.
    /// </summary>
    public static async Task ShowAsync(Modals modals, GameRun run, Action<string> openFolder)
    {
        if (run.FinalDiag is not { } d || !DiagText.ShowsDialog(d)) return;
        string Body() => DiagText.ProblemText(d.ToVerdict(), run.Name, d.WorstWasEarlier);
        var dir = d.BundleDir;
        if (!OpenableBundle(dir, DiagBundles.RootDir))
        {
            await modals.AskAsync(run.GameId, Modals.Info("Problem.Title", Body));
            return;
        }
        if (await modals.AskAsync(run.GameId, Modals.Confirm("problem", "Problem.Title", () => Body() + "\n" + Loc.T("Problem.Saved"), "Problem.Open", danger: false, cancelKey: "Common.Close")))
            openFolder(dir);
    }
}
