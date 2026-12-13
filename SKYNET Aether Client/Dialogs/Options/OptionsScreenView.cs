using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Dialogs.Options;

internal sealed partial class OptionsScreen
{
    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>
    /// The screen, composed from the server's classes (the launcher's Options window has no server page): the hero heading as the Stats screen, <c>ui-card</c> sections, the server's
    /// real <c>label.ui-label</c> + <c>input.ui-input</c> markup and its checkbox idiom (<c>label.ui-check-row &gt; input[type=checkbox].ui-check-input + span</c>, the checked state always
    /// from the form state, the handler on the input's <c>onclick</c>). Every input is a controlled one: <c>value</c> is the state and <c>oninput</c> writes it. Ids: <c>opt-url</c>,
    /// <c>opt-detect</c>, <c>opt-port</c>, <c>opt-auto</c>, <c>opt-tray</c> (and <c>&lt;checkbox&gt;-label</c>), <c>opt-reset</c>, <c>opt-cancel</c>, <c>opt-save</c>.
    /// <paramref name="onPress"/> is the shell's "a pressable was pressed" hook.
    /// </summary>
    public void Render(MarkupWriter w, Action onPress)
    {
        w.WriteLiteral("<div class=\"games-box\"><header class=\"ui-card ui-hero\"><div class=\"games-stack\"><div class=\"games-box-2\"><h1 class=\"ui-hero-title\">" + E(Loc.T("Options.Header"))
            + "</h1></div></div></header>");
        if (_loadError is not null)
        {
            w.WriteLiteral("<div class=\"ui-alert ui-alert--danger\">" + E(_loadError.Display) + "</div>");
            Footer(w, onPress, canSave: false);
            w.WriteLiteral("</div>");
            return;
        }
        if (!_loaded)
        {
            w.WriteLiteral("<p class=\"ui-note\">" + E(Loc.T("Client.Loading")) + "</p>");
            Footer(w, onPress, canSave: false);
            w.WriteLiteral("</div>");
            return;
        }
        if (_closeFailed) w.WriteLiteral("<div class=\"ui-alert ui-alert--warn\">" + E(Loc.T("Client.Options.CloseManually")) + "</div>");

        // Server: URL + DETECT, status, discovery port, auto-discover.
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-card__body\"><label class=\"ui-label\" for=\"opt-url\">" + E(Loc.T("Options.ServerUrl")) + "</label><div class=\"opt-row\">");
        Input(w, "opt-url", "ui-input ui-input--md", _url, "", e => SetUrl(e.Value));
        w.WriteLiteral("<button id=\"opt-detect\" class=\"ui-btn ui-btn--outline ui-btn--md" + (_detecting ? " ui-btn--dims\" disabled" : "\""));
        if (!_detecting) w.WriteEventAttribute("onclick", (Action)(() => { onPress(); Detect(); }));
        w.WriteLiteral(">" + E(Loc.T("Options.Detect")) + "</button></div><p class=\"ui-hint\">" + E(DetectStatus) + "</p>");
        w.WriteLiteral("<label class=\"ui-label\" for=\"opt-port\">" + E(Loc.T("Options.DiscoveryPort")) + "</label>");
        Input(w, "opt-port", "ui-input ui-input--md", _port, " inputmode=\"numeric\" pattern=\"[0-9]*\" maxlength=\"5\"", e => SetPort(e.Value));
        CheckRow(w, "opt-auto", "Options.AutoDiscover", _auto, () => { onPress(); ToggleAuto(); });
        w.WriteLiteral("</div></section>");

        // Window: the close-to-tray flag (the shell reads it from config.json on every clean read).
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-card__header\"><h2 class=\"ui-title\">" + E(Loc.T("Options.Window")) + "</h2></div><div class=\"ui-card__body\">");
        CheckRow(w, "opt-tray", "Options.CloseToTray", _tray, () => { onPress(); ToggleTray(); });
        w.WriteLiteral("</div></section>");

        // Client data.
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-card__header\"><h2 class=\"ui-title\">" + E(Loc.T("Options.ClientData")) + "</h2><p class=\"ui-hint ui-hint--below\">"
            + E(Loc.T("Options.ClientDataHint")) + "</p></div><div class=\"ui-card__body\"><div class=\"ui-action-row\"><button id=\"opt-reset\" class=\"ui-btn ui-btn--outline ui-btn--md" + (_resetting ? " ui-btn--dims\" disabled" : "\""));
        if (!_resetting) w.WriteEventAttribute("onclick", (Action)(() => { onPress(); _ = ResetAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Options.ResetClient")) + "</button></div></div></section>");

        Footer(w, onPress, canSave: true);
        w.WriteLiteral("</div>");
    }

    private static void Input(MarkupWriter w, string id, string cls, string value, string extra, UiEventHandler onInput)
    {
        w.WriteLiteral("<input type=\"text\" id=\"" + id + "\" class=\"" + cls + "\"" + extra + " value=\"" + E(value) + "\" autocomplete=\"off\"");
        w.WriteEventAttribute("oninput", onInput);
        w.WriteLiteral(">");
    }

    private static void CheckRow(MarkupWriter w, string id, string labelKey, bool on, Action click)
    {
        w.WriteLiteral("<label id=\"" + id + "-label\" class=\"ui-check-row\"><input id=\"" + id + "\" type=\"checkbox\" class=\"ui-check-input\"" + (on ? " checked" : ""));
        w.WriteEventAttribute("onclick", click);
        w.WriteLiteral("><span>" + E(Loc.T(labelKey)) + "</span></label>");
    }

    private void Footer(MarkupWriter w, Action onPress, bool canSave)
    {
        w.WriteLiteral("<div class=\"ui-action-row\"><button id=\"opt-cancel\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { onPress(); Cancel(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button><button id=\"opt-save\" class=\"ui-btn ui-btn--primary ui-btn--md" + (canSave && !_saving ? "\"" : " ui-btn--dims\" disabled"));
        if (canSave && !_saving) w.WriteEventAttribute("onclick", (Action)(() => { onPress(); _ = SaveAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Save")) + "</button></div>");
    }
}
