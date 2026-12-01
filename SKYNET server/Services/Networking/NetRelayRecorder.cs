using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SKYNET_server.Services.Networking;

/// <summary>State of one relayed connection while it is recorded.</summary>
public sealed class NetRelayFlow
{
    private int _seq;

    internal NetRelayFlow(string id, string session)
    {
        Id = id;
        Session = session;
    }

    public string Id { get; }

    public string Session { get; }

    /// <summary>Set after an upgrade or CONNECT: both directions are recorded as raw chunks from then on.</summary>
    public volatile bool Raw;

    /// <summary>Set when a claimed connection was handed to the transparent pumps: every request and response recorded from then on carries it as the <c>backend</c> marker (mode <c>demoted</c>).</summary>
    internal Dictionary<string, object?>? DemotedMarker { get; set; }

    /// <summary>Requests seen and not yet answered (method, record seq), matched to responses in order.</summary>
    internal ConcurrentQueue<(string Method, int Seq)> Pending { get; } = new();

    internal int NextSeq() => Interlocked.Increment(ref _seq);
}

/// <summary>One WebSocket frame or message of a module-served connection, as <see cref="NetRelayRecorder.WriteWs"/> records it.</summary>
/// <param name="Frames">The wire frames of a message that arrived fragmented; null otherwise.</param>
internal sealed record NetRelayWsRecord(
    string Dir, int Opcode, byte[] Payload, string Src, int Conn, string Module, byte[]? Mask, int? Code, string? Reason, IReadOnlyList<WebSocketFrameInfo>? Frames);

/// <summary>
/// Writes the relay's records (<c>flows.jsonl</c>, <c>bodies\</c>) into the capture store. Writes go straight to disk: nothing is queued or dropped.
/// Every body is kept in full: the record carries a display copy up to <see cref="BodyCap"/> bytes and, when the body is larger or binary,
/// the sidecar file holds the complete de-chunked body (still content-encoded).
/// </summary>
public sealed class NetRelayRecorder
{
    /// <summary>Size of the display copy of a body inside a record.</summary>
    public const int BodyCap = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly CaptureStore _store;
    private long _flowCounter;

    public NetRelayRecorder(CaptureStore store)
    {
        _store = store;
    }

    public NetRelayFlow BeginFlow(string? session)
    {
        var folder = session != null && CaptureStore.IsValidSession(session) ? session : "relay-" + DateTime.UtcNow.ToString("yyyyMMdd");
        var id = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Interlocked.Increment(ref _flowCounter);
        return new NetRelayFlow(id, folder);
    }

    public void Write(NetRelayFlow flow, string kind, Dictionary<string, object?> fields, int? seq = null)
    {
        var record = new Dictionary<string, object?>
        {
            ["t"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["flow"] = flow.Id,
            ["seq"] = seq ?? flow.NextSeq(),
            ["kind"] = kind,
        };
        foreach (var pair in fields)
        {
            record[pair.Key] = pair.Value;
        }

        _store.Append(flow.Session, "flows", JsonSerializer.SerializeToUtf8Bytes(record, Json));
    }

    public void Meta(NetRelayFlow flow, string note, string? detail = null, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?> { ["note"] = note, ["detail"] = detail };
        if (extra != null)
        {
            foreach (var pair in extra)
            {
                fields[pair.Key] = pair.Value;
            }
        }

        Write(flow, "meta", fields);
    }

    /// <summary>A chunk of a non-HTTP flow (or of a flow after an upgrade): recorded in full.</summary>
    public void WriteRaw(NetRelayFlow flow, string dir, ReadOnlySpan<byte> data)
    {
        Write(flow, "raw", new Dictionary<string, object?> { ["dir"] = dir, ["size"] = data.Length, ["b64"] = Convert.ToBase64String(data) });
    }

    /// <summary>
    /// A WebSocket frame (control frames) or message (data frames, fragments joined). Text shows as text, anything else as base64, both cut at <see cref="BodyCap"/> bytes with the full payload in a sidecar;
    /// <c>mask</c> is the client key of a single frame and <c>frames</c> lists the wire layout of a fragmented message, so the original bytes can be rebuilt.
    /// </summary>
    internal void WriteWs(NetRelayFlow flow, int reqSeq, NetRelayWsRecord frame)
    {
        var seq = flow.NextSeq();
        var payload = frame.Payload;
        var cut = payload.Length > BodyCap;
        var shown = payload.AsSpan(0, Math.Min(payload.Length, BodyCap));
        var fields = new Dictionary<string, object?>
        {
            ["reqSeq"] = reqSeq,
            ["dir"] = frame.Dir,
            ["op"] = WebSocketOpcode.Name(frame.Opcode),
            ["size"] = payload.Length,
            ["src"] = frame.Src,
            ["backend"] = new Dictionary<string, object?> { ["module"] = frame.Module, ["conn"] = frame.Conn },
        };
        if (frame.Frames is { Count: > 1 })
        {
            fields["fragments"] = frame.Frames.Count;
            fields["frames"] = frame.Frames.Select(f => new Dictionary<string, object?>
            {
                ["fin"] = f.Fin,
                ["op"] = f.Opcode,
                ["len"] = f.Length,
                ["mask"] = Convert.ToHexString(f.Mask).ToLowerInvariant(),
            }).ToList();
        }
        else if (frame.Mask != null)
        {
            fields["mask"] = Convert.ToHexString(frame.Mask).ToLowerInvariant();
        }

        if (frame.Code != null)
        {
            fields["code"] = frame.Code;
        }

        if (frame.Reason != null)
        {
            fields["reason"] = frame.Reason;
        }

        if (payload.Length > 0)
        {
            var text = frame.Opcode == WebSocketOpcode.Text ? Utf8Prefix(shown, cut) : null;
            if (text != null)
            {
                fields["text"] = text;
            }
            else
            {
                fields["b64"] = Convert.ToBase64String(shown);
            }

            fields["truncated"] = cut;
            if (cut)
            {
                var name = flow.Id + "-" + seq + "-ws.bin";
                _store.WriteBody(flow.Session, name, payload);
                fields["bodyFile"] = "bodies/" + name;
            }
        }

        Write(flow, "ws", fields, seq);
    }

    public void WriteRequest(NetRelayFlow flow, int seq, string method, string target, string version, List<string[]> headers, byte[] body, long bodyLen, bool chunked, Dictionary<string, object?>? extra = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["method"] = method,
            ["url"] = target,
            ["version"] = version,
            ["host"] = NetRelayHttp.GetHeader(headers, "Host"),
            ["headers"] = headers,
        };
        AddBody(fields, flow, seq, "req", headers, body, bodyLen, chunked);
        Merge(fields, extra);
        Write(flow, "req", fields, seq);
    }

