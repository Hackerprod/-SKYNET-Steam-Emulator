namespace SKYNET_server.Services.Captures;

/// <summary>One row of a calls list: Cells follow the source's column order; Tone drives the row accent.</summary>
public sealed record CaptureRow(int Id, string[] Cells, string Tone);

/// <summary>One window of a calls list. Total counts all calls of the file, Matched those passing the filter.</summary>
public sealed record CapturePage(int Total, int Matched, List<CaptureRow> Rows);

/// <summary>A readable block of a detail view. Kinds: text, json, hex, tree, image, frames (WebSocket frames, one tab separated line each). Content is plain text: the page escapes it.</summary>
public sealed record CaptureSection(string Title, string Kind, string Text, string? Note = null, string? Url = null, string? Download = null);

/// <summary>Detail of one call: key/value fields plus readable sections.</summary>
public sealed class CaptureDetail
{
    public string Title { get; set; } = string.Empty;
    public List<string[]> Fields { get; } = new();
    public List<CaptureSection> Sections { get; } = new();

    public CaptureDetail Field(string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            Fields.Add([name, value]);
        }

        return this;
    }
}

/// <summary>Per-request view options: the game-coordinator app used to name and decode messages (0 = none) and a chunk offset for raw flows.</summary>
public sealed record CaptureViewOptions(uint AppId, int Skip);

/// <summary>A body to send to the client.</summary>
public sealed record CaptureBody(Stream Stream, string ContentType, string FileName);

/// <summary>Row filter: all given parts must match. Status accepts 404, 4xx or a range such as 400-499.</summary>
public sealed record CaptureFilter(string Text, string Dir, string Host, string Status)
{
    public static readonly CaptureFilter None = new(string.Empty, string.Empty, string.Empty, string.Empty);

    public bool IsEmpty => Text.Length == 0 && Dir.Length == 0 && Host.Length == 0 && Status.Length == 0;

    public string Key => string.Join('\u0001', Text, Dir, Host, Status);

    public static bool Contains(string? haystack, string needle)
    {
        return needle.Length == 0 || (haystack != null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    public bool StatusMatches(int status)
    {
        if (Status.Length == 0)
        {
            return true;
        }

        var s = Status.Trim().ToLowerInvariant();
        if (s.Length == 3 && s.EndsWith("xx") && char.IsDigit(s[0]))
        {
            return status / 100 == s[0] - '0';
        }

        var dash = s.IndexOf('-');
        if (dash > 0 && int.TryParse(s[..dash], out var low) && int.TryParse(s[(dash + 1)..], out var high))
        {
            return status >= low && status <= high;
        }

        return int.TryParse(s, out var exact) && status == exact;
    }
}

/// <summary>A source of calls inside a session: one jsonl file read through a line index.</summary>
public interface ICaptureSource
{
    string Name { get; }

    string File { get; }

    string[] Columns { get; }

    CapturePage GetPage(string session, CaptureFilter filter, int skip, int take, CaptureViewOptions view);

    CaptureDetail? GetDetail(string session, int id, CaptureViewOptions view);

    /// <summary>The raw payload of a call (part req/res for HTTP). decode removes the content encoding; inline only serves recognised image types.</summary>
    CaptureBody? GetBody(string session, int id, string part, bool decode, bool inline);

    /// <summary>Drops everything cached for a session, so a later session with the same name starts clean.</summary>
    void Forget(string session);
}
