namespace SKYNET.Client.Services;

/// <summary>
/// The string tables of <see cref="Loc"/>: plain dictionaries in code, English is the neutral source and always complete, Spanish may lack keys
/// (they fall back to English). Keys are semantic ("Area.Item"), values keep {0}-style placeholders. Placeholder sets and plural pairs
/// (".one"/".other") must match between the two (--verify-i18n). Nothing is translated yet: only the infrastructure key below exists.
/// </summary>
internal static class LocStrings
{
    internal static readonly IReadOnlyDictionary<string, string> En = new Dictionary<string, string>
    {
        ["Loc.NativeName"] = "English",
    };

    internal static readonly IReadOnlyDictionary<string, string> Es = new Dictionary<string, string>
    {
        ["Loc.NativeName"] = "Espa\u00f1ol",
    };
}
