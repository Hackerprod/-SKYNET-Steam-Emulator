namespace SKYNET.Hook;

/// <summary>
/// Background writer of one small state file: the game thread only marks it dirty (O(1)); one pooled worker renders the latest state and writes
/// it (temp file, then replace). Marks that arrive while a write runs coalesce into one more write, so the writes stay bounded.
/// </summary>
internal sealed class CoalescedWriter
{
    private readonly string _path;
    private readonly Func<string> _render;   // called on the worker; takes the owner's lock itself
    private int _state;                      // 0 idle, 1 writing (clean), 2 dirty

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
