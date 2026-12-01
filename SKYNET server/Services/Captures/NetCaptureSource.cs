using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>Socket and TLS records written by the hook (net.jsonl): one row per record.</summary>
public sealed class NetCaptureSource : JsonlCaptureSource
{
    public NetCaptureSource(CaptureIndexes indexes) : base(indexes)
    {
    }

    public override string Name => "net";

    public override string File => "net.jsonl";

    public override string[] Columns { get; } = ["#", "Time", "Dir", "Layer", "Call", "Peer", "Thread", "Size"];

    protected override CaptureRow BuildRow(int id, JsonElement record, CaptureViewOptions view)
    {
        var dir = Str(record, "dir");
        var layer = Str(record, "layer");
        var call = layer.Length > 0 ? Str(record, "api") : Str(record, "note");
        var cells = new[] { id.ToString(), Elapsed(record), dir, layer, call, PeerOf(record), Str(record, "pid") + ":" + Str(record, "tid"), Num(record, "size").ToString() };
        return new CaptureRow(id, cells, dir);
    }

    protected override bool Matches(JsonElement record, CaptureFilter filter, CaptureViewOptions view)
    {
        var dir = Str(record, "dir");
        if (filter.Dir.Length > 0 && !string.Equals(dir, filter.Dir, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var peer = PeerOf(record);
        if (!CaptureFilter.Contains(peer, filter.Host))
        {
            return false;
        }

        return filter.Text.Length == 0
            || CaptureFilter.Contains(peer, filter.Text)
            || CaptureFilter.Contains(Str(record, "api"), filter.Text)
            || CaptureFilter.Contains(Str(record, "layer"), filter.Text)
            || CaptureFilter.Contains(Str(record, "note"), filter.Text)
            || CaptureFilter.Contains(Str(record, "detail"), filter.Text);
    }

    protected override CaptureDetail BuildDetail(int id, JsonElement record, CaptureViewOptions view)
    {
        var layer = Str(record, "layer");
        var detail = new CaptureDetail { Title = (layer.Length > 0 ? layer + " " + Str(record, "api") : Str(record, "note")).Trim() };
        detail.Field("Line", id.ToString()).Field("Time", Elapsed(record)).Field("Direction", Str(record, "dir"))
            .Field("Layer", layer).Field("Call", Str(record, "api")).Field("Peer", Str(record, "peer"))
            .Field("Socket", Str(record, "sock")).Field("TLS context", Str(record, "ctx"))
            .Field("Process", Str(record, "pid")).Field("Thread", Str(record, "tid"))
            .Field("Size", Num(record, "size").ToString()).Field("Note", Str(record, "note")).Field("Detail", Str(record, "detail"));
        var payload = Payload(record);
        if (payload != null)
        {
            detail.Sections.Add(PayloadView.Describe(layer == "tls" ? "Plaintext" : "Payload", payload, null, 0, null));
        }

        return detail;
    }

    private static string PeerOf(JsonElement record)
    {
        var peer = Str(record, "peer");
        if (peer.Length > 0)
        {
            return peer;
        }

        var sock = Str(record, "sock");
        if (sock.Length > 0)
        {
            return "sock " + sock;
        }

        var ctx = Str(record, "ctx");
        return ctx.Length > 0 ? "tls " + ctx : string.Empty;
    }
}
