namespace SKYNET.Aether.Client.Screens.Library;

/// <summary>
/// Serializes removal confirmation, write, and post-write cleanup for each game id. UI-thread continuations keep the
/// existence check and state updates on the library's owner thread; the config write itself remains in ConfigWriter.
/// </summary>
internal sealed class RemoveGameFlow
{
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, Task<bool>> _ask;
    private readonly Func<string, bool> _exists;
    private readonly Func<string, Task<bool>> _write;
    private readonly Func<string, Task> _afterWrite;

    public RemoveGameFlow(
        Func<string, Task<bool>> ask,
        Func<string, bool> exists,
        Func<string, Task<bool>> write,
        Func<string, Task> afterWrite)
    {
        _ask = ask;
        _exists = exists;
        _write = write;
        _afterWrite = afterWrite;
    }

    /// <summary>Begins one removal. Duplicate requests for the same id, ignoring case, are discarded until cleanup ends.</summary>
    public async Task RequestAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_active.Add(id)) return;
        try
        {
            if (!await _ask(id) || !_exists(id)) return;
            if (!await _write(id)) return;
            await _afterWrite(id);
        }
        finally
        {
            _active.Remove(id);
        }
    }
}
