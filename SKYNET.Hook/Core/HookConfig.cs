using System.Text;

namespace SKYNET.Hook;

/// <summary>
/// Reads steam_api.ini exactly like the emulator (steam_api\Helpers\IniParser.cs + Settings.cs), so the hook runs with the
/// same file the launcher writes (<exe dir>\SKYNET\steam_api.ini). Parser quirks kept on purpose:
///  - section lines start at column 0 with '[' (brackets removed anywhere in the line), '#'/';' lines are comments;
///  - "key = value": every " =" and "= " is collapsed, the line is split on '=' and the parts after the first are joined with a space;
///  - keys and sections are case sensitive, the FIRST section of a name and the FIRST key of a name win;
///  - values read through the indexer are normalised bool -> int -> ulong -> string (so "007" reads as "7"), values read by
///    walking the section (AppId, ServerUrl, UseActiveWebUser) are raw and the LAST occurrence wins;
///  - booleans are only true/false (bool.TryParse), anything else keeps the default.
/// Nothing is ever written back.
/// </summary>
internal sealed class IniFile
{
    private readonly Dictionary<string, List<KeyValuePair<string, string>>> _sections = new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.Ordinal);
    public bool Found;

    public static IniFile Load(string path)
    {
        var ini = new IniFile();
        string[] lines;
        try { if (!File.Exists(path)) return ini; lines = File.ReadAllLines(path); } catch { return ini; }
        ini.Found = true;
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
    public bool GetBool(string section, string key, bool fallback) => Get(section, key) is { } v && bool.TryParse(v, out var p) ? p : fallback;
}

/// <summary>Everything the hook takes from the launcher-written ini plus the process role (see Resolve).</summary>
internal sealed class HookConfig
{
    public string IniPath = "";
    public bool IniFound;
    /// <summary>[Game Settings] AppId = the game's real id (session, GC and server calls).</summary>
    public uint AppId = 570;
    public uint CompatibilityAppId;
    /// <summary>CompatibilityAppId != 0 ? CompatibilityAppId : AppId (what the game is told: ISteamUtils::GetAppID, presence).</summary>
    public uint ReportedAppId = 570;
    public string Language = "english";
    public string PersonaName = "";
    public uint AccountId;
    public string ClientInstanceId = "";
    public string ServerUrl = DefaultServer;
    public bool UseActiveWebUser = true;
    public string Role = "client";
    public string LogSuffix = "";

    public const string DefaultServer = "http://10.0.0.1:27080/";
    public bool Dedicated => Role == "dedicated";

    /// <summary>Default ini: <game exe dir>\SKYNET\steam_api.ini.</summary>
    public static string DefaultIniPath(string exeDir) => Path.Combine(exeDir, "SKYNET", "steam_api.ini");

