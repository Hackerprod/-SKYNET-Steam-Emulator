using System.Net;
using AetherUI.Events;
using AetherUI.Runtime;
using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Ui;
using SKYNET.Aether.Client.Platform;
namespace SKYNET.Aether.Client.Screens.Profile;

/// <summary>
/// The signed-in user's own profile edit (display name and avatar), a card on the shell's own <c>ModalController</c> (<c>_profileModal</c>),
/// opened from the pencil button next to the shell header's and the drawer's user block. Mirrors the web dashboard hero card's edit flow
/// (<c>PATCH /api/users/me/persona</c>, <c>PUT /api/users/me/avatar</c>, both already Bearer-authenticated, no server change needed) through
/// the client's own <see cref="ServerClient"/>.
/// <para>
/// The avatar picker reuses the add-game/game-settings file picker (<see cref="PickGate"/>, one OS dialog at a time across the whole
/// client). A picked file's bytes are read once, right away, and written into the shared <see cref="AvatarImages"/> cache under the
/// signed-in user's own SteamId: this is what makes the preview (and, as a side effect, the header/drawer thumbnail) show the pick at
/// once, the same "mutate the shared cache in place" idiom <see cref="Account.ApplySelfProfile"/> uses for a saved result. Because that
/// cache is shared, an unsaved pick must be reverted on discard: <see cref="Discard"/> does that and is called both by <see cref="Cancel"/>
/// and by the shell's own self-heal check (<c>if (!_profileModal.IsOpen) _profile.Discard();</c> in <c>ShellView.BuildRenderTree</c>) for the
/// Escape/backdrop close the <see cref="AetherUI.Runtime.ModalController"/> handles itself, with no callback into this class. A successful
/// Save does not go through <see cref="Discard"/> (it already applied the real, server-normalised result; reverting it would undo the save).
/// </para>
/// Ids: pe-dialog, pe-close, pe-avatar-preview, pe-choose-image, pe-name, pe-name-clear, pe-error, pe-cancel, pe-save. UI thread only.
/// </summary>
internal sealed class ProfileEditModal
{
    /// <summary>Mirrors AvatarImage.MaxSourceBytes server-side; the API gives the client no way to query it, so this is a deliberate, flagged duplicate of that literal.</summary>
    private const long MaxAvatarBytes = 20L * 1024 * 1024;

    private readonly Account _account;
    private readonly AvatarImages _avatars;
    private readonly PickGate _gate;
    private readonly Action _invalidate;
    private readonly Action _closeModal;   // ModalController.Close, nothing else: the right cleanup (apply or revert) already ran before this is called
    private readonly Action _onPress;

    private bool _openState;
    private int _gen;
    private string _name = "";
    private string _baselineName = "";
    private byte[]? _baselineAvatar;       // the avatar bytes cached for this user when the modal opened; restored by Discard
    private byte[]? _pickedBytes;          // a newly picked, not yet saved avatar's bytes; null = no pick this session
    private bool _saving;
    private LocText? _error;

    public ProfileEditModal(Account account, AvatarImages avatars, PickGate gate, Action invalidate, Action closeModal, Action onPress)
    {
        _account = account;
        _avatars = avatars;
        _gate = gate;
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
        _baselineAvatar = u.AvatarPng;
        _pickedBytes = null;
        _saving = false;
        _error = null;
    }

    /// <summary>
    /// Reverts an unsaved avatar pick (the shared cache goes back to what it held when the modal opened) and marks the form closed.
    /// Idempotent: called by <see cref="Cancel"/> and by the shell's self-heal check after the overlay was closed directly (Escape,
    /// backdrop); a no-op once the form is already closed, so it never undoes a just-applied Save.
    /// </summary>
    public void Discard()
    {
        if (!_openState) return;
        _openState = false;
        _gen++;
        if (_pickedBytes is not null && _account.User is { } u) _avatars.Set(u.SteamId, _baselineAvatar);
        _pickedBytes = null;
    }

    /// <summary>CANCEL or the close X: discard, then close the overlay.</summary>
    public void Cancel()
    {
        Discard();
        _closeModal();
    }

