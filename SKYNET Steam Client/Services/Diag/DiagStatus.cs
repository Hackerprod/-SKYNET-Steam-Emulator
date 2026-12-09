using System.Globalization;
using System.Text;
using System.Text.Json;
using SKYNET.Client.Services;

namespace SKYNET.Client.Diag;

/// <summary>One evidence line of a <see cref="DiagStatus"/>: the English text plus its message code (empty code: a log line or other raw text, shown as written).</summary>
public sealed class DiagStatusLine
{
    public string Line { get; set; } = "";
    public string Key { get; set; } = "";
    public string[] Args { get; set; } = new string[0];
}

/// <summary>
/// The feed of a diagnosed headless launch (<c>--launch ... --status-file F</c>), read by the Aether client: the launcher's verdict of the running game and, once the run ended,
/// its report. A plain class with <c>{ get; set; }</c> properties on purpose (no record, no <c>init</c>: net472 has no IsExternalInit), linked into the launcher and the client.
/// Messages travel as a Loc key plus string arguments (as <see cref="CliResult"/>) with their English text beside them, so the reader shows them in its own language and a code it
/// does not know in English. <see cref="V"/> is informational: unknown fields and a higher version still parse. The writer replaces the file atomically; the reader never throws.
/// </summary>
public sealed class DiagStatus
{
    public const int Version = 1;
    public const string Watching = "watching";
    /// <summary>Evidence lines carried (the report keeps all of them in the bundle).</summary>
    public const int MaxEvidence = 8;
    /// <summary>Largest status file <see cref="Read"/> accepts (the real one is a few KB).</summary>
    public const int MaxBytes = 256 * 1024;

    public int V { get; set; } = Version;
    /// <summary>The verdict state (<see cref="VerdictState"/>), or <see cref="Watching"/> before the first verdict.</summary>
    public string State { get; set; } = Watching;
    public string Confidence { get; set; } = "";
    public bool Final { get; set; }
    /// <summary>The run ended and its report was made: the verdict is the one the player is told (see <see cref="WorstWasEarlier"/>).</summary>
    public bool Finished { get; set; }
    public bool WorstWasEarlier { get; set; }
    /// <summary>The summary code (empty: the text exists only in English, in <see cref="SummaryEnglish"/>).</summary>
    public string SummaryKey { get; set; } = "";
    public string[] SummaryArgs { get; set; } = new string[0];
    public string SummaryEnglish { get; set; } = "";
    public DiagStatusLine[] Evidence { get; set; } = new DiagStatusLine[0];
    /// <summary>The report folder of the run (only with <see cref="Finished"/>), null when none was written.</summary>
    public string? BundleDir { get; set; }

    /// <summary>The launch worked and nothing was judged yet.</summary>
    public static DiagStatus Watch() => new DiagStatus();

    /// <summary>A verdict (running) or the report of a finished run (<paramref name="finished"/>), as the feed carries it.</summary>
    public static DiagStatus From(VerdictResult v, bool finished, bool worstWasEarlier, string? bundleDir)
    {
        var s = new DiagStatus
        {
            State = v.State,
            Confidence = v.Confidence ?? "",
            Final = v.Final,
            Finished = finished,
            WorstWasEarlier = worstWasEarlier,
            SummaryEnglish = v.Summary ?? "",
            BundleDir = finished ? bundleDir : null,
        };
        if (v.SummaryText is { Key.Length: > 0 } t) { s.SummaryKey = t.Key; s.SummaryArgs = ArgsOf(t); }
        var lines = new List<DiagStatusLine>();
        foreach (var line in v.Evidence)
        {
            if (lines.Count >= MaxEvidence) break;
            var l = new DiagStatusLine { Line = line };
            if (v.EvidenceText.TryGetValue(line, out var e) && e.Key.Length > 0) { l.Key = e.Key; l.Args = ArgsOf(e); }
            lines.Add(l);
        }
        s.Evidence = lines.ToArray();
        return s;
    }

    private static string[] ArgsOf(LocText text)
    {
        var list = new List<string>();
        foreach (var a in text.Args) list.Add(Convert.ToString(a, CultureInfo.InvariantCulture) ?? "");
        return list.ToArray();
    }

    /// <summary>The verdict as the classifier made it. A code this build has no text for falls back to the English text written beside it (never the raw key).</summary>
    public VerdictResult ToVerdict()
    {
        var v = new VerdictResult { State = State, Confidence = Confidence, Final = Final, Summary = SummaryEnglish };
        if (SummaryKey.Length > 0 && Loc.Has(SummaryKey)) v.SummaryText = new LocText(SummaryKey, (object?[])SummaryArgs);
        foreach (var l in Evidence)
        {
            v.Evidence.Add(l.Line);
            if (l.Key.Length > 0 && Loc.Has(l.Key)) v.EvidenceText[l.Line] = new LocText(l.Key, (object?[])l.Args);
        }
        return v;
    }