    /// <summary>
    /// ini first, then explicit overrides (non-empty strings; the launcher's --server/--account/--persona/--instance).
    /// Missing ini = the defaults above; instance falls back to a random id like the emulator's first run.
    /// </summary>
    public static HookConfig Resolve(string iniPath, string server, string account, string persona, string instance, string role, string logSuffix, string commandLine)
    {
        var c = new HookConfig { IniPath = iniPath };
        var ini = IniFile.Load(iniPath);
        c.IniFound = ini.Found;

        if (ini.Last("Game Settings", "AppId") is { } a && uint.TryParse(a, out var appId)) c.AppId = appId;
        c.CompatibilityAppId = ini.GetUInt("Game Settings", "CompatibilityAppId", 0);
        c.ReportedAppId = c.CompatibilityAppId != 0 ? c.CompatibilityAppId : c.AppId;
        if (ini.Get("Game Settings", "Languaje") is { Length: > 0 } lang) c.Language = lang;
        c.PersonaName = ini.Get("User Settings", "FallbackPersonaName") ?? "";
        c.AccountId = ini.GetUInt("User Settings", "FallbackAccountId", 0);
        c.ClientInstanceId = ini.Get("User Settings", "ClientInstanceId") ?? "";
        if (ini.Last("Network Settings", "ServerUrl", "SkyNetServerUrl") is { } su && su.Trim().Length > 0) c.ServerUrl = su.Trim();
        if (ini.Last("Network Settings", "UseActiveWebUser", "SkyNetUseActiveWebUser") is { } uw && bool.TryParse(uw, out var uwb)) c.UseActiveWebUser = uwb;

        if (server.Length > 0) c.ServerUrl = server;
        if (account.Length > 0 && uint.TryParse(account, out var ac)) c.AccountId = ac;
        if (persona.Length > 0) c.PersonaName = persona;
        if (instance.Length > 0) c.ClientInstanceId = instance;
        if (c.ClientInstanceId.Length == 0) c.ClientInstanceId = "hook" + Guid.NewGuid().ToString("N").Substring(0, 24);

        c.Role = ResolveRole(role, commandLine);
        c.LogSuffix = SanitiseSuffix(logSuffix.Length > 0 ? logSuffix : Environment.GetEnvironmentVariable("SKYNET_LOG_SUFFIX") ?? "");
        return c;
    }

    /// <summary>
    /// Role: explicit value (the launcher passes it through the injection arguments) else env SKYNET_PROCESS_ROLE, both mapped like
    /// steam_api APIClient.GetProcessRole (dedicated|server = dedicated, anything else = client); only when neither is set, -dedicated on the command line.
    /// </summary>
    public static string ResolveRole(string explicitRole, string commandLine)
    {
        var r = explicitRole;
        if (string.IsNullOrWhiteSpace(r)) r = Environment.GetEnvironmentVariable("SKYNET_PROCESS_ROLE") ?? "";
        if (!string.IsNullOrWhiteSpace(r))
            return string.Equals(r.Trim(), "dedicated", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Trim(), "server", StringComparison.OrdinalIgnoreCase) ? "dedicated" : "client";
        return commandLine.IndexOf("-dedicated", StringComparison.OrdinalIgnoreCase) >= 0 ? "dedicated" : "client";
    }

    /// <summary>Same rule as steam_api\Helpers\Log.cs: invalid file name characters become '_'.</summary>
    public static string SanitiseSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return "";
        foreach (var invalid in Path.GetInvalidFileNameChars()) suffix = suffix.Replace(invalid, '_');
        return suffix;
    }

    /// <summary>steam_api.log or steam_api.&lt;suffix&gt;.log (Log.Initialize), and the hits table next to it.</summary>
    public string LogFileName => LogSuffix.Length > 0 ? "steam_api." + LogSuffix + ".log" : "steam_api.log";
    /// <summary>STOP / stages / result files carry the log suffix too, so a client and several dedicated servers can share one folder (the game's SKYNET folder).</summary>
    public string StopFileName => LogSuffix.Length > 0 ? "STOP." + LogSuffix : "STOP";
    public string StagesFileName => LogSuffix.Length > 0 ? "stages." + LogSuffix + ".json" : "stages.json";
    public string ResultFileName => LogSuffix.Length > 0 ? "result." + LogSuffix + ".json" : "result.json";
    public string HitsFileName => LogSuffix.Length > 0 ? "steam_api." + LogSuffix + ".hits.tsv" : "steam_api.hits.tsv";

    public override string ToString() =>
        "Role=" + Role + " ini=" + IniPath + (IniFound ? "" : " (NOT FOUND, defaults)") + " ClientInstanceId=" + ClientInstanceId + " AppId=" + AppId +
        (CompatibilityAppId != 0 ? " CompatibilityAppId=" + CompatibilityAppId : "") + " ReportedAppId=" + ReportedAppId + " lang=" + Language +
        " account=" + AccountId + " persona=" + PersonaName + " server=" + ServerUrl + " logSuffix=" + LogSuffix;
}
