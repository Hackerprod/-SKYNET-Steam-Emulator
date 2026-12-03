using System.Text.RegularExpressions;

namespace SKYNET_server.Services;

/// <summary>Input rules of the first-run wizard. They apply only there; the regular registration and the admin pages keep accepting any non-empty password.</summary>
public static class SetupRules
{
    public const int MinPasswordLength = 10;
    public const int MaxPasswordLength = 128;
    public const int MinUsernameLength = 3;
    public const int MaxUsernameLength = 32;

    private static readonly Regex UsernamePattern = new("^[A-Za-z0-9._-]{3,32}$", RegexOptions.CultureInvariant);

    // Compared against the trimmed, lower-cased password. Entries shorter than the minimum are pointless, except "steam2026": the
    // old default, which must still be refused when padded with spaces to reach the minimum.
    private static readonly HashSet<string> DeniedPasswords = new(StringComparer.Ordinal)
    {
        "steam2026", "password123", "passw0rd123", "1234567890", "0123456789", "qwertyuiop", "qwerty12345", "1q2w3e4r5t", "abcdefghij",
        "letmein123", "changeme123", "administrator", "adminadmin", "admin12345", "skynet2026", "skynetemu1", "iloveyou12", "welcome123"
    };

    /// <summary>The text without invisible characters: control, format (zero-width, BOM), spaces and line/paragraph separators.</summary>
    internal static string VisibleCharacters(string value) => new(value.Where(c =>
    {
        var category = char.GetUnicodeCategory(c);
        return category is not (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.SpaceSeparator
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);
    }).ToArray());

    /// <summary>Null when the (already trimmed) username is acceptable, otherwise the message to show.</summary>
    public static string? ValidateUsername(string? username)
    {
        var value = (username ?? string.Empty).Trim();
        if (value.Length < MinUsernameLength || value.Length > MaxUsernameLength)
        {
            return $"Use {MinUsernameLength} to {MaxUsernameLength} characters for the username.";
        }

        return UsernamePattern.IsMatch(value) ? null : "The username can only contain letters, digits, dot, underscore and dash.";
    }

    /// <summary>Null when the password is acceptable, otherwise the message to show. No composition rules; only length, not the username, and not a well-known password.</summary>
    public static string? ValidatePassword(string? password, string? username)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
        {
            return $"Use at least {MinPasswordLength} characters for the password.";
        }

        if (password.Length > MaxPasswordLength)
        {
            return $"Use at most {MaxPasswordLength} characters for the password.";
        }

        var visible = VisibleCharacters(password);
        if (visible.Length == 0)
        {
            return "The password needs at least one visible character.";
        }

        if (string.Equals(visible, VisibleCharacters(username ?? string.Empty), StringComparison.OrdinalIgnoreCase) || string.Equals(password.Trim(), (username ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return "The password cannot be the same as the username.";
        }

        if (DeniedPasswords.Contains(visible.ToLowerInvariant()))
        {
            return "That password is too common. Choose another one.";
        }

        return null;
    }
}
