using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
namespace SKYNET.Aether.Client.Screens.Profile;

/// <summary>
/// The signed-in user's own display-name edit, a card on the shell's own <c>ModalController</c> (<c>_nameModal</c>), opened from the
/// pencil button next to the shell header's and the drawer's user block. Mirrors the web dashboard's own name-only modal
/// (<c>#nameModal</c>, <c>openNameModal()</c>): a small dialog with just the name field and Cancel/Save, separate from the avatar
/// (the avatar has no modal at all; see <see cref="SKYNET.Aether.Client.Screens.Profile.AvatarEditor"/>, wired from the camera-icon
/// overlay on the header/drawer avatar image, not from this class). Saves through <c>PATCH /api/users/me/persona</c> (already
/// Bearer-authenticated, no server change needed) via the client's own <see cref="ServerClient"/>.
/// <para>
/// The web page's <c>openNameModal()</c> both focuses and <c>select()</c>s the input (select-all on open); the engine's current
/// text-edit support has no select-all, so this keeps the Clear button as the already-reasoned compensation for that specific,
/// documented engine gap (empties the field in one press instead).
/// </para>
/// Ids: pn-dialog, pn-close, pn-name, pn-name-clear, pn-error, pn-cancel, pn-save. UI thread only.
/// </summary>
internal sealed class ProfileNameModal
{
    private readonly Account _account;
    private readonly Action _invalidate;
    private readonly Action _closeModal;   // ModalController.Close, nothing else
    private readonly Action _onPress;

    private bool _openState;
    private int _gen;
    private string _name = "";
    private string _baselineName = "";
    private bool _saving;
    private LocText? _error;

    public ProfileNameModal(Account account, Action invalidate, Action closeModal, Action onPress)
    {
        _account = account;
        _invalidate = invalidate;
        _closeModal = closeModal;
        _onPress = onPress;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);

    /// <summary>Seeds the form from the signed-in user. UI thread; no-op if nobody is signed in.</summary>
    public void Open()
    {
        if (_account.User is not { } u) return;
        _gen++;
        _openState = true;
        _baselineName = u.DisplayName;
        _name = _baselineName;
        _saving = false;
        _error = null;
    }

    /// <summary>
    /// Marks the form closed with nothing left to revert (there is no shared state to undo: the field is local until Save).
    /// Idempotent: called by <see cref="Cancel"/> and by the shell's self-heal check after the overlay was closed directly (Escape,
    /// backdrop), so a stale in-flight save cannot keep the form in an open state the controller no longer shows.
    /// </summary>
    public void Closed()
    {
        if (!_openState) return;
        _openState = false;
        _gen++;
    }

    /// <summary>CANCEL or the close X.</summary>
    public void Cancel()
    {
        Closed();
        _closeModal();
    }

    public void SetName(string? v)
    {
        _name = v ?? "";
        _invalidate();
    }

    /// <summary>The Clear button: empties the field in one press (no select-all on the engine yet; this is the ordinary compensating control).</summary>
    public void ClearName()
    {
        _name = "";
        _invalidate();
    }

    /// <summary>SAVE: a failure keeps the modal open with the edit intact; success applies the result and closes.</summary>
    public async Task SaveAsync()
    {
        if (!_openState || _saving) return;
        if (_account.User is null) return;
        if (_name == _baselineName) return;   // SAVE is disabled in this case; defensive no-op against a stale render

        var gen = _gen;
        _error = null;
        _saving = true;
        _invalidate();
        try
        {
            var token = _account.Server.CurrentToken;
            var ok = await Task.Run(() => _account.Server.UpdatePersonaAsync(token, _name));
            if (gen != _gen) return;
            if (!ok) { _error = new LocText("Client.Profile.Name.SaveFailed"); return; }

            _account.ApplySelfProfile(_name, null);
            _openState = false;
            _closeModal();
        }
        finally
        {
            if (gen == _gen) { _saving = false; _invalidate(); }
        }
    }

    public void Render(MarkupWriter w)
    {
        if (!_openState || _account.User is null) return;
        var changed = _name != _baselineName;

        w.WriteLiteral("<div id=\"pn-dialog\" class=\"ui-card ui-dialog--form\"><div class=\"ui-card-top\"><h3 class=\"ui-title\">" + E(Loc.T("Client.Profile.Name.Title")) + "</h3>");
        w.WriteLiteral("<button id=\"pn-close\" class=\"ui-icon-btn ui-icon-frame\" title=\"" + E(Loc.T("Common.Close")) + "\" aria-label=\"" + E(Loc.T("Common.Close")) + "\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); Cancel(); }));
        w.WriteLiteral("><i class=\"fas fa-times shell-icon\"></i></button></div>");

        w.WriteLiteral("<p class=\"ui-hint ui-hint--below\">" + E(Loc.T("Client.Profile.Name.Hint")) + "</p>");

        w.WriteLiteral("<label class=\"ui-label\" for=\"pn-name\">" + E(Loc.T("Client.Profile.Name.Label")) + "</label><div class=\"opt-row\">");
        w.WriteLiteral("<input type=\"text\" id=\"pn-name\" class=\"ui-input ui-input--md\" value=\"" + E(_name) + "\" autocomplete=\"off\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => SetName(e.Value)));
        w.WriteLiteral(">");
        w.WriteLiteral("<button id=\"pn-name-clear\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); ClearName(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Profile.Name.Clear")) + "</button></div>");

        if (_error is { } err) w.WriteLiteral("<div id=\"pn-error\" class=\"ui-alert ui-alert--danger\">" + E(err.Display) + "</div>");

        w.WriteLiteral("<div class=\"ui-action-row\"><button id=\"pn-cancel\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); Cancel(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button>");
        var canSave = changed && !_saving;
        w.WriteLiteral("<button id=\"pn-save\" class=\"ui-btn ui-btn--primary ui-btn--md" + (canSave ? "\"" : " ui-btn--dims\" disabled"));
        if (canSave) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = SaveAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Save")) + "</button></div></div>");
    }
}
