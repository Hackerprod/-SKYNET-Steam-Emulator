using System.Globalization;
using System.Text;

namespace SKYNET_server.Services.Networking;

internal enum WireStatus
{
    Message,
    Eof,
    Demote,
}

/// <summary>One parsed HTTP/1.1 message. <see cref="Raw"/> is every byte as received (head, chunk framing, body); <see cref="Body"/> is de-chunked and still content-encoded.</summary>
internal sealed class WireMessage
{
    /// <summary>Request: method, target, version. Response: version, status, reason.</summary>
    public string A = string.Empty;
    public string B = string.Empty;
    public string C = string.Empty;
    public List<string[]> Headers = new();
    public byte[] Raw = [];
    public byte[] Body = [];
    public bool Chunked;

    /// <summary>A response without a length: it ended with the connection.</summary>
    public bool CloseDelimited;

    /// <summary>The connection broke before the message was complete; everything received is in <see cref="Raw"/>.</summary>
    public bool Truncated;

    public int Status => int.TryParse(B, NumberStyles.None, CultureInfo.InvariantCulture, out var status) ? status : 0;
}

/// <summary>
/// Outcome of one read. A demotion means the message cannot be handled by the module path (parse problem, HTTP/2, size over the cap):
/// <see cref="Sent"/> are consumed bytes that already went to the sink, <see cref="Unsent"/> are consumed or buffered bytes that did not.
/// </summary>
internal sealed class WireResult
{
    public WireStatus Status;
    public WireMessage? Message;
    public string Reason = string.Empty;
    public byte[] Sent = [];
    public byte[] Unsent = [];
}

/// <summary>
/// Active HTTP/1.1 reader for one connection of a claimed host: parses heads, Content-Length and chunked bodies and keeps bytes that arrived behind the
/// current message (pipelining). Responses can be relayed to a sink while they are read. Interim 1xx responses are skipped.
/// </summary>
internal sealed class HttpWireReader
{
    private const int MaxHead = 64 * 1024;

    private sealed class DemoteException(string reason) : Exception(reason);

    private sealed class Pass
    {
        public bool IsRequest;
        public string? RequestMethod;
        public int Cap;
        public Func<ReadOnlyMemory<byte>, Task>? Sink;
        public readonly MemoryStream Raw = new();
        public readonly MemoryStream Body = new();
        public long Sent;
        public bool Relaying;
    }

    private readonly Stream _stream;
    private byte[] _buf = new byte[16 * 1024];
    private int _pos;
    private int _len;

    public HttpWireReader(Stream stream)
    {
        _stream = stream;
    }

    /// <summary>Total bytes read from the stream.</summary>
    public long BytesRead { get; private set; }

    /// <summary>Bytes that were read from the stream but not consumed by a message.</summary>
    public byte[] Unconsumed() => _buf.AsSpan(_pos, _len - _pos).ToArray();

    /// <param name="onHead">Called with the parsed head before the body is read (used to answer <c>Expect: 100-continue</c>).</param>
    public Task<WireResult> ReadRequestAsync(int cap, Func<WireMessage, Task>? onHead, CancellationToken ct)
        => ReadAsync(new Pass { IsRequest = true, Cap = cap }, onHead, ct);

    /// <param name="sink">Receives the response bytes as they are consumed (after the head parsed); interim responses are not passed.</param>
    public Task<WireResult> ReadResponseAsync(string requestMethod, int cap, Func<ReadOnlyMemory<byte>, Task> sink, CancellationToken ct)
        => ReadAsync(new Pass { RequestMethod = requestMethod, Cap = cap, Sink = sink }, null, ct);

    private async Task<WireResult> ReadAsync(Pass pass, Func<WireMessage, Task>? onHead, CancellationToken ct)
    {
        var message = new WireMessage();
        try
        {
            while (true)
            {
                if (!await ReadHeadAsync(pass, message, ct))
                {
                    return new WireResult { Status = WireStatus.Eof };
                }

                if (pass.IsRequest || message.Status is < 100 or >= 200 || message.Status == 101)
                {
                    break;
                }

                pass.Raw.SetLength(0);
            }

            if (pass.Sink != null)
            {
                pass.Relaying = true;
                await Relay(pass);
            }

            if (onHead != null)
            {
                await onHead(message);
            }

            await ReadBodyAsync(pass, message, ct);
            Finish(pass, message);
            return new WireResult { Status = WireStatus.Message, Message = message };
        }
        catch (DemoteException ex)
        {
            var raw = pass.Raw.ToArray();
            var unsent = raw.AsSpan((int)pass.Sent).ToArray().Concat(Unconsumed()).ToArray();
            return new WireResult { Status = WireStatus.Demote, Reason = ex.Message, Sent = raw.AsSpan(0, (int)pass.Sent).ToArray(), Unsent = unsent };
        }
        catch (Exception) when (pass.Relaying && !ct.IsCancellationRequested)
        {
            // The response was already being passed on: keep what arrived, the caller closes the connection.
            message.Truncated = true;
            Finish(pass, message);
            return new WireResult { Status = WireStatus.Message, Message = message };
        }
    }

