using System.Globalization;

namespace SKYNET.Client.Services;

/// <summary>
/// Maps the language of the operating system to the Steam API language name that GetCurrentGameLanguage returns
/// ("english", "spanish", "latam", "schinese"...). It is the default of every game added to the launcher; the game's
/// own setting overrides it.
/// </summary>
public static class SteamLanguage
{
    public static string FromSystem()
    {
        try { return FromCulture(CultureInfo.CurrentUICulture); }
        catch { return "english"; }
    }

    public static string FromCulture(CultureInfo culture)
    {
        var name = culture.Name;   // "es-MX", "zh-Hans-CN", "pt-BR"
        var two = culture.TwoLetterISOLanguageName;

        switch (two)
        {
            case "es":
                // Latin American Spanish has its own Steam language; Spain (and the neutral culture) is "spanish".
                return name.Length > 2 && !name.EndsWith("-ES", System.StringComparison.OrdinalIgnoreCase) ? "latam" : "spanish";
            case "pt": return name.EndsWith("-BR", System.StringComparison.OrdinalIgnoreCase) ? "brazilian" : "portuguese";
            case "zh":
                return name.IndexOf("Hant", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                       name.EndsWith("-TW", System.StringComparison.OrdinalIgnoreCase) ||
                       name.EndsWith("-HK", System.StringComparison.OrdinalIgnoreCase) ||
                       name.EndsWith("-MO", System.StringComparison.OrdinalIgnoreCase) ? "tchinese" : "schinese";
            case "ko": return "koreana";
            case "nb": case "nn": case "no": return "norwegian";
            case "ar": return "arabic";
            case "bg": return "bulgarian";
            case "cs": return "czech";
            case "da": return "danish";
            case "nl": return "dutch";
            case "fi": return "finnish";
            case "fr": return "french";
            case "de": return "german";
            case "el": return "greek";
            case "hu": return "hungarian";
            case "id": return "indonesian";
            case "it": return "italian";
            case "ja": return "japanese";
            case "pl": return "polish";
            case "ro": return "romanian";
            case "ru": return "russian";
            case "sv": return "swedish";
            case "th": return "thai";
            case "tr": return "turkish";
            case "uk": return "ukrainian";
            case "vi": return "vietnamese";
            default: return "english";
        }
    }
}
