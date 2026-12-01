using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>One call of a relay session: an HTTP exchange (request paired with its response) or a flow summarised as a whole.</summary>
public sealed class FlowCall
{
    public int Id;
    public bool Http;
    public string Flow = string.Empty;
    public string Time = string.Empty;
    public string Method = string.Empty;
    public string Host = string.Empty;
    public string Url = string.Empty;
    public int Status;
    public long ReqBytes;
    public long ResBytes;
    public string ContentType = string.Empty;
    public int ReqLine = -1;
    public int ResLine = -1;
    public int OpenLine = -1;
    public string Info = string.Empty;

    /// <summary>"module:mode" when a backend module took part in the exchange, else empty.</summary>
    public string Backend = string.Empty;

    /// <summary>For flow rows: the meta and raw-chunk lines of the flow.</summary>
    public List<int> Lines = new();

    /// <summary>The exchange upgraded to a WebSocket served by a backend module; <see cref="WsLines"/> are its frame records.</summary>
    public bool Ws;
    public int WsFrames;
    public List<int> WsLines = new();
}

/// <summary>
/// Pairs the relay records of flows.jsonl into calls. It reads each line once (only the new lines when the file grows)
/// and keeps a small summary per call; the records themselves stay on disk.
/// </summary>
public sealed class FlowCallIndex
{
    private const int UrlCap = 300;

    private sealed class FlowState
    {
        public int OpenLine = -1;
        public string Host = string.Empty;
        public string Info = string.Empty;
        public readonly Dictionary<int, FlowCall> ByReqSeq = new();
        public readonly Dictionary<int, FlowCall> WsCalls = new();
        public FlowCall? FlowRow;
    }

    private readonly object _gate = new();
    private readonly List<FlowCall> _calls = new();
    private readonly Dictionary<string, FlowState> _flows = new();
    private int _processed;

    public object Gate => _gate;

    public List<FlowCall> Calls => _calls;

    /// <summary>Reads the lines appended since the last call.</summary>
    public void Update(CaptureLineIndex lines)
    {
        lock (_gate)
        {
            var total = lines.Count;
            if (total < _processed)
            {
                _calls.Clear();
                _flows.Clear();
                _processed = 0;
            }

            foreach (var (line, data) in lines.ReadLines(_processed, total))
            {
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    Apply(line, doc.RootElement);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                {
                }
            }

            _processed = total;
        }
    }

    private void Apply(int line, JsonElement r)
    {
        var flowId = Str(r, "flow");
        var kind = Str(r, "kind");
        if (!_flows.TryGetValue(flowId, out var state))
        {
            state = new FlowState();
            _flows[flowId] = state;
        }

        if (kind == "open")
        {
            var sni = Str(r, "sni");
            var host = Str(r, "host");
            state.OpenLine = line;
            state.Host = sni.Length > 0 ? sni : host.Length > 0 ? host : Str(r, "dest");
            state.Info = r.TryGetProperty("tls", out var tls) && tls.ValueKind == JsonValueKind.True ? "tls" : "plain";
        }
        else if (kind == "req")
        {
            var host = Str(r, "host");
            var url = Str(r, "url");
            var call = New(flowId, r, true);
            call.Method = Str(r, "method");
            call.Host = host.Length > 0 ? host : state.Host;
            call.Url = url.Length > UrlCap ? url[..UrlCap] : url;
            call.ReqBytes = Long(r, "bodyLen");
            call.ReqLine = line;
            call.OpenLine = state.OpenLine;
            call.ContentType = ContentType(r);
            call.Backend = BackendMarker(r, call.Backend);
            call.Ws = Flag(r, "ws");
            state.ByReqSeq[(int)Long(r, "seq")] = call;
        }
        else if (kind == "res")
        {
            var reqSeq = (int)Long(r, "reqSeq");
            if (!state.ByReqSeq.Remove(reqSeq, out var call))
            {
                call = New(flowId, r, true);
                call.Method = "?";
                call.Host = state.Host;
                call.OpenLine = state.OpenLine;
            }

            call.Status = (int)Long(r, "status");
            call.ResBytes = Long(r, "bodyLen");
            call.ResLine = line;
            call.Backend = BackendMarker(r, call.Backend);
            var ct = ContentType(r);
            if (ct.Length > 0)
            {
                call.ContentType = ct;
            }

            if (call.Ws)
            {
                state.WsCalls[reqSeq] = call;
            }
        }
        else if (kind == "ws")
        {
            if (state.WsCalls.TryGetValue((int)Long(r, "reqSeq"), out var call))
            {
                call.WsLines.Add(line);
                call.WsFrames++;
                if (Str(r, "dir") == "c2s")
                {
                    call.ReqBytes += Long(r, "size");
                }
                else
                {
                    call.ResBytes += Long(r, "size");
                }
            }
        }
        else if (kind == "meta" || kind == "raw")
        {
            var row = state.FlowRow;
            if (row == null)
            {
                row = New(flowId, r, false);
                row.Method = "FLOW";
                row.Host = state.Host;
                row.OpenLine = state.OpenLine;
                state.FlowRow = row;
            }

            row.Lines.Add(line);
            if (kind == "raw")
            {
                var size = Long(r, "size");
                if (Str(r, "dir") == "c2s")
                {
                    row.ReqBytes += size;
                }
                else
                {
                    row.ResBytes += size;
                }
            }

            row.Url = Summary(row, state);
        }
        else if (kind == "close")
        {
            _flows.Remove(flowId);
        }
    }

    private FlowCall New(string flowId, JsonElement r, bool http)
    {
        var call = new FlowCall { Id = _calls.Count, Http = http, Flow = flowId, Time = Str(r, "t") };
        _calls.Add(call);
        return call;
    }

    private static string Summary(FlowCall row, FlowState state)
    {
        var chunks = row.Lines.Count;
        return state.Info.Length > 0 ? state.Info + ", " + chunks + " records" : chunks + " records";
    }

    private static string BackendMarker(JsonElement r, string current)
    {
        if (r.TryGetProperty("backend", out var b) && b.ValueKind == JsonValueKind.Object)
        {
            var module = Str(b, "module");
            if (module.Length > 0)
            {
                return module + ":" + Str(b, "mode");
            }
        }

        return current;
    }

    private static string ContentType(JsonElement r)
    {
        if (r.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in headers.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Array && h.GetArrayLength() >= 2
                    && string.Equals(h[0].GetString(), "content-type", StringComparison.OrdinalIgnoreCase))
                {
                    var value = h[1].GetString() ?? string.Empty;
                    var semi = value.IndexOf(';');
                    return (semi >= 0 ? value[..semi] : value).Trim();
                }
            }
        }

        return string.Empty;
    }

    private static bool Flag(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Str(JsonElement r, string name)
    {
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
    }

    private static long Long(JsonElement r, string name)
    {
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }
}