    private static void Finish(Pass pass, WireMessage message)
    {
        message.Raw = pass.Raw.ToArray();
        message.Body = pass.Body.ToArray();
    }

    /// <summary>Reads one head into <paramref name="message"/>; false on a clean end before the first byte.</summary>
    private async Task<bool> ReadHeadAsync(Pass pass, WireMessage message, CancellationToken ct)
    {
        int end;
        while ((end = FindHeadEnd()) < 0)
        {
            if (_len - _pos > MaxHead)
            {
                throw new DemoteException("header block too large");
            }

            if (_len > _pos && !LooksLikeHttp(pass.IsRequest))
            {
                throw new DemoteException("not an HTTP message");
            }

            if (!await FillAsync(ct))
            {
                if (_len == _pos)
                {
                    return false;
                }

                throw new DemoteException("connection ended inside a head");
            }
        }

        if (!LooksLikeHttp(pass.IsRequest))
        {
            throw new DemoteException("not an HTTP message");
        }

        var text = Encoding.Latin1.GetString(_buf, _pos, end - 4);
        if (text.Any(c => c == '\0' || (c < ' ' && c != '\r' && c != '\n' && c != '\t')))
        {
            throw new DemoteException("binary data in header block");
        }

        var lines = text.Split("\r\n");
        var start = lines[0].Split(' ', 3);
        message.Headers = new List<string[]>();
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                throw new DemoteException("bad header line");
            }