    public string ToJson()
    {
        using var ms = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("v", V);
            w.WriteString("state", State);
            w.WriteString("confidence", Confidence);
            w.WriteBoolean("final", Final);
            w.WriteBoolean("finished", Finished);
            w.WriteBoolean("worstWasEarlier", WorstWasEarlier);
            w.WriteString("summaryKey", SummaryKey);
            WriteArgs(w, "summaryArgs", SummaryArgs);
            w.WriteString("summaryEnglish", SummaryEnglish);
            w.WriteStartArray("evidence");
            foreach (var l in Evidence)
            {
                w.WriteStartObject();
                w.WriteString("line", l.Line);
                w.WriteString("key", l.Key);
                WriteArgs(w, "args", l.Args);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (BundleDir != null) w.WriteString("bundleDir", BundleDir);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteArgs(Utf8JsonWriter w, string name, string[] args)
    {
        w.WriteStartArray(name);
        foreach (var a in args) w.WriteStringValue(a);
        w.WriteEndArray();
    }

    private static string[] ReadArgs(JsonElement v)
    {
        var list = new List<string>();
        if (v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray()) list.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString());
        return list.ToArray();
    }

    private static string Str(JsonElement v, string keep) => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : keep;

    /// <summary>Null for text that is not a JSON object; missing or mistyped fields keep their defaults, unknown fields are ignored.</summary>
    public static DiagStatus? FromJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var s = new DiagStatus();
            foreach (var p in root.EnumerateObject())
            {
                var v = p.Value;
                switch (p.Name.ToLowerInvariant())
                {
                    case "v": if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var ver)) s.V = ver; break;
                    case "state": s.State = Str(v, s.State); break;
                    case "confidence": s.Confidence = Str(v, s.Confidence); break;
                    case "final": s.Final = v.ValueKind == JsonValueKind.True; break;
                    case "finished": s.Finished = v.ValueKind == JsonValueKind.True; break;
                    case "worstwasearlier": s.WorstWasEarlier = v.ValueKind == JsonValueKind.True; break;
                    case "summarykey": s.SummaryKey = Str(v, s.SummaryKey); break;
                    case "summaryargs": s.SummaryArgs = ReadArgs(v); break;
                    case "summaryenglish": s.SummaryEnglish = Str(v, s.SummaryEnglish); break;
                    case "bundledir": if (v.ValueKind == JsonValueKind.String) s.BundleDir = v.GetString(); break;
                    case "evidence":
                        if (v.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<DiagStatusLine>();
                            foreach (var item in v.EnumerateArray())
                            {
                                if (list.Count >= MaxEvidence) break;
                                if (item.ValueKind == JsonValueKind.String) { list.Add(new DiagStatusLine { Line = item.GetString() ?? "" }); continue; }
                                if (item.ValueKind != JsonValueKind.Object) continue;
                                var l = new DiagStatusLine();
                                foreach (var q in item.EnumerateObject())
                                {
                                    switch (q.Name.ToLowerInvariant())
                                    {
                                        case "line": l.Line = Str(q.Value, l.Line); break;
                                        case "key": l.Key = Str(q.Value, l.Key); break;
                                        case "args": l.Args = ReadArgs(q.Value); break;
                                    }
                                }
                                list.Add(l);
                            }
                            s.Evidence = list.ToArray();
                        }
                        break;
                }
            }
            return s;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Replaces the file so a reader of the exact name never sees a partial file or a missing one: the text goes to the fixed temp name <c>&lt;file&gt;.tmp</c> (one writer at a time, see
    /// <c>DiagStatusSink</c>), then <c>File.Replace</c> when the target exists, <c>File.Move</c> when it does not. The folder is created. False when it could not be written (the caller logs it).
    /// </summary>
    public bool Write(string file)
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file));
            if (!string.IsNullOrEmpty(folder)) System.IO.Directory.CreateDirectory(folder);
            var temp = file + ".tmp";
            System.IO.File.WriteAllText(temp, ToJson(), new UTF8Encoding(false));
            if (System.IO.File.Exists(file)) System.IO.File.Replace(temp, file, null);
            else System.IO.File.Move(temp, file);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The feed file, or null when it is missing, locked for a moment, partial or not a status (never throws). Opened with every share mode so the writer's replace is never blocked.</summary>
    public static DiagStatus? Read(string file)
    {
        try
        {
            using var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            // The real file is a few KB: a bigger one is not ours, and the reader keeps its previous state (null).
            var buf = new byte[MaxBytes + 1];
            var n = 0;
            int got;
            while (n < buf.Length && (got = fs.Read(buf, n, buf.Length - n)) > 0) n += got;
            if (n > MaxBytes) return null;
            using var sr = new System.IO.StreamReader(new System.IO.MemoryStream(buf, 0, n), new UTF8Encoding(false), true);
            return FromJson(sr.ReadToEnd());
        }
        catch (Exception) { return null; }
    }
}
