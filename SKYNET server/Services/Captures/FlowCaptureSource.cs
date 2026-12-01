using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Captures;

/// <summary>Relay sessions (flows.jsonl): one row per HTTP exchange (a WebSocket served by a module is one, with its frames in the detail) and one per non-HTTP flow.</summary>
public sealed class FlowCaptureSource : ICaptureSource
{
    private const int ChunksPerView = 40;
    private const int FlowTextCap = 128 * 1024;

    private readonly CaptureIndexes _indexes;
    private readonly ConcurrentDictionary<string, FlowCallIndex> _calls = new(StringComparer.OrdinalIgnoreCase);

    public FlowCaptureSource(CaptureIndexes indexes)
    {
        _indexes = indexes;
    }

    public string Name => "flows";

    public string File => "flows.jsonl";

    public string[] Columns { get; } = ["Time", "Method", "Host / Path", "Status", "Req", "Res", "Type"];

    public void Forget(string session)
    {
        _calls.TryRemove(System.IO.Path.Combine(_indexes.SessionDirectory(session), File), out _);
    }

    private FlowCallIndex Calls(string session)
    {
        var lines = _indexes.Get(session, File);
        var calls = _calls.GetOrAdd(lines.Path, _ => new FlowCallIndex());
        calls.Update(lines);
        return calls;
    }

