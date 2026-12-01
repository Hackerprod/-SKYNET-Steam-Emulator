namespace SKYNET.Hook;

/// <summary>
/// Host name patterns of the relay filter ([Capture] Hosts): an exact name, or <c>*.suffix</c> for any name with at least one more label. Case-insensitive, a trailing dot is ignored.
/// The same rules the server applies when it claims a relayed TLS connection by its server name.
/// </summary>
internal static class HostPatterns
{
    public static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    /// <summary>The patterns of a comma, semicolon or space separated list, normalized; empty entries are dropped.</summary>
    public static string[] Parse(string? list)
    {
        var result = new System.Collections.Generic.List<string>();
        foreach (var part in (list ?? "").Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Normalize(part);
            if (p.Length > 0 && !result.Contains(p)) result.Add(p);
        }
        return result.ToArray();
    }

    public static bool Matches(string pattern, string host)
    {
        pattern = Normalize(pattern);
        host = Normalize(host);
        if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return pattern == host;
        var suffix = pattern.Substring(1);
        return host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal);
    }

    public static bool Any(string[] patterns, string host)
    {
        foreach (var p in patterns) if (Matches(p, host)) return true;
        return false;
    }
}
