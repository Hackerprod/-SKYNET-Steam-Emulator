using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

using SKYNET.Aether.Client.Screens.Library;
using SKYNET.Aether.Client.Services.Updates;
namespace SKYNET.Aether.Client.Dialogs.GameSettings;

/// <summary>
/// The game settings screen (the launcher's game settings window as a screen; the logic and the values are <see cref="GameForm"/>): display name, executable (read-only field + CHANGE), AppId,
/// launch arguments, the SKYNET (steam_api.ini) block (server URL, game language, the three flags), the UPDATES block for a game that can be updated (CHECK, FULL CHECK, UPDATE, cancel) fed with
/// the form's executable and typed AppId, and the footer: the report folder button when one exists, LAUNCH NOW, CANCEL and SAVE. The updates block only renders the state of
/// <see cref="GameUpdates"/>, which owns the operations and outlives this screen. Server markup and classes only; every pressable and input has a unique id; every text is a Loc key rendered at
/// draw time and every dynamic string goes through HtmlEncode. The fields are controlled inputs (value = the form's, oninput writes it, no render per keystroke) and the checkboxes use the
/// Options idiom. Ids: detail-back, gs-name, gs-exe, gs-exe-change, gs-appid, gs-args, gs-url, gs-lang, gs-active, gs-diag, gs-dump (and gs-*-label), detail-diag, detail-play, detail-cancel,
/// detail-save, upd-*. UI thread only.
/// </summary>
internal sealed class GameScreen
{
    private readonly LibraryScreen _library;
    private readonly GameUpdates _updates;
    private readonly GameForm _form;
    private readonly Action _onPress;
    private readonly Action _invalidate;
    private readonly Action _back;
    private readonly Action<string> _openFolder;   // opens a folder in the OS file manager (real: RelayCaStore.cs; no default, so a test cannot reach a real one)
    private string? _diagFor;     // the game whose report folder was looked up
    private string? _diagDir;     // its newest report folder, null = none

    public GameScreen(LibraryScreen library, GameUpdates updates, GameForm form, Action onPress, Action invalidate, Action back, Action<string> openFolder)
    {
        _openFolder = openFolder;
        _library = library;
        _updates = updates;
        _form = form;
        _onPress = onPress;
        _invalidate = invalidate;
        _back = back;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Text with line breaks as markup breaks (the engine reads the markup's own break).</summary>
    private static string Lines(string s) => E(s).Replace("\r\n", "\n").Replace("\n", "<br>");

    /// <summary>The screen opened: the form takes the game as the library last read it, the updates of an idle game start "not checked" and the report folder is looked up once (one directory listing, off the UI thread).</summary>
    public void Opened(string id)
    {
        if (_library.GameById(id) is { } game) _form.Open(game);
        _updates.Open(id);
        _diagFor = id;
        _diagDir = null;
        _ = Task.Run(() => SKYNET.Client.Diag.DiagBundles.NewestFor(id)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) _library.Post(() => { if (_diagFor == id) { _diagDir = t.Result; _invalidate(); } });
        }, TaskScheduler.Default);
    }

    /// <summary>The screen was left, by any way (the shell's screen setter).</summary>
    public void Closed() => _form.Closed();

    private bool UpdatesShown => _form.TypedAppId is { } a && UpdateLayout.IsUpdatable(a);

