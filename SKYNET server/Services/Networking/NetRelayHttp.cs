using System.Globalization;
using System.Text;

namespace SKYNET_server.Services.Networking;

/// <summary>
/// Incremental HTTP/1.1 reader for one direction of a flow (the relay never re-serialises: it only watches the bytes it forwards).
/// Handles Content-Length, chunked and until-close bodies, keep-alive and pipelining (requests are matched to responses in order).
/// Any parse problem, an upgrade, CONNECT or an HTTP/2 preface switches the direction to raw chunk records. Never throws.
/// </summary>
internal sealed class NetRelayHttp
{
    private enum State { Head, Fixed, ChunkSize, ChunkData, ChunkDataEnd, Trailers, UntilClose, Raw }

    private const int MaxHead = 64 * 1024;
    private const int MaxLine = 8 * 1024;

    private readonly NetRelayRecorder _recorder;
    private readonly NetRelayFlow _flow;
    private readonly bool _isRequest;
    private readonly string _dir;

    private State _state = State.Head;
    private byte[] _head = new byte[2048];
    private int _headLen;
    private readonly List<byte> _line = new();

    private string _a = string.Empty;
    private string _b = string.Empty;
    private string _c = string.Empty;
    private List<string[]> _headers = new();
    private int _seq;
    private string? _method;
    private bool _chunked;
    private long _remaining;
    private MemoryStream _body = new();
    private long _bodyLen;

    public NetRelayHttp(NetRelayRecorder recorder, NetRelayFlow flow, bool isRequest)
    {
        _recorder = recorder;
        _flow = flow;
        _isRequest = isRequest;
        _dir = isRequest ? "c2s" : "s2c";
    }

