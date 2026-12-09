using System.Windows.Forms;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Platform;

/// <summary>
/// The real file picker, and the only file that names the OS open-file dialog. The engine has no public window handle yet, so the dialog has no owner: it runs on its own background
/// STA thread (never on the UI thread: its nested message loop would re-enter the engine's handlers from inside a click handler) and is an ordinary top-level window of the process, not
/// modal to the client window. The thread is a background one, so closing the client ends the process with the dialog. The task completes when the dialog closes (the thread's last
/// act), so <see cref="PickGate"/> keeps ADD GAME and CHANGE disabled for exactly as long as the dialog lives. With an owner window handle (an engine addition) only this class changes.
/// </summary>
internal sealed class RealFilePicker : IFilePicker
{
    public Task<string?> PickFileAsync(string titleKey, string filterKey)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var dlg = new OpenFileDialog { Title = Loc.T(titleKey), Filter = Loc.T(filterKey), CheckFileExists = true };
                done.TrySetResult(dlg.ShowDialog() == DialogResult.OK ? dlg.FileName : null);
            }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "file-picker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
