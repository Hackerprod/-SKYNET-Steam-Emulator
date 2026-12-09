using System.Diagnostics;
using System.Threading;

namespace SKYNET.Client.Diag;

/// <summary>
/// What a diagnosed headless launch does with the observer's events: writes them to the <c>--status-file</c> feed (when one was given) and lets the launcher wait for the final report before it
/// exits. WPF-free and independent of <c>GameLauncher</c>, so a console harness drives it. Every write is serialised under one lock (one temp name is enough), a write that fails is only logged, and
/// nothing here throws. The wait does not depend on the feed: a diagnosed run without one (the <c>SKYNET_DIAGNOSE</c> dev switch) also gets its final bundle written.
/// </summary>
public sealed class DiagStatusSink
{
    private readonly object _gate = new object();
    private readonly string? _file;
    private readonly Action<string> _log;
    private readonly ManualResetEventSlim _done = new ManualResetEventSlim(false);
    private bool _sawVerdict;
    private bool _finished;

    /// <param name="file">The feed file, or null when the caller asked for none.</param>
    public DiagStatusSink(string? file, Action<string> log)
    {
        _file = string.IsNullOrWhiteSpace(file) ? null : file;
        _log = log;
    }

    public bool HasFile => _file != null;
    public bool IsFinished { get { lock (_gate) return _finished; } }

    /// <summary>The launch worked and nothing was judged yet. Never replaces a verdict that arrived first.</summary>
    public void Watching()
    {
        lock (_gate)
        {
            if (_sawVerdict || _finished) return;
            Put(DiagStatus.Watch());
        }
    }

    /// <summary>A verdict of the running game.</summary>
    public void Verdict(VerdictResult v)
    {
        lock (_gate)
        {
            if (_finished) return;
            _sawVerdict = true;
            Put(DiagStatus.From(v, finished: false, worstWasEarlier: false, bundleDir: null));
        }
    }

    /// <summary>The report of the finished run: <paramref name="v"/> is <c>RunReport.Verdict</c> (the final verdict when it is a problem, else the worst one seen), the one the player is told.</summary>
    public void Finished(VerdictResult v, bool worstWasEarlier, string? bundleDir)
    {
        lock (_gate)
        {
            if (_finished) return;
            _sawVerdict = true;
            _finished = true;
            Put(DiagStatus.From(v, finished: true, worstWasEarlier: worstWasEarlier, bundleDir: bundleDir));
        }
        _done.Set();
    }

    private void Put(DiagStatus s)
    {
        if (_file == null) return;
        if (!s.Write(_file)) _log($"status file not written: {_file}");
    }

    /// <summary>
    /// Waits for <see cref="Finished"/>. True when the report arrived; false when the observer is gone for one second without one (it failed to start or died: the observer's own release runs just
    /// before its Finished event, hence the grace) or <paramref name="max"/> passed. A bounded wait: the process exit ends whatever is left.
    /// </summary>
    public bool WaitFinished(TimeSpan max, Func<bool> observerAlive)
    {
        var sw = Stopwatch.StartNew();
        long goneSince = -1;
        while (sw.Elapsed < max)
        {
            if (_done.Wait(50)) return true;
            bool alive;
            try { alive = observerAlive(); } catch (Exception) { alive = false; }
            if (alive) goneSince = -1;
            else if (goneSince < 0) goneSince = sw.ElapsedMilliseconds;
            else if (sw.ElapsedMilliseconds - goneSince >= 1000) return _done.IsSet;
        }
        return _done.IsSet;
    }
}