            message.Headers.Add([lines[i][..colon].Trim(), lines[i][(colon + 1)..].Trim()]);
        }

        if (pass.IsRequest)
        {
            if (start.Length != 3 || !start[2].StartsWith("HTTP/", StringComparison.Ordinal))
            {
                throw new DemoteException("bad request line");
            }

            if (start[2].StartsWith("HTTP/2", StringComparison.Ordinal))
            {
                throw new DemoteException("prior-knowledge HTTP/2 preface");
            }
        }
        else if (start.Length < 2 || !start[0].StartsWith("HTTP/", StringComparison.Ordinal) || !int.TryParse(start[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            throw new DemoteException("bad status line");
        }

        message.A = start[0];
        message.B = start[1];
        message.C = start.Length > 2 ? start[2] : string.Empty;
        pass.Raw.Write(_buf, _pos, end);
        _pos += end;
        return true;
    }

    private bool LooksLikeHttp(bool isRequest) => isRequest ? _buf[_pos] is >= (byte)'A' and <= (byte)'Z' : _buf[_pos] == (byte)'H';

    /// <summary>Length of the head including the blank line, or -1.</summary>
    private int FindHeadEnd()
    {
        for (var i = _pos; i + 3 < _len; i++)
        {
            if (_buf[i] == '\r' && _buf[i + 1] == '\n' && _buf[i + 2] == '\r' && _buf[i + 3] == '\n')
            {
                return i + 4 - _pos;
            }
        }

        return -1;
    }

    private async Task ReadBodyAsync(Pass pass, WireMessage message, CancellationToken ct)
    {
        var te = NetRelayHttp.GetHeader(message.Headers, "Transfer-Encoding");
        var length = NetRelayHttp.GetHeader(message.Headers, "Content-Length");
        var status = message.Status;
        var noBody = !pass.IsRequest
            && (string.Equals(pass.RequestMethod, "HEAD", StringComparison.OrdinalIgnoreCase) || status == 204 || status == 304 || status == 101 || status is >= 100 and < 200
                || (string.Equals(pass.RequestMethod, "CONNECT", StringComparison.OrdinalIgnoreCase) && status is >= 200 and < 300));
        if (noBody)
        {
            return;
        }

        // Conflicting framing is what request smuggling feeds on: whoever parses it differently decides where the next message starts, so the transparent path gets it untouched.
        if ((te != null && length != null) || message.Headers.Count(h => h[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) > 1
            || message.Headers.Count(h => h[0].Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) > 1)
        {
            throw new DemoteException("conflicting message framing");
        }

        if (te != null && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            message.Chunked = true;
            await ReadChunkedAsync(pass, ct);
        }
        else if (length != null)
        {
            if (!long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var remaining))
            {
                throw new DemoteException("bad Content-Length");
            }

            while (remaining > 0)
            {
                var take = (int)Math.Min(remaining, await AvailableAsync(pass, ct));
                await TakeAsync(pass, take, true);
                remaining -= take;
            }
        }
        else if (!pass.IsRequest)
        {
            message.CloseDelimited = true;
            while (await TryAvailableAsync(ct) is var n and > 0)
            {
                await TakeAsync(pass, n, true);
            }
        }
    }

    private async Task ReadChunkedAsync(Pass pass, CancellationToken ct)
    {
        while (true)
        {
            var sizeLine = await ReadLineAsync(pass, ct);
            var semi = sizeLine.IndexOf(';');
            if (!long.TryParse((semi >= 0 ? sizeLine[..semi] : sizeLine).Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size) || size < 0)
            {
                throw new DemoteException("bad chunk size");
            }

            if (size == 0)
            {
                while ((await ReadLineAsync(pass, ct)).Length > 0)
                {
                }

                return;
            }

            while (size > 0)
            {
                var take = (int)Math.Min(size, await AvailableAsync(pass, ct));
                await TakeAsync(pass, take, true);
                size -= take;
            }

            if ((await ReadLineAsync(pass, ct)).Length != 0)
            {
                throw new DemoteException("bad chunk end");
            }
        }
    }

    /// <summary>One line (CRLF or LF ended) consumed as raw bytes; the text excludes the line end.</summary>
    private async Task<string> ReadLineAsync(Pass pass, CancellationToken ct)
    {
        while (true)
        {
            var lf = Array.IndexOf(_buf, (byte)'\n', _pos, _len - _pos);
            if (lf >= 0)
            {
                var count = lf + 1 - _pos;
                var text = Encoding.Latin1.GetString(_buf, _pos, count).TrimEnd('\r', '\n');
                await TakeAsync(pass, count, false);
                return text;
            }

            if (_len - _pos > 8 * 1024)
            {
                throw new DemoteException("line too long");
            }

            if (!await FillAsync(ct))
            {
                throw EndedEarly(pass, "chunked body");
            }
        }
    }

    /// <summary>Bytes available in the buffer, reading more first when it is empty; a connection that ends here demotes the message.</summary>
    private async Task<int> AvailableAsync(Pass pass, CancellationToken ct)
    {
        var n = await TryAvailableAsync(ct);
        return n > 0 ? n : throw EndedEarly(pass, "body");
    }

    /// <summary>A request that ends early is handed to the transparent path with what arrived; a response that ends early is reported as truncated.</summary>
    private static Exception EndedEarly(Pass pass, string where)
        => pass.IsRequest ? new DemoteException("request ended inside its " + where) : new EndOfStreamException("response ended inside its " + where);

    private async Task<int> TryAvailableAsync(CancellationToken ct)
    {
        if (_pos == _len && !await FillAsync(ct))
        {
            return 0;
        }

        return _len - _pos;
    }

    /// <summary>Consumes <paramref name="count"/> buffered bytes into the raw copy (and the decoded body), passing them to the sink when relaying.</summary>
    private async Task TakeAsync(Pass pass, int count, bool body)
    {
        pass.Raw.Write(_buf, _pos, count);
        if (body)
        {
            pass.Body.Write(_buf, _pos, count);
        }

        var slice = new ReadOnlyMemory<byte>(_buf, _pos, count);
        _pos += count;
        if (pass.Relaying)
        {
            await pass.Sink!(slice);
            pass.Sent = pass.Raw.Length;
        }

        if (pass.Raw.Length > pass.Cap)
        {
            throw new DemoteException("message larger than " + pass.Cap + " bytes");
        }
    }

    private static async Task Relay(Pass pass)
    {
        var raw = pass.Raw.ToArray();
        await pass.Sink!(raw);
        pass.Sent = raw.Length;
    }

    private async Task<bool> FillAsync(CancellationToken ct)
    {
        if (_pos == _len)
        {
            _pos = 0;
            _len = 0;
        }
        else if (_len == _buf.Length)
        {
            if (_pos > 0)
            {
                Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos);
                _len -= _pos;
                _pos = 0;
            }
            else
            {
                Array.Resize(ref _buf, _buf.Length * 2);
            }
        }

        var n = await _stream.ReadAsync(_buf.AsMemory(_len), ct);
        if (n == 0)
        {
            return false;
        }

        _len += n;
        BytesRead += n;
        return true;
    }
}
