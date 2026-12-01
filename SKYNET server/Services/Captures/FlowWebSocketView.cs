using System.Text;
using System.Text.Json;

namespace SKYNET_server.Services.Captures;

/// <summary>
/// The frames of a WebSocket exchange for the detail view: one line per recorded frame or message, tab separated (time, direction, opcode, size, source, content) in a section of kind <c>frames</c>.
/// Text shows as text with control characters escaped, binary and control frames as hex of their first bytes, a Close with its code and reason; messages that arrived fragmented say so.
/// Paged like raw flows; the sidecar of a payload over the record's display size is on disk only.
/// </summary>
internal static class FlowWebSocketView
{
    private const int FramesPerView = 200;
    private const int TextCap = 128 * 1024;
    private const int PayloadCap = 300;
    private const int HexBytes = 32;

    public static CaptureSection Build(CaptureLineIndex lines, FlowCall call, int skip, string session)
    {
        var sb = new StringBuilder();
        var from = Math.Max(0, skip);
        var to = Math.Min(call.WsLines.Count, from + FramesPerView);
        var shown = from;
        for (; shown < to && sb.Length < TextCap; shown++)
        {
            var data = lines.ReadLine(call.WsLines[shown]);
            if (data == null)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(data);
            sb.Append(Line(doc.RootElement)).Append('\n');
        }

        var note = shown < call.WsLines.Count
            ? $"frames {from + 1}-{shown} of {call.WsLines.Count}; more with /api/captures/{session}/calls/flows/{call.Id}?skip={shown}"
            : call.WsLines.Count == 0 ? "no frames recorded" : null;
        return new CaptureSection("WebSocket frames", "frames", sb.ToString(), note);
    }

    private static string Line(JsonElement r)
    {
        var time = Text(r, "t");
        var t = time.Contains('T') ? time[(time.IndexOf('T') + 1)..].TrimEnd('Z') : time;
        var op = Text(r, "op");
        var size = Num(r, "size");
        var fragments = Num(r, "fragments");
        var sb = new StringBuilder();
        sb.Append(t).Append('\t').Append(Text(r, "dir") == "c2s" ? "C>S" : "S>C").Append('\t').Append(op).Append('\t').Append(size.ToString("N0")).Append(" B").Append('\t').Append(Text(r, "src")).Append('\t');
        if (op == "close")
        {
            sb.Append(r.TryGetProperty("code", out var code) ? code.ToString() : "no code");
            var reason = Text(r, "reason");
            if (reason.Length > 0)
            {
                sb.Append(" \"").Append(Escape(reason, PayloadCap)).Append('"');
            }
        }
        else if (r.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
        {
            sb.Append(Escape(text.GetString() ?? string.Empty, PayloadCap));
        }
        else if (r.TryGetProperty("b64", out var b64) && b64.ValueKind == JsonValueKind.String)
        {
            var bytes = Convert.FromBase64String(b64.GetString() ?? string.Empty);
            sb.Append(Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, HexBytes))).ToLowerInvariant());
            if (bytes.Length > HexBytes)
            {
                sb.Append(" ...");
            }
        }

        if (fragments > 1)
        {
            sb.Append("  (").Append(fragments).Append(" fragments)");
        }

        return sb.ToString();
    }

    private static string Escape(string text, int cap)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
        {
            if (sb.Length >= cap)
            {
                sb.Append("...");
                break;
            }

            switch (c)
            {
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    sb.Append(c < ' ' ? '.' : c);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string Text(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static long Num(JsonElement r, string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
}
