namespace SKYNET.Aether.Client.Shell;

/// <summary>
/// Real <see cref="IInstanceGuard"/>: a named mutex (the first instance owns it) and a named auto-reset event (a second instance sets it, the first waits on it). The names are constructor
/// parameters: <see cref="Program"/> passes the real ones, a test passes GUID names. Both are created before the mutex is tried, so a signal sent before the first one listens stays set until it does.
/// An object that belongs to a process we may not open (an elevated first instance, another integrity level) makes this instance "not first, cannot signal"; it never throws.
/// </summary>
internal sealed class InstanceGuard : IInstanceGuard
{
    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _activate;
    private readonly ManualResetEvent _stop = new(false);
    private Thread? _listener;
    private bool _disposed;

    public bool IsFirst { get; }

    public InstanceGuard(string mutexName, string eventName)
    {
        try { _activate = new EventWaitHandle(false, EventResetMode.AutoReset, eventName); }
        catch (UnauthorizedAccessException) { _activate = null; }
        try
        {
            _mutex = new Mutex(true, mutexName, out var created);
            IsFirst = created;
            if (!created) { _mutex.Dispose(); _mutex = null; }
        }
        catch (UnauthorizedAccessException) { _mutex = null; IsFirst = false; }
    }

    public void SignalFirst()
    {
        try { _activate?.Set(); } catch (Exception) { /* the first instance is gone or unreachable */ }
    }

    public void Listen(Action onActivate)
    {
        if (_activate == null || _listener != null) return;
        _listener = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activate, _stop };
            while (true)
            {
                int i;
                try { i = WaitHandle.WaitAny(handles); } catch (Exception) { return; }   // disposed under us
                if (i != 0) return;
                try { onActivate(); } catch (Exception) { /* a failing callback must not end the listener */ }
            }
        }) { IsBackground = true, Name = "instance-activate" };
        _listener.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stop.Set(); } catch (Exception) { }
        _listener?.Join(1000);
        try { if (IsFirst) _mutex?.ReleaseMutex(); } catch (Exception) { /* not owned by this thread */ }
        _mutex?.Dispose();
        _activate?.Dispose();
        _stop.Dispose();
    }
}
