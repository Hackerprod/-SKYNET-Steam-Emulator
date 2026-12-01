using System.Text;

namespace SKYNET.Client.Services;

/// <summary>
/// Names of the capture sessions. Captures live only on the server, in one folder per session named like this; the launcher keeps no capture files.
/// A name is yyyyMMdd-HHmmss-&lt;label&gt; with every character outside [A-Za-z0-9._-] replaced by '_' and at most 64 characters, the grammar the server's ingest API accepts.
/// </summary>
public static class CaptureSessions
{
    public const int MaxLength = 64;

    public static string New(string label, string prefix = "")
    {
        var sb = new StringBuilder(DateTime.Now.ToString("yyyyMMdd-HHmmss")).Append('-').Append(prefix);
        foreach (var c in (label ?? "").Trim())
            sb.Append(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '.' || c == '_' || c == '-' ? c : '_');
        if (sb.Length > MaxLength) sb.Length = MaxLength;
        return sb.ToString();
    }
}
