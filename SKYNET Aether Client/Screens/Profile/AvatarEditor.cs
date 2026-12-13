using SKYNET.Client.Services;

using SKYNET.Aether.Client.Services.Account;
using SKYNET.Aether.Client.Platform;
namespace SKYNET.Aether.Client.Screens.Profile;

/// <summary>
/// The signed-in user's own avatar upload: the camera-icon overlay on the header/drawer avatar image (<see cref="SKYNET.Aether.Client.Shell.ShellView"/>),
/// with no confirm step, matching the web dashboard hero card's hidden file input (<c>onchange="...requestSubmit()"</c>) -- a pick
/// uploads at once through <c>PUT /api/users/me/avatar</c> (already Bearer-authenticated, no server change needed) via the client's
/// own <see cref="ServerClient"/>, and only a successful upload calls <see cref="Account.ApplySelfProfile"/>, which swaps the
/// header/drawer thumbnail for the server-normalised result. There is no modal and no local preview of the pick: the real web page
/// does not show one either (the hero image keeps its old src until the request completes), so nothing needs to be reverted on a
/// cancelled or failed pick. Reuses the add-game/game-settings file picker (<see cref="PickGate"/>, one OS dialog at a time across
/// the whole client). UI thread only.
/// </summary>
internal sealed class AvatarEditor
{
    /// <summary>Mirrors AvatarImage.MaxSourceBytes server-side; the API gives the client no way to query it, so this is a deliberate, flagged duplicate of that literal.</summary>
    private const long MaxAvatarBytes = 20L * 1024 * 1024;

    private readonly Account _account;
    private readonly PickGate _gate;
    private readonly Action<LocText> _showError;
    private readonly Action _invalidate;

    public AvatarEditor(Account account, PickGate gate, Action<LocText> showError, Action invalidate)
    {
        _account = account;
        _gate = gate;
        _showError = showError;
        _invalidate = invalidate;
    }

    /// <summary>A dialog is open (shared with ADD GAME/CHANGE). Exposed only for the shell to decide whether to re-wire the press; the gate itself already refuses a second pick.</summary>
    public bool Busy => _gate.Busy;

    /// <summary>The camera icon: picks a file and uploads it at once, no confirm step. A pick error or a failed upload shows a one-button dialog through <see cref="_showError"/>; the header/drawer thumbnail stays whatever it was until the upload actually succeeds.</summary>
    public async Task PickAndUploadAsync()
    {
        if (_gate.Busy) return;
        if (_account.User is not { } user) return;
        var pick = await _gate.PickAsync("File.SelectAvatar", "File.AvatarFilter");
        if (!pick.Started) return;
        if (pick.Error is not null) { _showError(new LocText("Client.File.PickerFailed", pick.Error)); return; }
        if (string.IsNullOrEmpty(pick.Path)) return;   // cancelled

        byte[] bytes;
        try { bytes = await Task.Run(() => File.ReadAllBytes(pick.Path!)); }
        catch (Exception ex) { _showError(new LocText("Client.File.PickerFailed", ex.Message)); return; }
        if (_account.User is not { } still1 || still1.SteamId != user.SteamId) return;   // signed out, or a different user signed in, while the file was read
        if (bytes.Length > MaxAvatarBytes) { _showError(new LocText("Client.Profile.Avatar.TooLarge")); return; }

        var token = _account.Server.CurrentToken;
        var ok = await Task.Run(() => _account.Server.PutAvatarAsync(token, Convert.ToBase64String(bytes)));
        if (_account.User is not { } still2 || still2.SteamId != user.SteamId) return;   // signed out, or a different user signed in, while uploading
        if (!ok) { _showError(new LocText("Client.Profile.Avatar.SaveFailed")); return; }

        var finalAvatar = await Task.Run(() => _account.Server.FetchAvatarAsync(user.AccountId, forceRefresh: true));
        if (_account.User is not { } still3 || still3.SteamId != user.SteamId) return;
        _account.ApplySelfProfile(null, finalAvatar);
        _invalidate();
    }
}
