using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET.Client.Diag;

/// <summary>
/// Redaction applied to every tail before it is written into a diagnostics bundle. The hook log is not clean (persona, ClientInstanceId, account, server address, full game paths),
/// so: persona and account names (also the VDF form `"PersonaName" "x"`), the client instance id, account numbers and SteamIDs (any run of 17 or more digits: last 4 kept), every host and IP,
/// every path outside the game folder, the machine and user name, bearer/JWT strings and the values of token/ticket/auth/key/password/cookie/secret names are replaced. Kept: game name, AppID,
/// exe file name, timestamps, call names, numbers, GC message type numbers. Free text a player types into the game (it can reach console.log) cannot be recognised and stays.
/// The text of a game's console.log is attacker-shaped data: every pattern is linear or bounded, every match has a timeout, a line is cut at <see cref="MaxLine"/> characters and one call of
/// <see cref="RedactLines"/> has a time budget.
/// </summary>
public sealed class DiagRedact
{
    public const int MaxLine = 2000;
    /// <summary>Time one match may take; a line that exceeds it is replaced whole.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    /// <summary>Time one <see cref="RedactLines"/> call may take in total; the rest of the lines are dropped.</summary>
    public static int BudgetMs = 3000;

    private readonly string[] _roots;
    private readonly string _profile;
    private readonly Regex? _machine, _user;

