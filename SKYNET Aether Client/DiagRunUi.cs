using System.Net;
using SKYNET.Client.Diag;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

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
    /// The end of a diagnosed run: a problem of medium or high confidence asks one dialog. With a report folder that still exists: the text, "a small report was saved", OPEN DIAGNOSTICS FOLDER (calls
    /// <paramref name="openFolder"/> with the folder) and CLOSE; without one: the text and CLOSE only. Anything else (not diagnosed, ok, low confidence, no readable report): nothing. UI thread.
    /// </summary>
    public static async Task ShowAsync(Modals modals, GameRun run, Action<string> openFolder)
    {
        if (run.FinalDiag is not { } d || !DiagText.ShowsDialog(d)) return;
        string Body() => DiagText.ProblemText(d.ToVerdict(), run.Name, d.WorstWasEarlier);
        var dir = d.BundleDir;
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            await modals.AskAsync(run.GameId, Modals.Info("Problem.Title", Body));
            return;
        }
        if (await modals.AskAsync(run.GameId, Modals.Confirm("problem", "Problem.Title", () => Body() + "\n" + Loc.T("Problem.Saved"), "Problem.Open", danger: false, cancelKey: "Common.Close")))
            openFolder(dir);
    }
}
