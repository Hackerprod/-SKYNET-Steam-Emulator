using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET.Client.Diag;

/// <summary>
/// Redaction applied to every tail before it is written into a diagnostics bundle. The hook log is not clean (persona, ClientInstanceId, account, server address, full game paths),
/// so: persona and ClientInstanceId values, account numbers and SteamIDs (last 4 digits kept), every host and IP, every absolute path outside the game's own folder, the machine and user name,
/// bearer/JWT strings and the values of token/ticket/auth/key/password/cookie/secret names are replaced. Kept: game name, AppID, exe file name, timestamps, call names, numbers, GC message
/// type numbers. Free text a player types into the game (it can reach console.log) cannot be recognised and stays.
/// </summary>
public sealed class DiagRedact
{
    private readonly string[] _roots;
    private readonly string _profile;
    private readonly Regex? _machine, _user;

    public DiagRedact(IEnumerable<string>? gameRoots, string? machineName = null, string? userName = null, string? profile = null)
    {
        _roots = (gameRoots ?? Array.Empty<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Replace('/', '\\').TrimEnd('\\')).OrderByDescending(r => r.Length).ToArray();
        _profile = (profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Replace('/', '\\').TrimEnd('\\');
        var m = machineName ?? Environment.MachineName; var u = userName ?? Environment.UserName;
        if (m.Length >= 3) _machine = new Regex(@"(?<![\w])" + Regex.Escape(m) + @"(?![\w])", RegexOptions.IgnoreCase);
        if (u.Length >= 3) _user = new Regex(@"(?<![\w])" + Regex.Escape(u) + @"(?![\w])", RegexOptions.IgnoreCase);
    }

    private static readonly Regex Persona = new(@"(?i)(persona(?:name)?\s*=\s*)(.*?)(?= server=| logSuffix=| ClientInstanceId=| account=|\r|\n|$)", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex FallbackPersona = new(@"(?i)(FallbackPersonaName\s*=\s*)[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex Instance = new(@"(?i)(ClientInstanceId\s*=\s*)[^\s,;]+", RegexOptions.Compiled);
    private static readonly Regex Account = new(@"(?i)\b(account(?:id)?\s*=\s*)(\d+)", RegexOptions.Compiled);
    private static readonly Regex SteamId = new(@"\b7656119\d{10}\b", RegexOptions.Compiled);
    private static readonly Regex Url = new(@"(?i)\b([a-z][a-z0-9+.\-]*)://([^\s""'<>/?#]*)([^\s""'<>?#]*)(?:[?#][^\s""'<>]*)?", RegexOptions.Compiled);
    private static readonly Regex WinPath = new(@"(?<![\w])[A-Za-z]:[\\/](?:[^\\/:*?""<>|\r\n]+[\\/])*[^\\/:*?""<>|\s\r\n,;)\]]*", RegexOptions.Compiled);
    private static readonly Regex Unc = new(@"\\\\[^\s""'<>|]+\\[^\s""'<>|]*", RegexOptions.Compiled);
    private static readonly Regex Ipv4 = new(@"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?![\w])", RegexOptions.Compiled);
    private static readonly Regex Ipv6Full = new(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}(?![\w:])", RegexOptions.Compiled);
    private static readonly Regex Ipv6Short = new(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})?::(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})?(?![\w:])", RegexOptions.Compiled);
    private static readonly Regex Bearer = new(@"(?i)\bbearer\s+[A-Za-z0-9\-._~+/=]+", RegexOptions.Compiled);
    private static readonly Regex Jwt = new(@"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", RegexOptions.Compiled);
    private static readonly Regex SecretName = new(@"(?i)\b(\w*(?:token|ticket|auth|apikey|api_key|key|password|passwd|cookie|secret|session)\w*)(\s*[=:]\s*)(""[^""]*""|(?!bearer\b)[^\s,;&]+)", RegexOptions.Compiled);
    private static readonly Regex Opaque = new(@"(?<![\w])[A-Za-z0-9+/_\-]{32,}={0,2}(?![\w])", RegexOptions.Compiled);

    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = text;
        s = Persona.Replace(s, m => m.Groups[1].Value + "<redacted>");
        s = FallbackPersona.Replace(s, "${1}<redacted>");
        s = Instance.Replace(s, "${1}<redacted>");
        s = Account.Replace(s, m => m.Groups[1].Value + "***" + Last4(m.Groups[2].Value));
        s = SteamId.Replace(s, m => "***" + Last4(m.Value));
        s = Url.Replace(s, m => m.Groups[1].Value + "://<host-redacted>" + (m.Groups[3].Value.Length > 0 ? m.Groups[3].Value : "/"));
        s = Unc.Replace(s, "<path>");
        s = WinPath.Replace(s, m => MapPath(m.Value));
        s = Ipv4.Replace(s, "<ip>");
        s = Ipv6Full.Replace(s, "<ip>");
        s = Ipv6Short.Replace(s, "<ip>");
        if (_machine != null) s = _machine.Replace(s, "<machine>");
        if (_user != null) s = _user.Replace(s, "<user>");
        s = Bearer.Replace(s, "Bearer <redacted>");
        s = Jwt.Replace(s, "<redacted>");
        s = SecretName.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + "<redacted>");
        s = Opaque.Replace(s, "<redacted>");
        return s;
    }

    /// <summary>Redacts line by line (a line is cut at 2000 characters first) and drops control characters other than tab.</summary>
    public string RedactLines(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            var l = raw.Length > 2000 ? raw.Substring(0, 2000) + "..." : raw;
            var r = Redact(l);
            foreach (var ch in r) if (ch >= 32 || ch == '\t') sb.Append(ch);
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private string MapPath(string p)
    {
        var n = p.Replace('/', '\\');
        foreach (var root in _roots)
        {
            if (n.Equals(root, StringComparison.OrdinalIgnoreCase)) return "<game>";
            if (n.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return "<game>\\" + n.Substring(root.Length + 1);
        }
        if (_profile.Length > 3 && (n.Equals(_profile, StringComparison.OrdinalIgnoreCase) || n.StartsWith(_profile + "\\", StringComparison.OrdinalIgnoreCase))) return "%USERPROFILE%\\...";
        return "<path>";
    }

    private static string Last4(string digits) => digits.Length <= 4 ? digits : digits.Substring(digits.Length - 4);
}
