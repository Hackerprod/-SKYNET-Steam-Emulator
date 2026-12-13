using SKYNET.Client.Models;
using SKYNET.Client.Services;

namespace SKYNET.Aether.Client.Services.Config;

internal enum WriteStatus { Ok, Busy, Unreadable, Failed, OldLauncher }

/// <param name="Message">The OS or parse message for Failed and Unreadable.</param>
/// <param name="StampTicks">config.json's last-write ticks after a successful write (the watcher ignores this write).</param>
internal sealed record WriteOutcome(WriteStatus Status, string? Message, long StampTicks, long StampLength)
{
    public bool Ok => Status == WriteStatus.Ok;
}

/// <summary>
/// The client's only way to change the launcher's config.json: <see cref="ConfigStore.Mutate"/> (fresh read, pure action, write under
/// <c>config.json.lock</c>), one write at a time in the order of the presses, off the UI thread. The WPF launcher holds a stale copy of the
/// config and its whole-file Save would undo a client edit, so a write is refused while its single-instance mutex exists (checked at write time).
/// <para>
/// Threading: <see cref="WriteAsync"/> is called on the UI thread; the continuations resume there (the engine installs its synchronization
/// context), so <see cref="Pending"/>, <see cref="Notice"/> and the events are UI-thread state. Only the Mutate itself runs on the pool.
/// </para>
/// </summary>
internal sealed class ConfigWriter
{
    /// <summary>The launcher's single-instance mutex (SingleInstanceGuard.MutexName).</summary>
    internal const string LauncherMutexName = "SKYNET.SteamClient.SingleInstance";

    private readonly Func<bool> _launcherRunning;
    private Task _last = Task.CompletedTask;

    /// <param name="launcherRunning">The write guard (null: <see cref="LauncherRunning"/>, the real mutex check; a test passes its own so it never depends on the machine's launcher).</param>
    public ConfigWriter(Func<bool>? launcherRunning = null) { _launcherRunning = launcherRunning ?? LauncherRunning; }

    /// <summary>Queued plus running writes; the sort fields of a reload are applied only while this is 0.</summary>
    public int Pending { get; private set; }

    /// <summary>The line the shell shows after a failed write; cleared by the next successful write or by a foreign-change reload with nothing pending.</summary>
    public LocText? Notice { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="Notice"/> changes.</summary>
    public event Action? NoticeChanged;

    /// <summary>Raised on the UI thread after each write's outcome was applied (Pending already decremented).</summary>
    public event Action<WriteOutcome>? Applied;

    /// <summary>
    /// Queues <paramref name="action"/> (it sets ABSOLUTE values, never toggles; pure: it runs on a fresh copy of the file). A failure sets the notice
    /// unless <paramref name="silent"/>; a success clears it (a silent one does not). UI thread only.
    /// </summary>
    public async Task<WriteOutcome> WriteAsync(Action<AppConfig> action, bool silent = false)
    {
        Pending++;
        var prev = _last;
        var mine = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _last = mine.Task;
        WriteOutcome outcome;
        try
        {
            await prev;
            outcome = await Task.Run(() => Write(action));
        }
        catch (Exception ex) { outcome = new WriteOutcome(WriteStatus.Failed, ex.Message, 0, 0); }
        finally { mine.SetResult(true); }

        Pending--;
        if (outcome.Ok) { if (!silent) SetNotice(null); }   // a silent success is nothing the user did: it must not clear a failure line that was not read yet
        else if (!silent) SetNotice(NoticeFor(outcome));
        Applied?.Invoke(outcome);
        return outcome;
    }

    /// <summary>Pool thread. Guard, then Mutate.</summary>
    private WriteOutcome Write(Action<AppConfig> action)
    {
        if (_launcherRunning()) return new WriteOutcome(WriteStatus.OldLauncher, null, 0, 0);
        var r = ConfigStore.Mutate(action);
        return new WriteOutcome(r.Status switch
        {
            ConfigWriteStatus.Ok => WriteStatus.Ok,
            ConfigWriteStatus.Busy => WriteStatus.Busy,
            ConfigWriteStatus.Unreadable => WriteStatus.Unreadable,
            _ => WriteStatus.Failed,
        }, r.Message, r.StampTicks, r.StampLength);
    }

    /// <summary>True when the WPF launcher's single-instance mutex exists in this session (access denied counts as present: an elevated launcher).</summary>
    internal static bool LauncherRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(LauncherMutexName, out var m)) { m.Dispose(); return true; }
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (Exception) { return false; }
    }

    private static LocText NoticeFor(WriteOutcome o) => o.Status switch
    {
        WriteStatus.Busy => new LocText("Client.Config.SaveBusy"),
        WriteStatus.Unreadable => new LocText("Client.Config.Unreadable", o.Message ?? ""),
        WriteStatus.OldLauncher => new LocText("Client.Config.OldLauncher"),
        _ => new LocText("Client.Config.SaveFailed", o.Message ?? ""),
    };

    /// <summary>Shows the "exit the old launcher" notice without writing: the capture card's network toggle changes the Windows trust store, so it checks the guard before anything is asked. UI thread.</summary>
    public void ShowOldLauncher() => SetNotice(new LocText("Client.Config.OldLauncher"));

    /// <summary>Clears the notice (its close button, or a foreign-change reload that made the file the truth). UI thread.</summary>
    public void ClearNotice() => SetNotice(null);

    private void SetNotice(LocText? n)
    {
        if (ReferenceEquals(Notice, n) || (Notice is null && n is null)) return;
        Notice = n;
        NoticeChanged?.Invoke();
    }
}

/// <summary>
/// Polls config.json's stamp (last-write ticks and length: two local stat calls, nothing on the server) once a second and calls
/// <paramref name="onChange"/> on the UI thread when it differs from <see cref="Known"/>. <see cref="Known"/> is set by every load (the stamp taken just
/// before the read, so a change during the read is seen on the next tick) and by a write's own stamp, so the client's own writes do not trigger a reload.
/// </summary>
internal sealed class ConfigWatcher
{
    private readonly object _gate = new();
    private (long, long) _known = ConfigStore.Stamp();

    public (long Ticks, long Length) Known
    {
        get { lock (_gate) return _known; }
        set { lock (_gate) _known = value; }
    }

    /// <summary>Marks the next tick as changed (a failed read must be retried even though the file did not change again).</summary>
    public void Invalidate() => Known = (long.MinValue, long.MinValue);

    /// <summary>Runs until <paramref name="ct"/> is cancelled. Call on the UI thread: the continuations (and <paramref name="onChange"/>) resume there.</summary>
    public async Task RunAsync(Action onChange, CancellationToken ct, int periodMs = 1000)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(periodMs, ct); }
            catch (OperationCanceledException) { return; }
            var s = await Task.Run(ConfigStore.Stamp);
            if (ct.IsCancellationRequested) return;
            if (s != Known) { Known = s; onChange(); }
        }
    }
}
