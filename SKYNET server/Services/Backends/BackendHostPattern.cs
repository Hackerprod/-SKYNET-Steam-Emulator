using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Backends;

/// <summary>Host patterns of <c>backend.json</c>: an exact name, or <c>*.suffix</c> for any name with at least one more label. Case-insensitive, no ports.</summary>
public static partial class BackendHostPattern
{
    [GeneratedRegex(@"^(\*\.)?[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$")]
    private static partial Regex Grammar();

    public static string Normalize(string host)
    {
        return host.Trim().TrimEnd('.').ToLowerInvariant();
    }

    public static bool IsValid(string pattern)
    {
        return pattern.Length is > 0 and <= 253 && Grammar().IsMatch(pattern) && (!pattern.StartsWith("*.", StringComparison.Ordinal) || pattern.Length > 2);
    }

    public static bool Matches(string pattern, string host)
    {
        pattern = Normalize(pattern);
        host = Normalize(host);
        if (!pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            return pattern == host;
        }

        var suffix = pattern[1..];
        return host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal);
    }
}