    public static string? GetHeader(List<string[]> headers, string name)
    {
        foreach (var h in headers)
        {
            if (h[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return h[1];
            }
        }

        return null;
    }

    public void Feed(ReadOnlySpan<byte> data)
    {
        try
        {
            FeedCore(data);
        }
        catch (Exception ex)
        {
            // Everything not yet recorded is kept: the buffered head when one is pending, else the chunk being fed.
            _state = State.Raw;
            var pending = _headLen > 0 ? _head.AsSpan(0, _headLen).ToArray() : data.ToArray();
            _headLen = 0;
            Safe(() =>
            {
                _recorder.Meta(_flow, "http-parse-error", ex.Message, new Dictionary<string, object?> { ["dir"] = _dir });
                _recorder.WriteRaw(_flow, _dir, pending);
            });
        }
    }

    /// <summary>The direction ended: a response without a length ends here.</summary>
    public void Finish()
    {
        try
        {
            if (_state == State.UntilClose)
            {
                Complete();
            }
        }
        catch (Exception)
        {
        }
    }

    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
        }
    }

    private void FeedCore(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            if (_flow.Raw)
            {
                _state = State.Raw;
            }

            switch (_state)
            {
                case State.Raw:
                    _recorder.WriteRaw(_flow, _dir, data);
                    return;
                case State.Head:
                    data = ConsumeHead(data);
                    break;
                case State.Fixed:
                {
                    var take = (int)Math.Min(_remaining, data.Length);
                    AppendBody(data[..take]);
                    _remaining -= take;
                    data = data[take..];
                    if (_remaining == 0)
                    {
                        Complete();
                    }

                    break;
                }
                case State.UntilClose:
                    AppendBody(data);
                    return;
                case State.ChunkSize:
                    if (ReadLine(ref data))
                    {
                        var text = Encoding.ASCII.GetString(_line.ToArray());
                        _line.Clear();
                        var semi = text.IndexOf(';');
                        if (semi >= 0)
                        {
                            text = text[..semi];
                        }

                        var size = long.Parse(text.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                        if (size == 0)
                        {
                            _state = State.Trailers;
                        }
                        else
                        {
                            _remaining = size;
                            _state = State.ChunkData;
                        }
                    }

                    break;
                case State.ChunkData:
                {
                    var take = (int)Math.Min(_remaining, data.Length);
                    AppendBody(data[..take]);
                    _remaining -= take;
                    data = data[take..];
                    if (_remaining == 0)
                    {
                        _state = State.ChunkDataEnd;
                    }

                    break;
                }
                case State.ChunkDataEnd:
                    if (ReadLine(ref data))
                    {
                        _line.Clear();
                        _state = State.ChunkSize;
                    }

                    break;
                case State.Trailers:
                    if (ReadLine(ref data))
                    {
                        var empty = _line.Count == 0 || (_line.Count == 1 && _line[0] == (byte)'\r');
                        _line.Clear();
                        if (empty)
                        {
                            Complete();
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>Adds bytes to the current line; true when the LF was reached (the line, without LF, is in <c>_line</c>).</summary>
    private bool ReadLine(ref ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] == (byte)'\n')
            {
                AddLine(data[..i]);
                data = data[(i + 1)..];
                return true;
            }
        }

        AddLine(data);
        data = default;
        return false;
    }

    private void AddLine(ReadOnlySpan<byte> part)
    {
        if (_line.Count + part.Length > MaxLine)
        {
            throw new FormatException("line too long");
        }

        foreach (var b in part)
        {
            _line.Add(b);
        }
    }

    private ReadOnlySpan<byte> ConsumeHead(ReadOnlySpan<byte> data)
    {
        var old = _headLen;
        if (_headLen + data.Length > _head.Length)
        {
            Array.Resize(ref _head, Math.Max(_head.Length * 2, _headLen + data.Length));
        }

        data.CopyTo(_head.AsSpan(_headLen));
        _headLen += data.Length;

        // The buffered bytes stay in _head when this throws: Feed records them as raw.
        if (old == 0 && (_isRequest ? (_head[0] < 'A' || _head[0] > 'Z') : _head[0] != 'H'))
        {
            throw new FormatException("not an HTTP message");
        }

        var end = -1;
        for (var i = Math.Max(0, old - 3); i + 3 < _headLen; i++)
        {
            if (_head[i] == '\r' && _head[i + 1] == '\n' && _head[i + 2] == '\r' && _head[i + 3] == '\n')
            {
                end = i + 4;
                break;
            }
        }

        for (var i = old; i < (end < 0 ? _headLen : end); i++)
        {
            if (_head[i] == 0 || (_head[i] < 0x20 && _head[i] != 13 && _head[i] != 10 && _head[i] != 9))
            {
                throw new FormatException("binary data in header block");
            }
        }

        if ((end < 0 ? _headLen : end) > MaxHead)
        {
            throw new FormatException("header block too large");
        }

        if (end < 0)
        {
            return default;
        }

        var excess = _headLen - end;
        var leftover = data[(data.Length - excess)..];
        var text = Encoding.Latin1.GetString(_head, 0, end - 4);
        ParseHead(text);
        _headLen = 0;
        return leftover;
    }

    private void ParseHead(string text)
    {
        var lines = text.Split("\r\n");
        var start = lines[0].Split(' ', 3);
        _headers = new List<string[]>();
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                throw new FormatException("bad header line");
            }

            _headers.Add([lines[i][..colon].Trim(), lines[i][(colon + 1)..].Trim()]);
        }

        _chunked = false;
        _body = new MemoryStream();
        _bodyLen = 0;
        _method = null;

        if (_isRequest)
        {
            if (start.Length != 3 || !start[2].StartsWith("HTTP/", StringComparison.Ordinal))
            {
                throw new FormatException("bad request line");
            }

            _a = start[0];
            _b = start[1];
            _c = start[2];
            if (_c.StartsWith("HTTP/2", StringComparison.Ordinal))
            {
                _recorder.Meta(_flow, "h2-client", "prior-knowledge HTTP/2 preface");
                _state = State.Raw;
                _flow.Raw = true;
                return;
            }

            _seq = _flow.NextSeq();
            _flow.Pending.Enqueue((_a, _seq));
        }
        else
        {
            if (start.Length < 2 || !start[0].StartsWith("HTTP/", StringComparison.Ordinal) || !int.TryParse(start[1], out var status))
            {
                throw new FormatException("bad status line");
            }

            _a = start[0];
            _b = start[1];
            _c = start.Length > 2 ? start[2] : string.Empty;
            if (status >= 100 && status < 200 && status != 101)
            {
                // Interim response: not recorded, the final response follows.
                _state = State.Head;
                return;
            }

            if (_flow.Pending.TryDequeue(out var pending))
            {
                _method = pending.Method;
                _seq = pending.Seq;
            }
            else
            {
                _seq = -1;
            }
        }

        var te = GetHeader(_headers, "Transfer-Encoding");
        var length = GetHeader(_headers, "Content-Length");
        var noBody = false;
        if (!_isRequest)
        {
            var status = int.Parse(_b, CultureInfo.InvariantCulture);
            noBody = string.Equals(_method, "HEAD", StringComparison.OrdinalIgnoreCase) || status == 204 || status == 304 || status == 101
                || (string.Equals(_method, "CONNECT", StringComparison.OrdinalIgnoreCase) && status >= 200 && status < 300);
        }

        if (noBody)
        {
            Complete();
        }
        else if (te != null && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            _chunked = true;
            _state = State.ChunkSize;
        }
        else if (length != null)
        {
            _remaining = long.Parse(length, NumberStyles.None, CultureInfo.InvariantCulture);
            if (_remaining == 0)
            {
                Complete();
            }
            else
            {
                _state = State.Fixed;
            }
        }
        else if (_isRequest)
        {
            Complete();
        }
        else
        {
            _state = State.UntilClose;
        }
    }

    private void AppendBody(ReadOnlySpan<byte> data)
    {
        _body.Write(data);
        _bodyLen += data.Length;
    }

    private void Complete()
    {
        _state = State.Head;
        var body = _body.ToArray();
        if (_isRequest)
        {
            _recorder.WriteRequest(_flow, _seq, _a, _b, _c, _headers, body, _bodyLen, _chunked, _flow.DemotedMarker);
            if (_a.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                _flow.Raw = true;
            }
        }
        else
        {
            var status = int.Parse(_b, CultureInfo.InvariantCulture);
            _recorder.WriteResponse(_flow, _seq, status, _c, _a, _headers, body, _bodyLen, _chunked, _flow.DemotedMarker);
            if (status == 101 || (string.Equals(_method, "CONNECT", StringComparison.OrdinalIgnoreCase) && status >= 200 && status < 300))
            {
                _flow.Raw = true;
            }
        }

        _body = new MemoryStream();
        _bodyLen = 0;
    }
}
