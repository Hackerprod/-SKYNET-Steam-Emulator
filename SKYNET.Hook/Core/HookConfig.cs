using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Reads the steam_api.ini the launcher writes (<exe dir>\SKYNET\steam_api.ini). Parser rules:
///  - section lines start at column 0 with '[' (brackets removed anywhere in the line), '#'/';' lines are comments;
///  - "key = value": every " =" and "= " is collapsed, the line is split on '=' and the parts after the first are joined with a space;
///  - keys and sections are case sensitive, the FIRST section of a name and the FIRST key of a name win;
///  - values read through <see cref="Get"/> are normalised bool -> int -> ulong -> string (so "007" reads as "7"), values read by
///    walking the section (<see cref="Last"/>: AppId, ServerUrl, UseActiveWebUser) are raw and the LAST occurrence wins;
///  - booleans are only true/false (bool.TryParse), anything else keeps the default.
/// Nothing is ever written back.
/// </summary>
internal sealed class IniFile
{
    private readonly Dictionary<string, List<KeyValuePair<string, string>>> _sections = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);

    public static IniFile Load(string path)
    {
        var ini = new IniFile();
        string[] lines;
        try { if (!File.Exists(path)) return ini; lines = File.ReadAllLines(path); } catch { return ini; }
        List<KeyValuePair<string, string>>? cur = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                var name = line.Replace("[", "").Replace("]", "");
                if (ini._sections.ContainsKey(name)) cur = new List<KeyValuePair<string, string>>();   // duplicate section: the first one wins, the copy is dropped
                else ini._sections[name] = cur = new List<KeyValuePair<string, string>>();
            }
            else if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal)) { }
            else if (line.Contains("="))
            {
                var l = line.Replace(" =", "=").Replace("= ", "=");
                var parts = l.Split('=');
                if (parts.Length > 1 && cur != null)
                {
                    var v = new StringBuilder();
                    for (var s = 1; s < parts.Length; s++) v.Append(s == parts.Length - 1 ? parts[s] : parts[s] + " ");
                    cur.Add(new KeyValuePair<string, string>(parts[0], v.ToString()));
                }
            }
        }
        return ini;
    }

    private static string Normalise(string v)
    {
        if (bool.TryParse(v, out var b)) return b.ToString();
        if (int.TryParse(v, out var i)) return i.ToString();
        if (ulong.TryParse(v, out var u)) return u.ToString();
        return v;
    }

    /// <summary>Indexer-style read (Settings.GetString/GetUInt/GetBool): first key wins, normalised; null when absent.</summary>
    public string? Get(string section, string key)
    {
        if (!_sections.TryGetValue(section, out var l)) return null;
        foreach (var kv in l) if (kv.Key == key) return Normalise(kv.Value);
        return null;
    }

    /// <summary>Walk-style read: every item of the section, raw values, the last matching key wins; null when absent.</summary>
    public string? Last(string section, params string[] keys)
    {
        if (!_sections.TryGetValue(section, out var l)) return null;
        string? r = null;
        foreach (var kv in l) if (Array.IndexOf(keys, kv.Key) >= 0) r = kv.Value;
        return r;
    }

    public uint GetUInt(string section, string key, uint fallback) => Get(section, key) is { } v && uint.TryParse(v, out var p) ? p : fallback;
}

/// <summary>Everything the hook takes from the launcher-written ini plus the process role and log suffix the launcher passes.</summary>
internal sealed class HookConfig
{
    public string IniPath = "";
    /// <summary>[Game Settings] AppId = the game's real id (session, GC and server calls).</summary>
    public uint AppId;
    public uint CompatibilityAppId;
    /// <summary>CompatibilityAppId != 0 ? CompatibilityAppId : AppId (what the game is told: ISteamUtils::GetAppID, presence).</summary>
    public uint ReportedAppId;
    public string Language = "english";
    public string PersonaName = "";
    public uint AccountId;
    public string ClientInstanceId = "";
    public string ServerUrl = DefaultServer;
    public bool UseActiveWebUser = true;
    public string Role = "client";
    public string LogSuffix = "";
    /// <summary>[Capture] Session = the capture session on the server (records go to api/captures/&lt;Session&gt;/net, the relay files its flows under it); "" = no capture.</summary>
    public string CaptureSession = "";
    /// <summary>[Capture] Gc = true: the emulated game coordinator messages are recorded to api/captures/&lt;Session&gt;/gc.</summary>
    public bool CaptureGc;
    /// <summary>[Capture] Net = true: the network recorders run and record to api/captures/&lt;Session&gt;/net.</summary>
    public bool CaptureNet;
    /// <summary>[Capture] RelayPort = TCP port of the server's net relay; 0 = no relay.</summary>
    public int RelayPort;
    /// <summary>[Capture] Hosts = comma separated host patterns (exact names or *.suffix): the relay redirects only the connections to those names; empty = every connection.</summary>
    public string[] RelayHosts = Array.Empty<string>();

    /// <summary>[Game Settings] LazyShim = true or env SKYNET_LAZY_SHIM=1: no pre-wake LoadLibrary / IAT patch; the shim is armed by LibraryWatch when the game loads its own steam_api64.</summary>
    public bool LazyShim;

    /// <summary>[Debug] UgcTrace = true or env SKYNET_UGC_TRACE=1: the redacted ISteamUGC / Workshop-dialog trace (ugc-trace.log), off by default.</summary>
    public bool UgcTrace;

