using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Ui;

/// <summary>
/// One confirm (or info) dialog. Ids are <c>&lt;Prefix&gt;-modal|-backdrop|-cancel|-confirm</c>. Title and button are Loc keys and the text a renderer
/// over keys and arguments, so everything is re-rendered in the current language. An info dialog has no cancel button.
/// </summary>
internal sealed record ModalSpec(string Prefix, string TitleKey, Func<string> Text, string ConfirmKey, bool Danger, bool HasCancel = true, string CancelKey = "Common.Cancel");

/// <summary>
/// The shell's confirm dialogs (the server's sn-confirm markup, see <c>ModalsView.cs</c>). One is shown at a time, later asks wait their turn; every ask is a
/// task that ends when a button is pressed or when its owner (a game id) goes away: <see cref="CancelOwner"/> answers it "cancel" so nothing waits forever.
/// UI thread only; no engine types here (the view is a separate file of the same class).
/// </summary>
internal sealed partial class Modals
{
    private sealed class Ask
    {
        public required string Owner { get; init; }
        public required ModalSpec Spec { get; init; }
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Action _invalidate;
    private readonly Queue<Ask> _waiting = new();
    private Ask? _open;

    public Modals(Action invalidate) { _invalidate = invalidate; }

    /// <summary>The dialog on screen, or null.</summary>
    public ModalSpec? Current => _open?.Spec;

    public static ModalSpec CloseSteam => new("steam", "Upd.CloseSteam.Title", () => Loc.T("Upd.CloseSteam.Text"), "Upd.CloseSteam.Button", Danger: true);

    public static ModalSpec Unfinished(LocText text) => new("unfinished", "Play.UnfinishedTitle", () => text.Display, "Play.LaunchAnyway", Danger: true);

    /// <summary>An info dialog (one button, no cancel); the title is a key, the text a renderer so it follows the language.</summary>
    public static ModalSpec Info(string titleKey, Func<string> text) => new("info", titleKey, text, "Common.Close", Danger: false, HasCancel: false);

    /// <summary>A confirm dialog with the given id prefix (<c>&lt;prefix&gt;-modal|-backdrop|-cancel|-confirm</c>); the cancel button reads <paramref name="cancelKey"/> (Cancel, or Close for a dialog whose "no" is just closing).</summary>
    public static ModalSpec Confirm(string prefix, string titleKey, Func<string> text, string confirmKey, bool danger, string cancelKey = "Common.Cancel") => new(prefix, titleKey, text, confirmKey, danger, true, cancelKey);

    public static ModalSpec UpdateBusy = new("info", "Settings.UpdateBusy.Title", () => Loc.T("Settings.UpdateBusy.Text"), "Common.Close", Danger: false, HasCancel: false);

    /// <summary>Shows the dialog (after the one on screen, if any); true = the confirm button, false = cancel, backdrop or the owner went away.</summary>
    public Task<bool> AskAsync(string owner, ModalSpec spec)
    {
        var ask = new Ask { Owner = owner, Spec = spec };
        if (_open == null) _open = ask; else _waiting.Enqueue(ask);
        _invalidate();
        return ask.Done.Task;
    }

    /// <summary>A button of the dialog on screen was pressed.</summary>
    public void Answer(bool confirmed)
    {
        var ask = _open;
        if (ask == null) return;
        _open = _waiting.Count > 0 ? _waiting.Dequeue() : null;
        ask.Done.TrySetResult(confirmed);
        _invalidate();
    }

    /// <summary>Every dialog of the owner, on screen or waiting, is answered "cancel".</summary>
    public void CancelOwner(string owner)
    {
        var all = new List<Ask>();
        if (_open != null) all.Add(_open);
        all.AddRange(_waiting);
        var rest = new List<Ask>();
        foreach (var a in all)
        {
            if (string.Equals(a.Owner, owner, StringComparison.OrdinalIgnoreCase)) a.Done.TrySetResult(false);
            else rest.Add(a);
        }
        if (rest.Count == all.Count) return;
        _open = rest.FirstOrDefault();
        _waiting.Clear();
        foreach (var a in rest.Skip(1)) _waiting.Enqueue(a);
        _invalidate();
    }

    /// <summary>Cancel all queued dialogs except those owned by the explicitly allowed screen.</summary>
    public void CancelExcept(string allowedOwner)
    {
        var all = new List<Ask>();
        if (_open != null) all.Add(_open);
        all.AddRange(_waiting);
        var keep = all.Where(a => string.Equals(a.Owner, allowedOwner, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var ask in all.Except(keep)) ask.Done.TrySetResult(false);
        _open = keep.FirstOrDefault();
        _waiting.Clear();
        foreach (var ask in keep.Skip(1)) _waiting.Enqueue(ask);
        if (keep.Count != all.Count) _invalidate();
    }
}
