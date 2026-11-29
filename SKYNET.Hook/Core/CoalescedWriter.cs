namespace SKYNET.Hook;

/// <summary>
/// Background writer of one small state file: the game thread only marks it dirty (O(1)); one pooled worker renders the latest state and writes
/// it (temp file, then replace). Marks that arrive while a write runs coalesce into one more write, and two writes start at least one second apart,
/// so a game that changes the state every frame costs at most one write per second.
/// </summary>
internal sealed class CoalescedWriter
{
    private readonly string _path;
    private readonly Func<string> _render;   // called on the worker; copies its snapshot under the owner's lock and serialises outside it
    private int _state;                      // 0 idle, 1 writing (clean), 2 dirty
    private const int MinIntervalMs = 1000;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private long _lastStartMs = -MinIntervalMs;   // worker only

    public CoalescedWriter(string path, Func<string> render) { _path = path; _render = render; }

    public void MarkDirty()
    {
        while (true)
        {
            var s = Volatile.Read(ref _state);
            if (s == 2) return;
            if (Interlocked.CompareExchange(ref _state, 2, s) != s) continue;
            if (s == 0) ThreadPool.QueueUserWorkItem(_ => Run());
            return;
        }
    }

    private void Run()
    {
        do
        {
            var wait = _lastStartMs + MinIntervalMs - _clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)wait);   // marks arriving meanwhile coalesce into this write
            _lastStartMs = _clock.ElapsedMilliseconds;
            Interlocked.Exchange(ref _state, 1);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, _render());
                if (File.Exists(_path)) File.Replace(tmp, _path, null); else File.Move(tmp, _path);
            }
            catch (Exception ex) { Log.W("write " + _path + " failed: " + ex.Message); }
        } while (Interlocked.CompareExchange(ref _state, 0, 1) != 1);
    }
}
