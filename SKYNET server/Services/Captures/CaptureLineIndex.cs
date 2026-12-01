namespace SKYNET_server.Services.Captures;

/// <summary>
/// Byte offsets of the complete lines of one append-only jsonl file. Built lazily, extended incrementally when the file grows
/// (only the new bytes are scanned) and rebuilt when the file shrinks. Lines are read back by seeking, so a file of any size
/// is never held in memory: the index costs eight bytes per line.
/// </summary>
public sealed class CaptureLineIndex
{
    private readonly string _path;
    private readonly object _gate = new();
    private long[] _starts = new long[1025];
    private int _count;

    public CaptureLineIndex(string path)
    {
        _path = path;
    }

    public string Path => _path;

    /// <summary>Scans bytes appended since the last call and returns the number of complete lines.</summary>
    public int Update()
    {
        lock (_gate)
        {
            if (!File.Exists(_path))
            {
                _count = 0;
                return 0;
            }

            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _starts[_count])
            {
                _count = 0;
                _starts[0] = 0;
            }

            var pos = _starts[_count];
            if (fs.Length == pos)
            {
                return _count;
            }

            fs.Position = pos;
            var buffer = new byte[1 << 20];
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                var span = buffer.AsSpan(0, read);
                var from = 0;
                int hit;
                while ((hit = span[from..].IndexOf((byte)'\n')) >= 0)
                {
                    from += hit + 1;
                    if (_count + 2 >= _starts.Length)
                    {
                        Array.Resize(ref _starts, _starts.Length * 2);
                    }

                    _count++;
                    _starts[_count] = pos + from;
                }

                pos += read;
            }

            return _count;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>The bytes of one line without its line ending, or null when the line does not exist.</summary>
    public byte[]? ReadLine(int line)
    {
        long start;
        long end;
        lock (_gate)
        {
            if (line < 0 || line >= _count)
            {
                return null;
            }

            start = _starts[line];
            end = _starts[line + 1];
        }

        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        fs.Position = start;
        var data = new byte[end - start];
        fs.ReadExactly(data);
        return Trim(data);
    }

    /// <summary>Streams lines from (inclusive) up to to (exclusive) with sequential reads.</summary>
    public IEnumerable<(int Line, byte[] Data)> ReadLines(int from, int to)
    {
        long[] offsets;
        lock (_gate)
        {
            to = Math.Min(to, _count);
            if (from >= to)
            {
                yield break;
            }

            offsets = new long[to - from + 1];
            Array.Copy(_starts, from, offsets, 0, offsets.Length);
        }

        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20);
        fs.Position = offsets[0];
        for (var i = 0; i < offsets.Length - 1; i++)
        {
            var data = new byte[offsets[i + 1] - offsets[i]];
            fs.ReadExactly(data);
            yield return (from + i, Trim(data));
        }
    }

    private static byte[] Trim(byte[] data)
    {
        var length = data.Length;
        while (length > 0 && (data[length - 1] == (byte)'\n' || data[length - 1] == (byte)'\r'))
        {
            length--;
        }

        return length == data.Length ? data : data.AsSpan(0, length).ToArray();
    }
}