    public DiagRedact(IEnumerable<string>? gameRoots, string? machineName = null, string? userName = null, string? profile = null)
    {
        _roots = (gameRoots ?? Array.Empty<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Replace('/', '\\').TrimEnd('\\')).OrderByDescending(r => r.Length).ToArray();
        _profile = (profile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Replace('/', '\\').TrimEnd('\\');
        var m = machineName ?? Environment.MachineName; var u = userName ?? Environment.UserName;
        if (m.Length >= 3) _machine = new Regex(@"(?<![\w])" + Regex.Escape(m) + @"(?![\w])", RegexOptions.IgnoreCase, MatchTimeout);
        if (u.Length >= 3) _user = new Regex(@"(?<![\w])" + Regex.Escape(u) + @"(?![\w])", RegexOptions.IgnoreCase, MatchTimeout);
    }

    private static Regex R(string p, RegexOptions o = RegexOptions.None) => new(p, o, MatchTimeout);

    private static readonly Regex Persona = R(@"(?i)(persona(?:name)?\s*=\s*)(.*?)(?= server=| logSuffix=| ClientInstanceId=| account=|\r|\n|$)", RegexOptions.Multiline);
    private static readonly Regex FallbackPersona = R(@"(?i)(FallbackPersonaName\s*=\s*)[^\r\n]*");
    /// <summary>VDF/JSON-ish `"PersonaName" "Some Body"`, `"AccountName" "x"`.</summary>
    private static readonly Regex Vdf = R(@"(?i)(""(?:persona_?name|account_?name|nick_?name|steam_?id|account_?id|real_?name)""\s*[:\s]\s*"")[^""\r\n]{0,200}("")");
    private static readonly Regex Instance = R(@"(?i)(ClientInstanceId\s*=\s*)[^\s,;]+");
    /// <summary>Unquoted `name=value` / `name: value` for account, steam id, nick, real and user names: a number keeps its last 4 digits, text runs to a comma, semicolon, ampersand or the end of the line (at most 200 characters, no nested quantifier). persona is covered by <see cref="Persona"/>; a value that is already redacted is left alone.</summary>
    private static readonly Regex Ident = R(@"(?i)\b(account_?id|steam_?id|nick_?name|real_?name|user_?name|account|user)(\s{0,3}[=:]\s{0,3})(?!<redacted>|\*\*\*)(\d+|[^,;&\r\n]{1,200})");
    /// <summary>A SteamID64 is 17 digits, but ids of other shapes exist: every run of 17 or more digits is masked.</summary>
    private static readonly Regex LongId = R(@"(?<![\w.])\d{17,}(?![\w])");
    private static readonly Regex Url = R(@"(?i)\b([a-z][a-z0-9+.\-]*)://([^\s""'<>/?#]*)([^\s""'<>?#]*)(?:[?#][^\s""'<>]*)?");
    private static readonly Regex WinPath = R(@"(?<![\w])[A-Za-z]:[\\/](?:[^\\/:*?""<>|\r\n]+[\\/])*[^\\/:*?""<>|\s\r\n,;)\]]*");
    private static readonly Regex Unc = R(@"\\\\[^\s""'<>|]+\\[^\s""'<>|]*");
    private static readonly Regex Ipv4 = R(@"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?![\w])");
    private static readonly Regex Ipv6Full = R(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}(?![\w:])");
    private static readonly Regex Ipv6Short = R(@"(?<![\w:])(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})?::(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})?(?![\w:])");
    private static readonly Regex Bearer = R(@"(?i)\bbearer\s+[A-Za-z0-9\-._~+/=]+");
    private static readonly Regex Jwt = R(@"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*");
    /// <summary>`name = value` pairs: the name is at most 41 characters (linear), and the keyword test is a plain string search in the evaluator.</summary>
    private static readonly Regex Pair = R(@"\b([A-Za-z_][\w]{0,40})(\s*[=:]\s*)(""[^""]*""|(?!bearer\b)[^\s,;&]+)", RegexOptions.IgnoreCase);
    private static readonly string[] SecretWords = { "token", "ticket", "auth", "apikey", "api_key", "key", "password", "passwd", "cookie", "secret", "session" };
    private static readonly Regex Opaque = R(@"(?<![\w])[A-Za-z0-9+/_\-]{32,}={0,2}(?![\w])");

    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = text.Length > MaxLine ? text.Substring(0, MaxLine) + "..." : text;
        try
        {
            s = Persona.Replace(s, m => m.Groups[1].Value + "<redacted>");
            s = FallbackPersona.Replace(s, "${1}<redacted>");
            s = Vdf.Replace(s, "${1}<redacted>${2}");
            s = Instance.Replace(s, "${1}<redacted>");
            s = LongId.Replace(s, m => "***" + Last4(m.Value));
            s = Url.Replace(s, m => m.Groups[1].Value + "://<host-redacted>" + (m.Groups[3].Value.Length > 0 ? m.Groups[3].Value : "/"));
            s = Ident.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + (IsDigits(m.Groups[3].Value) ? "***" + Last4(m.Groups[3].Value) : "<redacted>"));
            s = Unc.Replace(s, "<path>");
            s = WinPath.Replace(s, m => MapPath(m.Value));
            s = Ipv4.Replace(s, "<ip>");
            s = Ipv6Full.Replace(s, "<ip>");
            s = Ipv6Short.Replace(s, "<ip>");
            if (_machine != null) s = _machine.Replace(s, "<machine>");
            if (_user != null) s = _user.Replace(s, "<user>");
            s = Bearer.Replace(s, "Bearer <redacted>");
            s = Jwt.Replace(s, "<redacted>");
            s = Pair.Replace(s, m => IsSecretName(m.Groups[1].Value) ? m.Groups[1].Value + m.Groups[2].Value + "<redacted>" : m.Value);
            s = Opaque.Replace(s, "<redacted>");
        }
        catch (RegexMatchTimeoutException) { return "<line dropped: redaction took too long>"; }
        return s;
    }

    private static bool IsSecretName(string name)
    {
        foreach (var w in SecretWords) if (name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    /// <summary>Redacts line by line (each cut at <see cref="MaxLine"/> characters), drops control characters other than tab, and stops after <see cref="BudgetMs"/>.</summary>
    public string RedactLines(IEnumerable<string> lines)
    {
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        foreach (var raw in lines)
        {
            if (sw.ElapsedMilliseconds > BudgetMs) { sb.Append("<remaining lines dropped: redaction time budget>\r\n"); break; }
            var r = Redact(raw);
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

    private static bool IsDigits(string v) { foreach (var c in v) if (c < '0' || c > '9') return false; return v.Length > 0; }

    private static string Last4(string digits) => digits.Length <= 4 ? digits : digits.Substring(digits.Length - 4);
}
