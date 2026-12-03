using System.Globalization;
using System.Text;

namespace SKYNET_server.Services.Workshop;

/// <summary>Path and file-name rules for package entries. Same rules for folder, zip and steamcmd sources.</summary>
public static class WorkshopPathRules
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".lua", ".txt", ".md", ".json" };

    // A dotfile (".gitignore") is allowed, unless what follows the dot is an executable/script/archive extension (".exe").
    private static readonly HashSet<string> ExecutableLike = new(StringComparer.OrdinalIgnoreCase)
    {
        "exe", "dll", "bat", "cmd", "com", "ps1", "psm1", "vbs", "vbe", "js", "jse", "wsf", "wsh", "lnk", "scr", "msi", "msp",
        "vpk", "cpl", "hta", "jar", "pif", "reg", "sys", "drv", "ocx", "url", "scf", "sh", "py", "so", "dylib", "html", "htm", "svg", "css"
    };

    private static readonly System.Text.RegularExpressions.Regex ShortNameAlias = new("~[0-9]", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly string[] Reserved = BuildReserved();

    private static string[] BuildReserved()
    {
        var names = new List<string> { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$" };
        for (var i = 0; i <= 9; i++)
        {
            names.Add("COM" + i);
            names.Add("LPT" + i);
        }
        foreach (var sup in new[] { "¹", "²", "³" })
        {
            names.Add("COM" + sup);
            names.Add("LPT" + sup);
        }

        return names.ToArray();
    }

    /// <summary>
    /// Validates and normalises one relative entry path (separator '/'). Returns the NFC form. Throws a
    /// <see cref="WorkshopImportException"/> naming the rule that was broken.
    /// </summary>
    public static string NormalizeRelativePath(string raw, bool isDirectory)
    {
        if (string.IsNullOrEmpty(raw))
        {
            throw new WorkshopImportException("empty entry name");
        }

        string normalized;
        try
        {
            normalized = raw.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            throw new WorkshopImportException($"invalid Unicode in entry name '{Printable(raw)}'");
        }

        if (isDirectory)
        {
            normalized = normalized.TrimEnd('/');
            if (normalized.Length == 0)
            {
                throw new WorkshopImportException("absolute or empty entry name");
            }
        }

        foreach (var c in normalized)
        {
            if (c == '\\')
            {
                throw new WorkshopImportException($"backslash in entry name '{Printable(normalized)}'");
            }

            if (c == ':')
            {
                throw new WorkshopImportException($"':' (drive letter or stream) in entry name '{Printable(normalized)}'");
            }

            if (c < 0x20 || c == 0x7F || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*')
            {
                throw new WorkshopImportException($"illegal character in entry name '{Printable(normalized)}'");
            }

            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.Control || category == UnicodeCategory.OtherNotAssigned ||
                category == UnicodeCategory.PrivateUse || (c >= '‪' && c <= '‮') || (c >= '⁦' && c <= '⁩') ||
                c == '‎' || c == '‏' || c == '﻿')
            {
                throw new WorkshopImportException($"control or invisible character in entry name '{Printable(normalized)}'");
            }
        }

        if (normalized[0] == '/')
        {
            throw new WorkshopImportException($"absolute entry name '{Printable(normalized)}'");
        }

        foreach (var segment in normalized.Split('/'))
        {
            ValidateSegment(segment, normalized);
        }

        return normalized;
    }

    private static void ValidateSegment(string segment, string whole)
    {
        if (segment.Length == 0)
        {
            throw new WorkshopImportException($"empty path segment in '{Printable(whole)}'");
        }

        if (segment == "." || segment == "..")
        {
            throw new WorkshopImportException($"'{segment}' path segment in '{Printable(whole)}' (zip-slip)");
        }

        if (ShortNameAlias.IsMatch(segment))
        {
            throw new WorkshopImportException($"8.3 short-name alias ('~<digit>') in '{Printable(whole)}'");
        }

        var last = segment[^1];
        if (last == '.' || last == ' ')
        {
            throw new WorkshopImportException($"segment ends with a dot or a space in '{Printable(whole)}'");
        }

        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        foreach (var reserved in Reserved)
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkshopImportException($"reserved device name '{reserved}' in '{Printable(whole)}'");
            }
        }
    }

    /// <summary>Allowlist of file kinds: lua txt md json, files without extension (LICENSE) and dotfiles (.gitignore).</summary>
    public static void RequireAllowedFile(string normalizedPath)
    {
        var name = normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..];
        if (name.StartsWith('.') && name.IndexOf('.', 1) < 0)
        {
            if (ExecutableLike.Contains(name[1..]))
            {
                throw new WorkshopImportException($"file type not allowed: '{Printable(normalizedPath)}'");
            }

            return;
        }

        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return;
        }

        if (!AllowedExtensions.Contains(name[dot..]))
        {
            throw new WorkshopImportException($"file type not allowed: '{Printable(normalizedPath)}'");
        }
    }

    /// <summary>True when <see cref="RequireAllowedFile"/> accepts the path (the "file type not allowed" class only).</summary>
    public static bool IsAllowedFile(string normalizedPath)
    {
        try
        {
            RequireAllowedFile(normalizedPath);
            return true;
        }
        catch (WorkshopImportException)
        {
            return false;
        }
    }

    public static string Printable(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value.Length > 120 ? value[..120] : value)
        {
            builder.Append(c < 0x20 || c == 0x7F ? '?' : c);
        }

        return builder.ToString();
    }
}
