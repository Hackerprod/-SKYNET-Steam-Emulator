using System.Linq;
using SKYNET.Client.Services;

namespace SKYNET.Client.Diag;

/// <summary>
/// The wording of a diagnosed run for a front end that has no WPF window: the muted card line and the body of the "Problem detected" dialog. WPF-free, linked into the Aether client. The text and
/// the keys are those of <c>MainWindow.OnDiagStatus</c>, <c>ProblemText</c> and <c>ConfidenceWord</c> (the WPF window keeps its own copy until it is retired); every text renders from its code, so it
/// follows the interface language.
/// </summary>
public static class DiagText
{
    /// <summary>The dialog appears for a finished run with a problem of medium or high confidence; a "low" verdict stays on the card line and in the report.</summary>
    public static bool ShowsDialog(DiagStatus s) => s.Finished && s.State != VerdictState.Ok && s.State != DiagStatus.Watching && s.Confidence != "low";

    /// <summary>The muted line under the running game: "Diagnosing..." until the first verdict, then ok, the verdict sentence, or the sentence with its confidence.</summary>
    public static string CardLine(DiagStatus? s)
    {
        if (s == null || s.State == DiagStatus.Watching) return Loc.T("Card.Diagnosing");
        var v = s.ToVerdict();
        if (v.State == VerdictState.Ok) return Loc.T("Card.DiagnosingOk");
        return v.Confidence.Length > 0 ? Loc.T("Card.DiagHypothesis", v.SummaryDisplay, ConfidenceWord(v.Confidence)) : v.SummaryDisplay;
    }

    /// <summary>The body of the "Problem detected" dialog: the verdict with its confidence, a note when the worst state was earlier in the run, up to four evidence lines and the "hypothesis" note.</summary>
    public static string ProblemText(VerdictResult v, string gameName, bool worstWasEarlier)
    {
        var head = v.Confidence.Length > 0 ? Loc.T("Problem.Head", gameName, v.SummaryDisplay, ConfidenceWord(v.Confidence)) : Loc.T("Problem.HeadNoConf", gameName, v.SummaryDisplay);
        return head + (worstWasEarlier ? "\n" + Loc.T("Problem.Earlier") : "") + "\n\n" +
               string.Join("\n", v.Evidence.Take(4).Select(v.EvidenceDisplay)) + "\n\n" + Loc.T("Problem.Hypothesis");
    }

    /// <summary>The report's confidence code ("low", "likely", "possible") in the current language; an unknown code is shown as it is.</summary>
    public static string ConfidenceWord(string confidence) => confidence switch
    {
        "likely" => Loc.T("Conf.likely"),
        "possible" => Loc.T("Conf.possible"),
        "low" => Loc.T("Conf.low"),
        _ => confidence   // a code this build does not know is shown as the report wrote it
    };
}
