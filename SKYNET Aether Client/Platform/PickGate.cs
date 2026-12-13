namespace SKYNET.Aether.Client.Platform;

// Add game and game settings (S7): the file picker seam. The real picker is FilePicker.cs (the only file that names the OS dialog); the consumers take the gate below, and a test
// passes its own IFilePicker, so no real dialog can ever open from a check.

/// <summary>Asks the user for a file; null = cancelled. Title and filter are Loc keys, resolved when the dialog opens. The task completes when the dialog is closed, not before.</summary>
internal interface IFilePicker
{
    Task<string?> PickFileAsync(string titleKey, string filterKey);
}

/// <param name="Started">False when another pick was still open (nothing was asked).</param>
/// <param name="Error">The picker's exception message, null when it worked.</param>
internal sealed record PickResult(bool Started, string? Path, string? Error);

/// <summary>
/// The one busy flag of every pick (ADD GAME and CHANGE share it). Its lifetime is the dialog's: set when the pick starts, cleared when the picker's task ends (the dialog closed or
/// failed), never by a screen being left: leaving a screen cannot close an OS dialog, so a second dialog must stay impossible until the first one ends. UI thread only.
/// </summary>
internal sealed class PickGate
{
    private readonly IFilePicker _picker;
    private readonly Action _invalidate;

    public PickGate(IFilePicker picker, Action invalidate) { _picker = picker; _invalidate = invalidate; }

    /// <summary>A dialog is open: the buttons that open one are dimmed and disabled.</summary>
    public bool Busy { get; private set; }

    public async Task<PickResult> PickAsync(string titleKey, string filterKey)
    {
        if (Busy) return new PickResult(false, null, null);
        Busy = true;
        _invalidate();
        try { return new PickResult(true, await _picker.PickFileAsync(titleKey, filterKey), null); }
        catch (Exception ex) { return new PickResult(true, null, ex.Message); }
        finally { Busy = false; _invalidate(); }
    }
}
