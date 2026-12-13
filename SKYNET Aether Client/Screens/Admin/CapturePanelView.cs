using System.Net;
using AetherUI.Runtime;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Screens.Admin;

internal sealed partial class CapturePanel
{
    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>
    /// The card, composed from the server's classes (the capture settings have no server page): <c>ui-card</c> with its header, and the server's checkbox idiom
    /// <c>label.ui-check-row &gt; input[type=checkbox].ui-check-input + span</c> (the Workshop import's), each followed by its hint. The checked state always comes from the
    /// shown state; the handler is the input's <c>onclick</c> (the client never reads what the engine thinks is checked). Ids: <c>cap-card</c>, <c>cap-emulation</c>, <c>cap-gc</c>,
    /// <c>cap-net</c> (pressable) and <c>&lt;row&gt;-label</c>. <paramref name="onPress"/> is the shell's "a pressable was pressed" hook.
    /// </summary>
    public void Render(MarkupWriter w, Action onPress)
    {
        var allowed = Allowed;
        w.WriteLiteral("<section id=\"cap-card\" class=\"ui-card\"><div class=\"ui-card__header\"><h2 class=\"ui-title\">" + E(Loc.T("Capture.Title")) + "</h2><p class=\"ui-hint ui-hint--below\">"
            + E(Loc.T("Capture.Intro")) + "</p></div>");
        Row(w, "cap-emulation", "Capture.Emulation", "Capture.EmulationHint", _emulation, allowed, () => { onPress(); _ = ToggleEmulationAsync(); });
        Row(w, "cap-gc", "Capture.Gc", "Capture.GcHint", _gc, allowed, () => { onPress(); _ = ToggleGcAsync(); });
        Row(w, "cap-net", "Capture.Net", "Capture.NetHint", _net, NetEnabled, () => { onPress(); _ = ToggleNetAsync(); }, preventDefault: true);
        w.WriteLiteral("<p class=\"ui-note\">" + E(RelayLine()) + "</p><p class=\"ui-note\">" + E(StatusLine()) + "</p>");
        var saved = SavedLine();
        if (saved.Length > 0) w.WriteLiteral("<p class=\"ui-hint\">" + E(saved) + "</p>");
        w.WriteLiteral("</section>");
    }

    private static void Row(MarkupWriter w, string id, string labelKey, string hintKey, bool on, bool enabled, Action click, bool preventDefault = false)
    {
        w.WriteLiteral("<label id=\"" + id + "-label\" class=\"ui-check-row\"><input id=\"" + id + "\" type=\"checkbox\" class=\"ui-check-input\"" + (on ? " checked" : "") + (enabled ? "" : " disabled"));
        if (enabled && preventDefault)
            w.WriteEventAttribute("onclick", (AetherUI.Events.UiEventHandler)(e => { e.PreventDefault(); click(); }));
        else if (enabled) w.WriteEventAttribute("onclick", click);
        w.WriteLiteral("><span>" + E(Loc.T(labelKey)) + "</span></label><p class=\"ui-hint\">" + E(Loc.T(hintKey)) + "</p>");
    }
}
