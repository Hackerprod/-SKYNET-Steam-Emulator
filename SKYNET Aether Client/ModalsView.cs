using System.Net;
using AetherUI.Runtime;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client;

internal sealed partial class Modals
{
    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>
    /// The dialog on screen in the server's confirm markup (_Layout.cshtml snConfirm, shell.css .sn-confirm*), emitted at the shell root only while open (the server
    /// toggles is-hidden). A press on the backdrop cancels, as on the server. <paramref name="onPress"/> is the shell's "a pressable was pressed" hook.
    /// </summary>
    public void Render(MarkupWriter w, Action onPress)
    {
        if (_open?.Spec is not { } s) return;
        var p = s.Prefix;
        w.WriteLiteral("<div id=\"" + p + "-modal\" class=\"sn-confirm\"><div id=\"" + p + "-backdrop\" class=\"ui-modal__backdrop\"");
        w.WriteEventAttribute("onclick", (Action)(() => { onPress(); Answer(false); }));
        w.WriteLiteral("></div><div class=\"ui-modal__center\"><div class=\"ui-card sn-confirm__dialog\"><div class=\"sn-confirm__head\"><div class=\"sn-confirm__icon\"></div>"
            + "<h3 class=\"sn-confirm__title\">" + E(Loc.T(s.TitleKey)) + "</h3></div><p class=\"ui-note sn-confirm__msg\">" + NewLines(E(s.Text())) + "</p><div class=\"sn-confirm__actions\">");
        if (s.HasCancel)
        {
            w.WriteLiteral("<button id=\"" + p + "-cancel\" class=\"sn-confirm__cancel\"");
            w.WriteEventAttribute("onclick", (Action)(() => { onPress(); Answer(false); }));
            w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button>");
        }
        w.WriteLiteral("<button id=\"" + p + "-confirm\" class=\"sn-confirm__btn sn-confirm__btn--" + (s.Danger ? "danger" : "primary") + "\"");
        w.WriteEventAttribute("onclick", (Action)(() => { onPress(); Answer(true); }));
        w.WriteLiteral(">" + E(Loc.T(s.ConfirmKey)) + "</button></div></div></div></div>");
    }

    /// <summary>Line breaks of an already encoded text as the markup's own break.</summary>
    internal static string NewLines(string encoded) => encoded.Replace("\r\n", "\n").Replace("\n", "<br>");
}
