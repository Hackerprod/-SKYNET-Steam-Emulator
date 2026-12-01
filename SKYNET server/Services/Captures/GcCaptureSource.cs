using System.Buffers.Binary;
using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>Game-coordinator messages recorded by the hook (gc.jsonl): one row per message.</summary>
public sealed class GcCaptureSource : JsonlCaptureSource
{
    private readonly GcCaptureDecoder _decoder;

    public GcCaptureSource(CaptureIndexes indexes, GcCaptureDecoder decoder) : base(indexes)
    {
        _decoder = decoder;
    }

    public override string Name => "gc";

    public override string File => "gc.jsonl";

    public override string[] Columns { get; } = ["#", "Time", "Dir", "Msg", "Name", "Size"];

    protected override CaptureRow BuildRow(int id, JsonElement record, CaptureViewOptions view)
    {
        var dir = Str(record, "dir");
        var type = (uint)Num(record, "type");
        var name = dir == "meta" ? Str(record, "note") : _decoder.NameOf(view.AppId, type) ?? string.Empty;
        var cells = new[] { id.ToString(), Elapsed(record), dir, dir == "meta" ? string.Empty : type.ToString(), name, Num(record, "size").ToString() };
        return new CaptureRow(id, cells, dir);
    }

    protected override bool Matches(JsonElement record, CaptureFilter filter, CaptureViewOptions view)
    {
        var dir = Str(record, "dir");
        if (filter.Dir.Length > 0 && !string.Equals(dir, filter.Dir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var type = (uint)Num(record, "type");
        var text = filter.Text;
        return text.Length == 0
            || type.ToString() == text
            || CaptureFilter.Contains(_decoder.NameOf(view.AppId, type), text)
            || CaptureFilter.Contains(Str(record, "note"), text);
    }

    protected override CaptureDetail BuildDetail(int id, JsonElement record, CaptureViewOptions view)
    {
        var dir = Str(record, "dir");
        var type = (uint)Num(record, "type");
        var name = _decoder.NameOf(view.AppId, type);
        var detail = new CaptureDetail { Title = dir == "meta" ? Str(record, "note") : (name ?? "Message " + type) };
        detail.Field("Line", id.ToString()).Field("Time", Elapsed(record)).Field("Direction", dir)
            .Field("Message type", dir == "meta" ? null : type.ToString()).Field("Name", name)
            .Field("Protobuf", record.TryGetProperty("proto", out var p) && p.ValueKind == JsonValueKind.True ? "yes" : "no")
            .Field("Size", Num(record, "size").ToString()).Field("Note", Str(record, "note"));

        var payload = Payload(record);
        if (payload == null)
        {
            return detail;
        }

        var proto = record.TryGetProperty("proto", out var pf) && pf.ValueKind == JsonValueKind.True;
        var bodyStart = 0;
        if (proto && payload.Length >= 8)
        {
            var headerLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(4));
            if (headerLength >= 0 && headerLength <= payload.Length - 8)
            {
                bodyStart = 8 + headerLength;
                if (headerLength > 0)
                {
                    var header = ProtoWireDump.TryFormat(payload.AsSpan(8, headerLength));
                    detail.Sections.Add(header != null
                        ? new CaptureSection("Message header", "tree", header)
                        : PayloadView.Describe("Message header", payload.AsSpan(8, headerLength), null, 0, null));
                }
            }
        }
        else if (payload.Length >= 22)
        {
            bodyStart = 22;
        }

        var body = payload.AsSpan(Math.Min(bodyStart, payload.Length)).ToArray();
        if (proto)
        {
            if (_decoder.TryDecode(view.AppId, type, body, out var typeName, out var json, out var reason))
            {
                detail.Sections.Add(new CaptureSection("Decoded " + typeName, "json", json));
            }
            else if (view.AppId != 0)
            {
                detail.Field("Decode", reason);
            }

            var dump = ProtoWireDump.TryFormat(body);
            detail.Sections.Add(dump != null
                ? new CaptureSection("Body wire format", "tree", dump, body.Length == 0 ? "empty body" : null)
                : PayloadView.Describe("Body (not a valid protobuf)", body, null, 0, null));
        }
        else
        {
            detail.Sections.Add(PayloadView.Describe("Body", body, null, 0, null));
        }

        detail.Sections.Add(new CaptureSection("Raw message", "hex", HexDump.Format(payload.AsSpan(0, Math.Min(payload.Length, PayloadView.HexCap))),
            payload.Length > PayloadView.HexCap ? $"showing the first {PayloadView.HexCap:N0} of {payload.Length:N0} bytes" : null));
        return detail;
    }
}
