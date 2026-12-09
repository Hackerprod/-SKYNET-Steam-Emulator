using System.Diagnostics;
using System.Net;
using AetherUI.Runtime;
using SKYNET.Client.Models;
using SKYNET.Client.Services;
using SKYNET.Client.Services.Updates;

namespace SKYNET.Aether.Client;

/// <summary>
/// The game detail: the launcher's game settings window as a screen, read-only for now (editing is a later slice): the game's executable, AppId and folder, LAUNCH NOW,
/// the report folder button and, for a game that can be updated, the UPDATES block (CHECK, FULL CHECK, UPDATE, cancel). The block only renders the state of
/// <see cref="GameUpdates"/>, which owns the operations and outlives this screen. Server markup and classes only; every pressable has a unique id; every text is a
/// Loc key rendered at draw time and every dynamic string goes through HtmlEncode. UI thread only.
/// </summary>
internal sealed class GameScreen
{
    private readonly LibraryScreen _library;
    private readonly GameUpdates _updates;
    private readonly Action _onPress;
    private readonly Action _invalidate;
    private readonly Action _back;
    private string? _diagFor;     // the game whose report folder was looked up
    private string? _diagDir;     // its newest report folder, null = none

    public GameScreen(LibraryScreen library, GameUpdates updates, Action onPress, Action invalidate, Action back)
    {
        _library = library;
        _updates = updates;
        _onPress = onPress;
        _invalidate = invalidate;
        _back = back;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Text with line breaks as markup breaks (the engine reads the markup's own break).</summary>
    private static string Lines(string s) => E(s).Replace("\r\n", "\n").Replace("\n", "<br>");

    /// <summary>The detail was opened: the updates of an idle game start "not checked" and the report folder is looked up once (one directory listing, off the UI thread).</summary>
    public void Opened(string id)
    {
        _updates.Open(id);
        _diagFor = id;
        _diagDir = null;
        _ = Task.Run(() => SKYNET.Client.Diag.DiagBundles.NewestFor(id)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) _library.Post(() => { if (_diagFor == id) { _diagDir = t.Result; _invalidate(); } });
        }, TaskScheduler.Default);
    }

    public void Render(MarkupWriter w, GameEntry game)
    {
        var name = game.Name.Length > 0 ? game.Name : Loc.T("Card.Unnamed");
        var exeFolder = "";
        try { exeFolder = string.IsNullOrWhiteSpace(game.ExecutablePath) ? "" : Path.GetDirectoryName(game.ExecutablePath) ?? ""; } catch (ArgumentException) { }

        w.WriteLiteral("<div class=\"games-box\"><header class=\"ui-card ui-hero\"><div class=\"ui-hero__glow\"></div><div class=\"games-stack\"><div class=\"games-box-2\">"
            + "<span class=\"ui-pill ui-pill--accent\">" + E(Loc.T("Settings.Header")) + "</span><h1 class=\"ui-hero-title\">" + E(name) + "</h1><p class=\"ui-note games-subtitle\">"
            + E(game.AppId == 0 ? Loc.T("Card.NoAppId") : Loc.T("Card.AppId", game.AppId)) + "</p></div><div class=\"games-row\">");
        w.WriteLiteral("<button id=\"detail-back\" class=\"ui-chip ui-chip--off\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _back(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Detail.Back")) + "</button></div></div></header>");

        w.WriteLiteral("<section class=\"ui-card\"><div class=\"games-box-5\">");
        Field(w, Loc.T("Settings.Executable"), game.ExecutablePath);
        Field(w, Loc.T("Settings.AppId"), game.AppId == 0 ? "-" : game.AppId.ToString());
        Field(w, Loc.T("Client.Detail.Folder"), exeFolder);
        w.WriteLiteral("</div></section>");

        w.WriteLiteral("<div class=\"ui-action-row\"><button id=\"detail-play\" class=\"ui-btn ui-btn--primary ui-btn--md ui-btn--action\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = LaunchNowAsync(game); }));
        w.WriteLiteral(">" + E(Loc.T("Settings.LaunchNow")) + "</button>");
        if (_diagFor == game.Id && _diagDir is { } dir)
        {
            w.WriteLiteral("<button id=\"detail-diag\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
            w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); OpenFolder(dir); }));
            w.WriteLiteral(">" + E(Loc.T("Problem.Open")) + "</button>");
        }
        w.WriteLiteral("</div>");
        _library.RenderStatus(w);

        if (UpdateLayout.IsUpdatable(game.AppId)) UpdatesBlock(w, game);
        w.WriteLiteral("</div>");
    }

    private static void Field(MarkupWriter w, string label, string value)
    {
        w.WriteLiteral("<div class=\"ui-well ui-cell\"><p class=\"ui-eyebrow\">" + E(label) + "</p><p class=\"ui-note ui-phase-text\">" + E(value) + "</p></div>");
    }

    /// <summary>LAUNCH NOW: the card's PLAY flow (refused while this game updates, the unfinished-install confirm), then back to the library once the game started; a failure stays as the status line.</summary>
    private async Task LaunchNowAsync(GameEntry game)
    {
        var started = await _library.TryPlayAsync(game);
        if (started) _back();
        _invalidate();
    }

    private static void OpenFolder(string dir)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = false })?.Dispose(); } catch { /* nothing to open it with */ }
    }

    // ---------------------------------------------------------------- UPDATES

    private void UpdatesBlock(MarkupWriter w, GameEntry game)
    {
        var id = game.Id;
        var exe = game.ExecutablePath.Trim();
        var appId = game.AppId;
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