    /// <summary>
    /// The exchange of a session that a backend module handled: same module, method, host and path, closest in time to <paramref name="whenUtc"/>
    /// (within a minute). Returns the call id used by the capture view, or null.
    /// </summary>
    public int? FindBackendCall(string session, string module, string method, string host, string path, DateTime whenUtc)
    {
        var index = Calls(session);
        lock (index.Gate)
        {
            FlowCall? best = null;
            var bestGap = TimeSpan.FromMinutes(1);
            foreach (var call in index.Calls)
            {
                if (!call.Http || !call.Backend.StartsWith(module + ":", StringComparison.Ordinal) || call.Method != method
                    || !string.Equals(call.Host, host, StringComparison.OrdinalIgnoreCase) || !call.Url.StartsWith(path, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!DateTime.TryParse(call.Time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
                {
                    continue;
                }

                var gap = (at - whenUtc).Duration();
                if (gap <= bestGap)
                {
                    best = call;
                    bestGap = gap;
                }
            }

            return best?.Id;
        }
    }

    public CapturePage GetPage(string session, CaptureFilter filter, int skip, int take, CaptureViewOptions view)
    {
        var index = Calls(session);
        lock (index.Gate)
        {
            var all = index.Calls;
            IEnumerable<FlowCall> source = all;
            var matched = all.Count;
            if (!filter.IsEmpty)
            {
                var hits = all.Where(c => Matches(c, filter)).ToList();
                matched = hits.Count;
                source = hits;
            }

            var rows = source.Skip(skip).Take(take).Select(Row).ToList();
            return new CapturePage(all.Count, matched, rows);
        }
    }

    private static bool Matches(FlowCall c, CaptureFilter f)
    {
        if (!CaptureFilter.Contains(c.Host, f.Host))
        {
            return false;
        }

        if (f.Status.Length > 0 && (!c.Http || !f.StatusMatches(c.Status)))
        {
            return false;
        }

        return f.Text.Length == 0
            || CaptureFilter.Contains(c.Method, f.Text)
            || CaptureFilter.Contains(c.Host, f.Text)
            || CaptureFilter.Contains(c.Url, f.Text)
            || CaptureFilter.Contains(c.ContentType, f.Text)
            || CaptureFilter.Contains(c.Backend, f.Text)
            || (c.Ws && CaptureFilter.Contains("websocket", f.Text))
            || (c.Http && c.Status.ToString() == f.Text);
    }

    private static CaptureRow Row(FlowCall c)
    {
        var time = c.Time.Contains('T') ? c.Time[(c.Time.IndexOf('T') + 1)..].TrimEnd('Z') : c.Time;
        var tone = !c.Http ? "flow" : c.Backend.EndsWith(":emulated", StringComparison.Ordinal) ? "emu" : c.Status >= 500 ? "err" : c.Status >= 400 ? "warn" : c.Status == 0 ? "meta" : "ok";
        var status = c.Http ? (c.Status == 0 ? "-" : c.Status.ToString()) : string.Empty;
        return new CaptureRow(c.Id, [time, c.Method, c.Http ? c.Host + c.Url : c.Host + "  " + c.Url, status, c.ReqBytes.ToString(), c.ResBytes.ToString(), Type(c)], tone);
    }

    private static string Type(FlowCall c)
    {
        var type = c.Ws ? "websocket, " + c.WsFrames + (c.WsFrames == 1 ? " frame" : " frames") : c.ContentType;
        return c.Backend.Length > 0 ? type + "  [" + c.Backend + "]" : type;
    }

    public CaptureDetail? GetDetail(string session, int id, CaptureViewOptions view)
    {
        FlowCall? call;
        var index = Calls(session);
        lock (index.Gate)
        {
            call = id >= 0 && id < index.Calls.Count ? index.Calls[id] : null;
        }

        if (call == null)
        {
            return null;
        }

        var lines = _indexes.Get(session, File);
        var detail = new CaptureDetail();
        AddOpenFields(detail, lines, call);
        return call.Http ? HttpDetail(detail, session, lines, call, view) : FlowDetail(detail, lines, call, view);
    }

    private static void AddOpenFields(CaptureDetail detail, CaptureLineIndex lines, FlowCall call)
    {
        detail.Field("Flow", call.Flow);
        var data = call.OpenLine >= 0 ? lines.ReadLine(call.OpenLine) : null;
        if (data == null)
        {
            return;
        }

        using var doc = JsonDocument.Parse(data);
        var r = doc.RootElement;
        detail.Field("Client", Text(r, "client")).Field("Process", Text(r, "pid")).Field("Destination", Text(r, "dest"))
            .Field("SNI", Text(r, "sni")).Field("TLS", Text(r, "tls")).Field("Upstream TLS", Text(r, "upstreamTls")).Field("ALPN", Text(r, "alpn"));
    }

    private CaptureDetail HttpDetail(CaptureDetail detail, string session, CaptureLineIndex lines, FlowCall call, CaptureViewOptions view)
    {
        using var reqDoc = ParseLine(lines, call.ReqLine);
        using var resDoc = ParseLine(lines, call.ResLine);
        var req = reqDoc?.RootElement;
        var res = resDoc?.RootElement;
        detail.Title = call.Method + " " + call.Host + call.Url;
        if (req is { } rq)
        {
            detail.Field("Request time", Text(rq, "t")).Field("Method", Text(rq, "method")).Field("URL", Text(rq, "url")).Field("Host", Text(rq, "host"))
                .Field("Version", Text(rq, "version"));
        }

        var backend = call.Backend.Split(':');
        detail.Field("Backend module", backend[0]).Field("Backend mode", backend.Length > 1 ? backend[1] : null);

        if (res is { } rs)
        {
            detail.Field("Status", (Text(rs, "status") + " " + Text(rs, "reason")).Trim()).Field("Response time", Text(rs, "t"))
                .Field("Duration", Duration(req, rs));
        }
        else
        {
            detail.Field("Status", "no response recorded");
        }

        if (req is { } rq2)
        {
            AddPart(detail, session, call, rq2, "req", "Request");
        }

        if (res is { } rs2)
        {
            AddPart(detail, session, call, rs2, "res", "Response");
        }

        if (call.Ws)
        {
            detail.Sections.Add(FlowWebSocketView.Build(lines, call, view.Skip, session));
        }

        return detail;
    }

    private void AddPart(CaptureDetail detail, string session, FlowCall call, JsonElement r, string part, string title)
    {
        detail.Sections.Add(new CaptureSection(title + " headers", "text", HeaderText(r)));
        var bodyLen = Num(r, "bodyLen");
        if (bodyLen == 0)
        {
            detail.Sections.Add(new CaptureSection(title + " body", "text", string.Empty, "no body"));
            return;
        }

        var contentType = HeaderValue(r, "content-type");
        var enc = Text(r, "bodyEnc");
        var url = $"/api/captures/{session}/calls/flows/{call.Id}/body?part={part}";
        var data = ReadBody(session, r, out var more);
        var section = PayloadView.Describe(title + " body", data, contentType, more ? 0 : Truncated(r) ? bodyLen : data.Length, url + "&decode=1&inline=1");
        var note = section.Note;
        if (more)
        {
            note = $"showing the first {data.Length:N0} bytes of the decoded body";
        }

        if (enc.Length > 0 && enc != "identity")
        {
            note = (note == null ? string.Empty : note + "; ") + "stored " + enc + ", " + bodyLen.ToString("N0") + " bytes on the wire";
        }

        detail.Sections.Add(section with { Note = note, Download = url + "&decode=" + (HttpContentDecoder.EncodingOf(enc).Length > 0 ? "1" : "0") });
    }

    private static bool Truncated(JsonElement r) => r.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;

    /// <summary>The bytes to display: the record's own copy when complete, else the sidecar file (decoded) up to the display cap.</summary>
    private byte[] ReadBody(string session, JsonElement r, out bool more)
    {
        more = false;
        var truncated = Truncated(r);
        if (!truncated)
        {
            var inline = InlineBody(r);
            if (inline != null)
            {
                return inline;
            }
        }

        var path = BodyPath(session, r);
        if (path != null)
        {
            using var fs = OpenShared(path);
            return HttpContentDecoder.ReadPrefix(fs, HttpContentDecoder.EncodingOf(Text(r, "bodyEnc")), PayloadView.TextCap, out more);
        }

        return InlineBody(r) ?? [];
    }

    private static byte[]? InlineBody(JsonElement r)
    {
        if (r.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String)
        {
            return Encoding.UTF8.GetBytes(body.GetString() ?? string.Empty);
        }

        if (r.TryGetProperty("bodyB64", out var b64) && b64.ValueKind == JsonValueKind.String)
        {
            try
            {
                return Convert.FromBase64String(b64.GetString() ?? string.Empty);
            }
            catch (FormatException)
            {
            }
        }

        return null;
    }

    private string? BodyPath(string session, JsonElement r)
    {
        var name = Path.GetFileName(Text(r, "bodyFile"));
        if (name.Length == 0 || !CaptureStore.IsFileName(name, 128))
        {
            return null;
        }

        var path = Path.Combine(_indexes.SessionDirectory(session), "bodies", name);
        return System.IO.File.Exists(path) ? path : null;
    }

    private CaptureDetail FlowDetail(CaptureDetail detail, CaptureLineIndex lines, FlowCall call, CaptureViewOptions view)
    {
        detail.Title = "Flow " + call.Host;
        detail.Field("Sent", call.ReqBytes.ToString("N0") + " bytes").Field("Received", call.ResBytes.ToString("N0") + " bytes")
            .Field("Records", call.Lines.Count.ToString());
        var sb = new StringBuilder();
        var from = Math.Max(0, view.Skip);
        var to = Math.Min(call.Lines.Count, from + ChunksPerView);
        for (var i = from; i < to && sb.Length < FlowTextCap; i++)
        {
            var data = lines.ReadLine(call.Lines[i]);
            if (data == null)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(data);
            var r = doc.RootElement;
            if (Text(r, "kind") == "meta")
            {
                sb.Append("# ").Append(Text(r, "t")).Append("  ").Append(Text(r, "note")).Append(' ').Append(Text(r, "detail")).Append('\n');
                continue;
            }

            var payload = r.TryGetProperty("b64", out var b64) && b64.ValueKind == JsonValueKind.String ? Convert.FromBase64String(b64.GetString() ?? string.Empty) : [];
            sb.Append("# ").Append(Text(r, "t")).Append("  ").Append(Text(r, "dir") == "c2s" ? "client to server" : "server to client").Append(", ").Append(payload.Length).Append(" bytes\n");
            var shown = payload.AsSpan(0, Math.Min(payload.Length, 2048));
            sb.Append(HexDump.Format(shown));
            if (shown.Length < payload.Length)
            {
                sb.Append("... ").Append(payload.Length - shown.Length).Append(" more bytes in the record\n");
            }

            sb.Append('\n');
        }

        var note = to < call.Lines.Count ? $"records {from + 1}-{to} of {call.Lines.Count}; more with ?skip={to}" : null;
        detail.Sections.Add(new CaptureSection("Records", "hex", sb.ToString(), note));
        return detail;
    }

    public CaptureBody? GetBody(string session, int id, string part, bool decode, bool inline)
    {
        FlowCall? call;
        var index = Calls(session);
        lock (index.Gate)
        {
            call = id >= 0 && id < index.Calls.Count ? index.Calls[id] : null;
        }

        var line = call == null ? -1 : part == "res" ? call.ResLine : call.ReqLine;
        if (call == null || line < 0)
        {
            return null;
        }

        using var doc = ParseLine(_indexes.Get(session, File), line);
        if (doc == null)
        {
            return null;
        }

        var r = doc.RootElement;
        var enc = HttpContentDecoder.EncodingOf(Text(r, "bodyEnc"));
        var path = BodyPath(session, r);
        var name = call.Flow + "-" + call.Id + "-" + part + ".bin";
        Func<Stream> open;
        if (path != null)
        {
            var wrap = decode ? enc : string.Empty;
            open = () => HttpContentDecoder.Wrap(OpenShared(path), wrap);
        }
        else
        {
            var bytes = InlineBody(r);
            if (bytes == null)
            {
                return null;
            }

            open = () => new MemoryStream(bytes, false);
        }

        if (!inline)
        {
            return new CaptureBody(open(), "application/octet-stream", name);
        }

        using var probe = open();
        var head = new byte[16];
        var read = 0;
        try
        {
            read = probe.ReadAtLeast(head, head.Length, false);
        }
        catch (InvalidDataException)
        {
        }

        var type = PayloadView.ImageType(head.AsSpan(0, read));
        return type == null ? null : new CaptureBody(open(), type, name);
    }

    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static JsonDocument? ParseLine(CaptureLineIndex lines, int line)
    {
        var data = line >= 0 ? lines.ReadLine(line) : null;
        return data == null ? null : JsonDocument.Parse(data);
    }

    private static string HeaderText(JsonElement r)
    {
        var sb = new StringBuilder();
        if (r.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in headers.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Array && h.GetArrayLength() >= 2)
                {
                    sb.Append(h[0].GetString()).Append(": ").Append(h[1].GetString()).Append('\n');
                }
            }
        }

        return sb.ToString();
    }

    private static string HeaderValue(JsonElement r, string name)
    {
        if (r.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in headers.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Array && h.GetArrayLength() >= 2 && string.Equals(h[0].GetString(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return h[1].GetString() ?? string.Empty;
                }
            }
        }

        return string.Empty;
    }

    private static string? Duration(JsonElement? req, JsonElement res)
    {
        if (req is { } rq
            && DateTime.TryParse(Text(rq, "t"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var a)
            && DateTime.TryParse(Text(res, "t"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var b))
        {
            return (b - a).TotalMilliseconds.ToString("0") + " ms";
        }

        return null;
    }

    private static string Text(JsonElement r, string name)
    {
        return r.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ValueKind == JsonValueKind.Null ? string.Empty : v.ToString() : string.Empty;
    }

    private static long Num(JsonElement r, string name)
    {
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }
}