    public void WriteResponse(NetRelayFlow flow, int reqSeq, int status, string reason, string version, List<string[]> headers, byte[] body, long bodyLen, bool chunked, Dictionary<string, object?>? extra = null)
    {
        var seq = flow.NextSeq();
        var fields = new Dictionary<string, object?>
        {
            ["reqSeq"] = reqSeq,
            ["status"] = status,
            ["reason"] = reason,
            ["version"] = version,
            ["headers"] = headers,
        };
        AddBody(fields, flow, seq, "res", headers, body, bodyLen, chunked);
        Merge(fields, extra);
        Write(flow, "res", fields, seq);
    }

    private static void Merge(Dictionary<string, object?> fields, Dictionary<string, object?>? extra)
    {
        if (extra == null)
        {
            return;
        }

        foreach (var pair in extra)
        {
            fields[pair.Key] = pair.Value;
        }
    }

    private void AddBody(Dictionary<string, object?> fields, NetRelayFlow flow, int seq, string dir, List<string[]> headers, byte[] body, long bodyLen, bool chunked)
    {
        fields["bodyLen"] = bodyLen;
        if (bodyLen == 0)
        {
            return;
        }

        var encoding = (NetRelayHttp.GetHeader(headers, "Content-Encoding") ?? string.Empty).Trim().ToLowerInvariant();
        var shown = body;
        string bodyEnc;
        if (encoding.Length == 0 || encoding == "identity")
        {
            bodyEnc = chunked ? "chunked" : "identity";
        }
        else
        {
            var decoded = TryDecode(encoding, body);
            if (decoded != null)
            {
                shown = decoded;
                bodyEnc = (chunked ? "chunked+" : string.Empty) + (encoding == "x-gzip" ? "gzip" : encoding);
            }
            else
            {
                bodyEnc = "undecodable";
            }
        }

        var cut = shown.Length > BodyCap;
        var slice = shown.AsSpan(0, Math.Min(shown.Length, BodyCap));
        var text = TryText(slice, cut);
        if (text != null)
        {
            fields["body"] = text;
        }
        else
        {
            fields["bodyB64"] = Convert.ToBase64String(slice);
        }

        fields["bodyEnc"] = bodyEnc;
        fields["truncated"] = cut;
        if (cut || text == null || bodyEnc == "undecodable")
        {
            var name = flow.Id + "-" + seq + "-" + dir + ".bin";
            _store.WriteBody(flow.Session, name, body);
            fields["bodyFile"] = "bodies/" + name;
        }
    }

    /// <summary>Decodes up to <see cref="BodyCap"/>+1 bytes for display; null when the encoding is unknown or the data is not valid.</summary>
    private static byte[]? TryDecode(string encoding, byte[] body)
    {
        try
        {
            using var input = new MemoryStream(body, false);
            using Stream decoder = encoding switch
            {
                "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
                "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                _ => throw new NotSupportedException(),
            };
            var buffer = new byte[BodyCap + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var n = decoder.Read(buffer, total, buffer.Length - total);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }

            return buffer.AsSpan(0, total).ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? TryText(ReadOnlySpan<byte> data, bool cut)
    {
        foreach (var b in data)
        {
            if (b < 0x20 && b != (byte)'\t' && b != (byte)'\r' && b != (byte)'\n')
            {
                return null;
            }
        }

        return Utf8Prefix(data, cut);
    }

    /// <summary>The text of valid UTF-8; a display copy cut in the middle of a character is still text: up to three trailing bytes are dropped.</summary>
    private static string? Utf8Prefix(ReadOnlySpan<byte> data, bool cut)
    {
        for (var drop = 0; drop <= (cut ? 3 : 0) && drop <= data.Length; drop++)
        {
            try
            {
                return StrictUtf8.GetString(data[..^drop]);
            }
            catch (DecoderFallbackException)
            {
            }
        }

        return null;
    }
}