    public const string DefaultServer = "http://127.0.0.1:27080/";
    public bool Dedicated => Role == "dedicated";

    /// <summary>Default ini: <game exe dir>\SKYNET\steam_api.ini.</summary>
    public static string DefaultIniPath(string exeDir) => Path.Combine(exeDir, "SKYNET", "steam_api.ini");

    /// <summary>Missing ini = the defaults above; a missing instance id becomes a random one. role: "dedicated" or anything else = client.</summary>
    public static HookConfig Resolve(string iniPath, string role, string logSuffix)
    {
        var c = new HookConfig { IniPath = iniPath };
        var ini = IniFile.Load(iniPath);

        if (ini.Last("Game Settings", "AppId") is { } a && uint.TryParse(a, out var appId)) c.AppId = appId;
        if (ini.Last("Game Settings", "LazyShim") is { } lz && bool.TryParse(lz.Trim(), out var lzb)) c.LazyShim = lzb;
        if (Environment.GetEnvironmentVariable("SKYNET_LAZY_SHIM") is { } lze && (lze.Trim() == "1" || lze.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))) c.LazyShim = true;
        if (ini.Last("Debug", "UgcTrace") is { } ut && bool.TryParse(ut.Trim(), out var utb)) c.UgcTrace = utb;
        if (Environment.GetEnvironmentVariable("SKYNET_UGC_TRACE") is { } ute && (ute.Trim() == "1" || ute.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))) c.UgcTrace = true;
        c.CompatibilityAppId = ini.GetUInt("Game Settings", "CompatibilityAppId", 0);
        c.ReportedAppId = c.CompatibilityAppId != 0 ? c.CompatibilityAppId : c.AppId;
        if (ini.Get("Game Settings", "Languaje") is { Length: > 0 } lang) c.Language = lang;
        c.PersonaName = ini.Get("User Settings", "FallbackPersonaName") ?? "";
        c.AccountId = ini.GetUInt("User Settings", "FallbackAccountId", 0);
        c.ClientInstanceId = ini.Get("User Settings", "ClientInstanceId") ?? "";
        if (c.ClientInstanceId.Length == 0) c.ClientInstanceId = "hook" + Guid.NewGuid().ToString("N").Substring(0, 24);
        if (ini.Last("Network Settings", "ServerUrl") is { } su && su.Trim().Length > 0) c.ServerUrl = su.Trim();
        if (ini.Last("Network Settings", "UseActiveWebUser") is { } uw && bool.TryParse(uw, out var uwb)) c.UseActiveWebUser = uwb;

        if (ini.Last("Capture", "Session") is { } cs) c.CaptureSession = cs.Trim();
        if (ini.Last("Capture", "Gc") is { } cg && bool.TryParse(cg.Trim(), out var cgb)) c.CaptureGc = cgb;
        if (ini.Last("Capture", "Net") is { } cn && bool.TryParse(cn.Trim(), out var cnb)) c.CaptureNet = cnb;
        if (ini.Last("Capture", "RelayPort") is { } rp && int.TryParse(rp.Trim(), out var relayPort) && relayPort > 0 && relayPort <= 65535) c.RelayPort = relayPort;
        c.RelayHosts = HostPatterns.Parse(ini.Last("Capture", "Hosts"));

        c.Role = string.Equals(role, "dedicated", StringComparison.OrdinalIgnoreCase) ? "dedicated" : "client";
        c.LogSuffix = SanitiseSuffix(logSuffix);
        return c;
    }

    /// <summary>Invalid file name characters of the log suffix become '_'.</summary>
    private static string SanitiseSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return "";
        foreach (var invalid in Path.GetInvalidFileNameChars()) suffix = suffix.Replace(invalid, '_');
        return suffix;
    }

    /// <summary>steam_api.log or steam_api.&lt;suffix&gt;.log, and the hits table next to it (a client and several dedicated servers share the game's SKYNET folder).</summary>
    public string LogFileName => LogSuffix.Length > 0 ? "steam_api." + LogSuffix + ".log" : "steam_api.log";
    public string UgcTraceFileName => LogSuffix.Length > 0 ? "ugc-trace." + LogSuffix + ".log" : "ugc-trace.log";
    public string HitsFileName => LogSuffix.Length > 0 ? "steam_api." + LogSuffix + ".hits.tsv" : "steam_api.hits.tsv";

    public override string ToString() =>
        "Role=" + Role + " ini=" + IniPath + " ClientInstanceId=" + ClientInstanceId + " AppId=" + AppId +
        (CompatibilityAppId != 0 ? " CompatibilityAppId=" + CompatibilityAppId : "") + " ReportedAppId=" + ReportedAppId + " lang=" + Language +
        " account=" + AccountId + " persona=" + PersonaName + " server=" + ServerUrl + " logSuffix=" + LogSuffix +
        (CaptureSession.Length > 0 ? " captureSession=" + CaptureSession : "") + (LazyShim ? " lazyShim" : "") + (UgcTrace ? " ugcTrace" : "") + (CaptureGc ? " captureGc" : "") + (CaptureNet ? " captureNet" : "") + (RelayPort > 0 ? " relayPort=" + RelayPort : "") + (RelayHosts.Length > 0 ? " relayHosts=" + string.Join(",", RelayHosts) : "");
}