    public void Render(MarkupWriter w, GameEntry game)
    {
        if (!_form.IsOpen) return;
        var name = game.Name.Length > 0 ? game.Name : Loc.T("Card.Unnamed");
        var working = _form.Working;

        w.WriteLiteral("<div class=\"games-box\"><header class=\"ui-card ui-hero\"><div class=\"ui-hero__glow\"></div><div class=\"games-stack\"><div class=\"games-box-2\">"
            + "<span class=\"ui-pill ui-pill--accent\">" + E(Loc.T("Settings.Header")) + "</span><h1 class=\"ui-hero-title\">" + E(name) + "</h1><p class=\"ui-note games-subtitle\">"
            + E(game.AppId == 0 ? Loc.T("Card.NoAppId") : Loc.T("Card.AppId", game.AppId)) + "</p></div><div class=\"games-row\">");
        w.WriteLiteral("<button id=\"detail-back\" class=\"ui-chip ui-chip--off\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _back(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Detail.Back")) + "</button></div></div></header>");

        if (_form.ChangedOnDisk(game)) w.WriteLiteral("<div class=\"ui-alert ui-alert--warn\">" + E(Loc.T("Client.Settings.ChangedOnDisk")) + "</div>");

        // The game: name, executable (read-only + CHANGE), AppId, launch arguments.
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-card__body\">");
        Label(w, "gs-name", "Settings.DisplayName");
        Input(w, "gs-name", _form.Name, "", false, e => _form.SetName(e.Value));
        Label(w, "gs-exe", "Settings.Executable");
        w.WriteLiteral("<div class=\"opt-row\">");
        Input(w, "gs-exe", _form.Exe, "", true, null);
        var changeBusy = working || _form.PickerBusy;
        w.WriteLiteral("<button id=\"gs-exe-change\" class=\"ui-btn ui-btn--outline ui-btn--md" + (changeBusy ? " ui-btn--dims\" disabled" : "\""));
        if (!changeBusy) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = _form.ChangeExeAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Settings.Change")) + "</button></div>");
        Label(w, "gs-appid", "Settings.AppId");
        // The updates block follows the typed AppId: a render only when "is updatable" flips, never per keystroke.
        Input(w, "gs-appid", _form.AppIdText, " inputmode=\"numeric\" pattern=\"[0-9]*\"", false, e =>
        {
            var before = UpdatesShown;
            _form.SetAppId(e.Value);
            if (UpdatesShown != before) _invalidate();
        });
        Label(w, "gs-args", "Settings.LaunchArgs");
        Input(w, "gs-args", _form.Args, "", false, e => _form.SetArgs(e.Value));
        w.WriteLiteral("</div></section>");

        // The SKYNET (steam_api.ini) block.
        w.WriteLiteral("<section class=\"ui-card\"><div class=\"ui-section-head\"><h2 class=\"ui-title\">" + E(Loc.T("Settings.IniHeader")) + "</h2></div><div class=\"ui-card__body\">");
        Label(w, "gs-url", "Options.ServerUrl");
        Input(w, "gs-url", _form.Url, "", false, e => _form.SetUrl(e.Value));
        Label(w, "gs-lang", "Settings.GameLanguage");
        Input(w, "gs-lang", _form.Lang, "", false, e => _form.SetLang(e.Value));
        CheckRow(w, "gs-active", "Settings.ActiveWeb", null, _form.Active, true, false, _form.ToggleActive);
        CheckRow(w, "gs-diag", "Settings.Diagnose", "Settings.Diagnose.Tip", _form.Diag, true, false, _form.ToggleDiag);
        w.WriteLiteral("<p class=\"ui-hint\">" + E(Loc.T("Settings.Diagnose.Hint")) + "</p>");
        CheckRow(w, "gs-dump", "Settings.Dump", "Settings.Dump.Tip", _form.Dump, _form.Diag, !_form.Diag, _form.ToggleDump);
        w.WriteLiteral("<p class=\"ui-hint\">" + E(Loc.T("Settings.Dump.Hint")) + "</p></div></section>");

        if (UpdatesShown) UpdatesBlock(w, game.Id);
        _library.RenderStatus(w);

        w.WriteLiteral("<div class=\"ui-action-row\">");
        if (_diagFor == game.Id && _diagDir is { } dir)
        {
            w.WriteLiteral("<button id=\"detail-diag\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _openFolder(dir); }));
            w.WriteLiteral(">" + E(Loc.T("Problem.Open")) + "</button>");
        }
        FooterButton(w, "detail-play", "ui-btn ui-btn--primary ui-btn--md ui-btn--action", "Settings.LaunchNow", working, () => _ = _form.LaunchNowAsync());
        FooterButton(w, "detail-cancel", "ui-btn ui-btn--outline ui-btn--md", "Common.Cancel", false, _back);
        FooterButton(w, "detail-save", "ui-btn ui-btn--primary ui-btn--md", "Common.Save", working, () => _ = _form.SaveAsync());
        w.WriteLiteral("</div></div>");
    }

    private static void Label(MarkupWriter w, string id, string key) => w.WriteLiteral("<label class=\"ui-label\" for=\"" + id + "\">" + E(Loc.T(key)) + "</label>");

    private static void Input(MarkupWriter w, string id, string value, string extra, bool readOnly, UiEventHandler? onInput)
    {
        w.WriteLiteral("<input type=\"text\" id=\"" + id + "\" class=\"ui-input ui-input--md\"" + extra + (readOnly ? " readonly" : "") + " value=\"" + E(value) + "\" autocomplete=\"off\"");
        if (onInput is not null) w.WriteEventAttribute("oninput", onInput);
        w.WriteLiteral(">");
    }

    /// <summary>The Options checkbox idiom; a disabled one (Dump while Diagnose is off) is dimmed and has no handler.</summary>
    private void CheckRow(MarkupWriter w, string id, string labelKey, string? tipKey, bool on, bool enabled, bool dim, Action toggle)
    {
        w.WriteLiteral("<label id=\"" + id + "-label\" class=\"ui-check-row" + (dim ? " gs-dim" : "") + "\"" + (tipKey is null ? "" : " title=\"" + E(Loc.T(tipKey)) + "\"")
            + "><input id=\"" + id + "\" type=\"checkbox\" class=\"ui-check-input\"" + (on ? " checked" : "") + (enabled ? "" : " disabled"));
        if (enabled) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); toggle(); }));
        w.WriteLiteral("><span>" + E(Loc.T(labelKey)) + "</span></label>");
    }

    private void FooterButton(MarkupWriter w, string id, string cls, string labelKey, bool dimmed, Action click)
    {
        w.WriteLiteral("<button id=\"" + id + "\" class=\"" + cls + (dimmed ? " ui-btn--dims\" disabled" : "\""));
        if (!dimmed) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); click(); }));
        w.WriteLiteral(">" + E(Loc.T(labelKey)) + "</button>");
    }

    // ---------------------------------------------------------------- UPDATES

    private void UpdatesBlock(MarkupWriter w, string id)
    {
        var exe = _form.Exe.Trim();
        var appId = _form.EffectiveAppId;
        var u = _updates.Get(id);
        var status = u.Status != null ? u.Status() : Loc.T("Upd.NotChecked");
        var can = UpdateGate.CanUpdate(u.Last, out var reason);

        w.WriteLiteral("<section id=\"upd-panel\" class=\"ui-card\"><div class=\"ui-section-head\"><h2 class=\"ui-title\">" + E(Loc.T("Upd.Header")) + "</h2></div>"
            + "<p class=\"ui-note\">" + E(status) + "</p>");
        if (u.ShowBar)
        {
            var pct = (int)Math.Round(Math.Clamp(u.Fraction, 0, 1) * 100);
            w.WriteLiteral("<div id=\"upd-progress\" class=\"ui-progress ui-progress--md ui-progress--bordered\"><div id=\"upd-bar\" class=\"ui-progress__bar ui-progress__bar--fill\" style=\"width:"
                + pct + "%\"></div></div>");
        }
        if (u.Detail is { } detail)
        {
            var text = detail();
            if (text.Length > 0) w.WriteLiteral("<p class=\"ui-hint\">" + Lines(text) + "</p>");
        }

        w.WriteLiteral("<div class=\"ui-action-row\">");
        Button(w, "upd-update", "ui-btn ui-btn--primary ui-btn--md ui-btn--action", Loc.T("Upd.Update"), can ? Loc.T("Upd.Update.Tip") : reason, can && !u.Busy,
            () => _ = _updates.UpdateAsync(id, exe, appId));
        if (u.Kind == UpdateKind.Preparing) { /* the Steam / busy probe: no cancel yet, as the launcher */ }
        else if (u.Running || u.Kind == UpdateKind.Stopping)
            Button(w, "upd-cancel", "ui-btn ui-btn--danger ui-btn--md", Loc.T("Upd.CancelUpdate"), Loc.T("Upd.CancelUpdate.Tip"), u.Running, () => _updates.Stop(id));
        Button(w, "upd-check", "ui-btn ui-btn--outline ui-btn--md", Loc.T("Upd.Check"), Loc.T("Upd.Check.Tip"), !u.Busy, () => _ = _updates.CheckAsync(id, exe, appId, false));
        Button(w, "upd-full", "ui-btn ui-btn--outline ui-btn--md", Loc.T("Upd.CheckFull"), Loc.T("Upd.CheckFull.Tip"), !u.Busy, () => _ = _updates.CheckAsync(id, exe, appId, true));
        if (u.Kind == UpdateKind.Checking)
            Button(w, "upd-check-cancel", "ui-btn ui-btn--outline ui-btn--md", Loc.T("Upd.CancelCheck"), "", true, () => _updates.Stop(id));
        w.WriteLiteral("</div></section>");
    }

    /// <summary>A button of the block: disabled ones use the server's <c>disabled</c> + <c>ui-btn--dims</c>; the title is the launcher's tooltip (or the reason UPDATE is unavailable).</summary>
    private void Button(MarkupWriter w, string id, string cls, string label, string title, bool enabled, Action click)
    {
        w.WriteLiteral("<button id=\"" + id + "\" class=\"" + cls + (enabled ? "" : " ui-btn--dims") + "\"" + (title.Length > 0 ? " title=\"" + E(title) + "\"" : "") + (enabled ? "" : " disabled"));
        if (enabled) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); click(); _invalidate(); }));
        w.WriteLiteral(">" + E(label) + "</button>");
    }
}
