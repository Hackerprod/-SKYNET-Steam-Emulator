using System.IO.Compression;
using System.Text;
using SKYNET_server.Services.Networking;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>The request being handled and the module's decision about it. Exists only while the module lock is held.</summary>
internal sealed class BackendExchange
{
    public BackendExchange(BackendRequest request)
    {
        Request = request;
    }

    public BackendRequest Request { get; }

    /// <summary>Set while a WebSocket event is handled; the request is then the connection's upgrade request.</summary>
    public BackendWsExchange? Ws { get; init; }

    /// <summary>Null means the request is forwarded unchanged (no decision, or a fallthrough after a response).</summary>
    public BackendResponse? Response { get; set; }

    /// <summary>A response or a fallthrough after <c>beWsAccept</c> replaces the acceptance.</summary>
    public void RevokeAcceptance()
    {
        if (Ws != null)
        {
            Ws.Accepted = false;
        }
    }
}

/// <summary>Holds the exchange of the module's current invocation; host functions fail when no handler is running.</summary>
internal sealed class BackendExchangeSlot
{
    public BackendExchange? Current { get; set; }

    /// <summary>First host-function failure of the current invocation. Host functions never throw into the script: they record it here and return null.</summary>
    public Exception? Failure { get; set; }

    public BackendExchange Require() => Current ?? throw new InvalidOperationException("no backend request is being handled");
}

/// <summary>Host functions to read the request (<c>beReq</c>, <c>beReqBody</c>, <c>beReqText</c>) and to decide (<c>beRespond</c>, <c>beFallthrough</c>); the last decision wins, also against <c>beWsAccept</c>.</summary>
internal sealed class BackendExchangeApi : IBackendHostApi
{
    /// <summary>Largest decoded request body <c>beReqText</c> produces; a compressed body that expands further is invalid input.</summary>
    public const int MaxDecodedBytes = 64 * 1024 * 1024;

    private readonly BackendExchangeSlot _slot;

    public BackendExchangeApi(BackendExchangeSlot slot)
    {
        _slot = slot;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beReq", _ => Request());
        yield return ("beReqBody", _ => BackendArgs.Bytes((byte[])_slot.Require().Request.Body.Clone()));
        yield return ("beReqText", _ =>
        {
            var request = _slot.Require().Request;
            return BackendArgs.Input(() => TsValue.FromString(Text(request)));
        });
        yield return ("beRespond", Respond);
        yield return ("beFallthrough", _ =>
        {
            var exchange = _slot.Require();
            exchange.Response = null;
            exchange.RevokeAcceptance();
            return TsValue.Void;
        });
    }

    private TsValue Request()
    {
        var r = _slot.Require().Request;
        var headers = new TsArray();
        foreach (var header in r.Headers)
        {
            var pair = new TsArray();
            pair.Add(TsValue.FromString(header[0]));
            pair.Add(TsValue.FromString(header[1]));
            headers.Add(new TsArrayValue(pair));
        }

        var value = new TsObject("BackendRequestInfo");
        value.SetField("method", TsValue.FromString(r.Method));
        value.SetField("host", TsValue.FromString(r.Host));
        value.SetField("path", TsValue.FromString(r.Path));
        value.SetField("query", TsValue.FromString(r.Query));
        value.SetField("headers", new TsArrayValue(headers));
        value.SetField("session", TsValue.FromString(r.Session));
        value.SetField("clientIp", TsValue.FromString(r.ClientIp));
        value.SetField("pid", TsValue.FromInt32(r.Pid));
        value.SetField("tls", TsValue.FromBool(r.Tls));
        return new TsObjectValue(value);
    }

    private TsValue Respond(TsValue[] args)
    {
        var exchange = _slot.Require();
        var status = BackendArgs.Int(args, 0, "beRespond.status");
        if (status is < 100 or > 599)
        {
            throw new InvalidOperationException("beRespond.status: " + status + " is not an HTTP status");
        }

        var headers = new List<string[]>();
        if (args.Length > 1 && args[1] is TsArrayValue list)
        {
            for (var i = 0; i < list.Value.Count; i++)
            {
                if (list.Value.Get(i) is not TsArrayValue pair || pair.Value.Count < 2 || pair.Value.Get(0) is not TsStringValue name || pair.Value.Get(1) is not TsStringValue value)
                {
                    throw new InvalidOperationException("beRespond.headers: expected [name, value] string pairs");
                }

                headers.Add([name.Value, value.Value]);
            }
        }
        else if (!BackendArgs.Absent(args, 1))
        {
            throw new InvalidOperationException("beRespond.headers: expected an array of [name, value] pairs");
        }

        var body = BackendArgs.Absent(args, 2) ? [] : (byte[])BackendArgs.Bytes(args, 2, "beRespond.body").Clone();
        exchange.Response = new BackendResponse(status, headers, body);
        exchange.RevokeAcceptance();
        return TsValue.Void;
    }

    /// <summary>The body decoded per <c>Content-Encoding</c> (gzip, deflate, br) as UTF-8 text; an unsupported or corrupt encoding, or a result over <see cref="MaxDecodedBytes"/>, is invalid input.</summary>
    private static string Text(BackendRequest request)
    {
        var encoding = (NetRelayHttp.GetHeader(request.Headers, "Content-Encoding") ?? string.Empty).Trim().ToLowerInvariant();
        if (encoding.Length == 0 || encoding == "identity" || request.Body.Length == 0)
        {
            return Encoding.UTF8.GetString(request.Body);
        }

        using var input = new MemoryStream(request.Body, false);
        using Stream decoder = encoding switch
        {
            "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
            "deflate" => new ZLibStream(input, CompressionMode.Decompress),
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            _ => throw new InvalidDataException("unsupported Content-Encoding '" + encoding + "'"),
        };
        using var output = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = decoder.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (output.Length + read > MaxDecodedBytes)
            {
                throw new InvalidDataException("decoded request body is larger than " + MaxDecodedBytes + " bytes");
            }

            output.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }
}