    /// <summary>CHOOSE IMAGE: the shared OS file dialog (one at a time with ADD GAME / CHANGE); a successful pick's bytes are read off the UI thread and shown at once through the shared avatar cache.</summary>
    public async Task PickAvatarAsync()
    {
        if (!_openState || _saving || _gate.Busy) return;
        if (_account.User is not { } user) return;
        var gen = _gen;
        var pick = await _gate.PickAsync("File.SelectAvatar", "File.AvatarFilter");
        if (!pick.Started || gen != _gen) return;   // the modal was left while the dialog was open: the answer is dropped
        if (pick.Error is not null) { _error = new LocText("Client.File.PickerFailed", pick.Error); _invalidate(); return; }
        if (string.IsNullOrEmpty(pick.Path)) return;   // cancelled

        byte[] bytes;
        try { bytes = await Task.Run(() => File.ReadAllBytes(pick.Path!)); }
        catch (Exception ex)
        {
            if (gen != _gen) return;
            _error = new LocText("Client.File.PickerFailed", ex.Message);
            _invalidate();
            return;
        }
        if (gen != _gen) return;
        _pickedBytes = bytes;
        _error = null;
        _avatars.Set(user.SteamId, bytes);
        _invalidate();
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

    /// <summary>SAVE: persona (if changed), then avatar (if changed and within the size limit); either failing keeps the modal open with the edits intact. Both succeeding applies the result and closes.</summary>
    public async Task SaveAsync()
    {
        if (!_openState || _saving) return;
        if (_account.User is not { } user) return;
        var nameChanged = _name != _baselineName;
        var avatarChanged = _pickedBytes is not null;
        if (!nameChanged && !avatarChanged) return;   // SAVE is disabled in this case; defensive no-op against a stale render

        var gen = _gen;
        _error = null;
        _saving = true;
        _invalidate();
        try
        {
            if (avatarChanged && _pickedBytes!.Length > MaxAvatarBytes)
            {
                _error = new LocText("Client.Profile.Avatar.TooLarge");
                return;
            }

            var token = _account.Server.CurrentToken;
            if (nameChanged)
            {
                var ok = await Task.Run(() => _account.Server.UpdatePersonaAsync(token, _name));
                if (gen != _gen) return;
                if (!ok) { _error = new LocText("Client.Profile.Name.SaveFailed"); return; }
            }

            byte[]? finalAvatar = null;
            if (avatarChanged)
            {
                var ok = await Task.Run(() => _account.Server.PutAvatarAsync(token, Convert.ToBase64String(_pickedBytes!)));
                if (gen != _gen) return;
                if (!ok) { _error = new LocText("Client.Profile.Avatar.SaveFailed"); return; }
                finalAvatar = await Task.Run(() => _account.Server.FetchAvatarAsync(user.AccountId, forceRefresh: true));
                if (gen != _gen) return;
            }

            _account.ApplySelfProfile(nameChanged ? _name : null, finalAvatar);
            _openState = false;
            _pickedBytes = null;
            _closeModal();
        }
        finally
        {
            if (gen == _gen) { _saving = false; _invalidate(); }
        }
    }

    public void Render(MarkupWriter w)
    {
        if (!_openState || _account.User is not { } user) return;
        var nameChanged = _name != _baselineName;
        var avatarChanged = _pickedBytes is not null;
        var pickBusy = _gate.Busy;
        var url = _avatars.Url(user.SteamId);

        w.WriteLiteral("<div id=\"pe-dialog\" class=\"ui-card ui-dialog--form\"><div class=\"ui-card-top\"><h3 class=\"ui-title\">" + E(Loc.T("Client.Profile.Edit.Title")) + "</h3>");
        w.WriteLiteral("<button id=\"pe-close\" class=\"ui-icon-btn ui-icon-frame\" title=\"" + E(Loc.T("Common.Close")) + "\" aria-label=\"" + E(Loc.T("Common.Close")) + "\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); Cancel(); }));
        w.WriteLiteral("><i class=\"fas fa-times shell-icon\"></i></button></div>");

        w.WriteLiteral("<div class=\"opt-row\">");
        if (url is not null) w.WriteLiteral("<img id=\"pe-avatar-preview\" class=\"users-img\" src=\"" + E(url) + "\" alt=\"\">");
        w.WriteLiteral("<button id=\"pe-choose-image\" class=\"ui-btn ui-btn--outline ui-btn--md" + (pickBusy ? " ui-btn--dims\" disabled" : "\""));
        if (!pickBusy) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = PickAvatarAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Profile.Edit.ChooseImage")) + "</button></div>");

        w.WriteLiteral("<label class=\"ui-label\" for=\"pe-name\">" + E(Loc.T("Client.Profile.Edit.NameLabel")) + "</label><div class=\"opt-row\">");
        w.WriteLiteral("<input type=\"text\" id=\"pe-name\" class=\"ui-input ui-input--md\" value=\"" + E(_name) + "\" autocomplete=\"off\"");
        w.WriteEventAttribute("oninput", (UiEventHandler)(e => SetName(e.Value)));
        w.WriteLiteral(">");
        w.WriteLiteral("<button id=\"pe-name-clear\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); ClearName(); }));
        w.WriteLiteral(">" + E(Loc.T("Client.Profile.Edit.Clear")) + "</button></div>");

        if (_error is { } err) w.WriteLiteral("<div id=\"pe-error\" class=\"ui-alert ui-alert--danger\">" + E(err.Display) + "</div>");

        w.WriteLiteral("<div class=\"ui-action-row\"><button id=\"pe-cancel\" class=\"ui-btn ui-btn--outline ui-btn--md\"");
        w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); Cancel(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Cancel")) + "</button>");
        var canSave = (nameChanged || avatarChanged) && !_saving && !pickBusy;
        w.WriteLiteral("<button id=\"pe-save\" class=\"ui-btn ui-btn--primary ui-btn--md" + (canSave ? "\"" : " ui-btn--dims\" disabled"));
        if (canSave) w.WriteEventAttribute("onclick", (Action)(() => { _onPress(); _ = SaveAsync(); }));
        w.WriteLiteral(">" + E(Loc.T("Common.Save")) + "</button></div></div>");
    }
}
