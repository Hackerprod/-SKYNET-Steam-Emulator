using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// A source where every line is one call (game-coordinator messages, socket/TLS records). Unfiltered pages are read by seeking
/// to the line offsets; a filter scans the file once sequentially and the matching line numbers are cached.
/// </summary>
public abstract class JsonlCaptureSource : ICaptureSource
{
    private readonly CaptureIndexes _indexes;
    private readonly CaptureMatchCache _matches = new();

    protected JsonlCaptureSource(CaptureIndexes indexes)
    {
        _indexes = indexes;
    }

    public abstract string Name { get; }

    public void Forget(string session) => _matches.RemoveSession(session);


    public abstract string File { get; }

    public abstract string[] Columns { get; }

    protected abstract CaptureRow BuildRow(int id, JsonElement record, CaptureViewOptions view);

    protected abstract bool Matches(JsonElement record, CaptureFilter filter, CaptureViewOptions view);

    protected abstract CaptureDetail BuildDetail(int id, JsonElement record, CaptureViewOptions view);

    /// <summary>The recorded payload bytes of the line, as stored.</summary>
    public CaptureBody? GetBody(string session, int id, string part, bool decode, bool inline) => RawBody(session, id, Name + "-" + id + ".bin");

    public CapturePage GetPage(string session, CaptureFilter filter, int skip, int take, CaptureViewOptions view)
    {
        var index = _indexes.Get(session, File);
        var total = index.Count;
        var rows = new List<CaptureRow>();
        if (filter.IsEmpty)
        {
            foreach (var (line, data) in index.ReadLines(skip, Math.Min(total, skip + take)))
            {
                rows.Add(Row(line, data, view));
            }

            return new CapturePage(total, total, rows);
        }

        var key = string.Join(CaptureMatchCache.KeySeparator, session, File, total, filter.Key, view.AppId);
        var ids = _matches.GetOrBuild(key, () => Scan(index, total, filter, view));
        foreach (var id in ids.Skip(skip).Take(take))
        {
            var data = index.ReadLine(id);
            if (data != null)
            {
                rows.Add(Row(id, data, view));
            }
        }

        return new CapturePage(total, ids.Length, rows);
    }

    public CaptureDetail? GetDetail(string session, int id, CaptureViewOptions view)
    {
        var data = _indexes.Get(session, File).ReadLine(id);
        if (data == null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(data);
            return BuildDetail(id, doc.RootElement, view);
        }
        catch (JsonException)
        {
            return RawLineDetail(id, data);
        }
    }

    private int[] Scan(CaptureLineIndex index, int total, CaptureFilter filter, CaptureViewOptions view)
    {
        var ids = new List<int>();
        foreach (var (line, data) in index.ReadLines(0, total))
        {
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (Matches(doc.RootElement, filter, view))
                {
                    ids.Add(line);
                }
            }
            catch (JsonException)
            {
            }
        }

        return ids.ToArray();
    }

    private CaptureRow Row(int id, byte[] data, CaptureViewOptions view)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            return BuildRow(id, doc.RootElement, view);
        }
        catch (JsonException)
        {
            var cells = new string[Columns.Length];
            Array.Fill(cells, string.Empty);
            cells[0] = id.ToString();
            cells[^1] = "unreadable line";
            return new CaptureRow(id, cells, "meta");
        }
    }

    private static CaptureDetail RawLineDetail(int id, byte[] data)
    {
        var detail = new CaptureDetail { Title = "Line " + id };
        detail.Sections.Add(PayloadView.Describe("Line (not valid JSON)", data, null, data.Length, null));
        return detail;
    }

    /// <summary>Time of a record: milliseconds since the recorder started, shown as seconds.</summary>
    protected static string Elapsed(JsonElement record)
    {
        return record.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms)
            ? "+" + (ms / 1000.0).ToString("0.000") + "s"
            : string.Empty;
    }

    protected static string Str(JsonElement record, string name)
    {
        return record.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString() : string.Empty;
    }

    protected static long Num(JsonElement record, string name)
    {
        return record.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    }

    /// <summary>The recorded payload bytes of a record (base64), or null when it has none or is malformed.</summary>
    protected static byte[]? Payload(JsonElement record)
    {
        if (!record.TryGetProperty("b64", out var b64) || b64.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(b64.GetString() ?? string.Empty);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    protected CaptureBody? RawBody(string session, int id, string fileName)
    {
        var data = _indexes.Get(session, File).ReadLine(id);
        if (data == null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(data);
        var payload = Payload(doc.RootElement);
        return payload == null ? null : new CaptureBody(new MemoryStream(payload, false), "application/octet-stream", fileName);
    }
}
