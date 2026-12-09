using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SKYNET.Client.Services;

/// <summary>
/// The answer file of the launcher's command line (<c>--result-file</c>), read by the Aether client: what a failed <c>--launch</c> or a <c>--capture-real</c> request has to say.
/// A plain class with <c>{ get; set; }</c> properties on purpose (no record, no <c>init</c>: net472 has no IsExternalInit), linked into the launcher and the client.
/// Messages travel as a Loc key plus string arguments (every failure argument is a file name, a game name or an exception message) and are rebuilt with
/// <c>new LocText(key, args)</c>, so the reader shows them in its own language. The writer is atomic (temp file, then move); the reader never throws.
/// </summary>
public sealed class CliResult
{
    public bool Ok { get; set; }
    /// <summary>The failure message code (empty for a success; "" with one argument is a text that exists only in English, see <see cref="LocText.Literal"/>).</summary>
    public string Key { get; set; } = "";
    public string[] Args { get; set; } = new string[0];
    /// <summary>A capture start that worked: the server the capture goes to.</summary>
    public string Url { get; set; } = "";
    /// <summary>A capture start that worked: the capture session name on the server.</summary>
    public string Session { get; set; } = "";
    /// <summary>A capture start that worked: the game process id.</summary>
    public int Pid { get; set; }
    /// <summary>A preflight that passed: Steam does not look signed in.</summary>
    public bool SignedOut { get; set; }

    public static CliResult Failure(LocText text) => new CliResult { Ok = false, Key = text.Key, Args = ArgsOf(text) };

    /// <summary>The failure as a message (a result with no key has none).</summary>
    public LocText? ToLocText() => Key.Length == 0 && Args.Length == 0 ? null : new LocText(Key, (object?[])Args);

    private static string[] ArgsOf(LocText text)
    {
        var list = new List<string>();
        foreach (var a in text.Args) list.Add(Convert.ToString(a, CultureInfo.InvariantCulture) ?? "");
        return list.ToArray();
    }

    public string ToJson()
    {
        using var ms = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", Ok);
            w.WriteString("key", Key);
            w.WriteStartArray("args");
            foreach (var a in Args) w.WriteStringValue(a);
            w.WriteEndArray();
            w.WriteString("url", Url);
            w.WriteString("session", Session);
            w.WriteNumber("pid", Pid);
            w.WriteBoolean("signedOut", SignedOut);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Null for text that is not a JSON object; missing or mistyped fields keep their defaults.</summary>
    public static CliResult? FromJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text!);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var r = new CliResult();
            foreach (var p in root.EnumerateObject())
            {
                var v = p.Value;
                switch (p.Name.ToLowerInvariant())
                {
                    case "ok": r.Ok = v.ValueKind == JsonValueKind.True; break;
                    case "signedout": r.SignedOut = v.ValueKind == JsonValueKind.True; break;
                    case "key": if (v.ValueKind == JsonValueKind.String) r.Key = v.GetString() ?? ""; break;
                    case "url": if (v.ValueKind == JsonValueKind.String) r.Url = v.GetString() ?? ""; break;
                    case "session": if (v.ValueKind == JsonValueKind.String) r.Session = v.GetString() ?? ""; break;
                    case "pid": if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var pid)) r.Pid = pid; break;
                    case "args":
                        if (v.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<string>();
                            foreach (var item in v.EnumerateArray())
                                list.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString());
                            r.Args = list.ToArray();
                        }
                        break;
                }
            }
            return r;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Writes the result so a reader of the exact name never sees a partial file: temp file, then move (net472 File.Move cannot overwrite, so the target goes first). The folder is created.
    /// Returns false when it could not be written (the caller only logs it).
    /// </summary>
    public bool Write(string file)
    {
        try
        {
            var folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file));
            if (!string.IsNullOrEmpty(folder)) System.IO.Directory.CreateDirectory(folder);
            var temp = file + ".tmp";
            System.IO.File.WriteAllText(temp, ToJson(), new UTF8Encoding(false));
            if (System.IO.File.Exists(file)) System.IO.File.Delete(file);
            System.IO.File.Move(temp, file);
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The result file, or null when it is missing, still being moved, or not a result (never throws).</summary>
    public static CliResult? Read(string file)
    {
        try
        {
            if (!System.IO.File.Exists(file)) return null;
            return FromJson(System.IO.File.ReadAllText(file, Encoding.UTF8));
        }
        catch (Exception) { return null; }
    }
}
