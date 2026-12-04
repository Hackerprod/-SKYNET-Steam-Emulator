using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Workshop;

/// <summary>
/// The one place that turns third-party or typed text into text the game can show: valid code points only, no control or
/// bidirectional/format characters, limits counted in UTF-8 BYTES (the game's buffers are bytes) and cut on a code-point boundary.
/// HTML is never interpreted anywhere: the pages encode, nothing uses Html.Raw.
/// </summary>
public static class WorkshopMetaText
{
    public const int TitleBytes = 128;
    public const int DescriptionBytes = 7999;
    public const int TagsBytes = 1024;
    public const int MaxTags = 8;
    public const int MaxTagChars = 64;

    // Input is cut before any pattern runs, so a 1 MB hostile field costs a bounded amount of work.
    private const int MaxInputChars = 64 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex UrlPair = new(@"\[url=([^\]\r\n]{1,500})\]([^\[]{0,2000}?)\[/url\]", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex UrlBare = new(@"\[url\]([^\[\r\n]{1,500})\[/url\]", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex Dropped = new(@"\[(img|previewyoutube)(?:=[^\]\r\n]{0,500})?\][^\[]{0,1000}?\[/\1\]", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex Bullet = new(@"\[\*\]", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex Rule = new(@"\[hr\]", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex KnownTag = new(
        @"\[/?(?:h[1-3]|b|i|u|strike|spoiler|noparse|quote|code|list|olist|table|tr|td|th|url|img|previewyoutube)(?:=[^\]\r\n]{0,500})?\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex ManyBlankLines = new(@"\n{4,}", RegexOptions.Compiled, RegexTimeout);

    /// <summary>
    /// Clean text, limited to <paramref name="maxBytes"/> UTF-8 bytes. Single line: every control character goes (a title has no
    /// line breaks); multiline keeps \n and \t, turns \r\n and lone \r into \n and collapses long runs of blank lines.
    /// <paramref name="stripBBCode"/> is for Steam descriptions only: the game shows plain text.
    /// </summary>
    public static string Sanitize(string? text, int maxBytes, bool multiline, bool stripBBCode = false)
    {
        if (string.IsNullOrEmpty(text) || maxBytes <= 0)
        {
            return string.Empty;
        }

        if (text.Length > MaxInputChars)
        {
            text = text[..MaxInputChars];
        }

        text = FixSurrogates(text);
        if (stripBBCode)
        {
            text = StripBBCode(text);
        }

        if (multiline)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxBytes));
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsDropped(rune, multiline))
            {
                continue;
            }

            builder.Append(rune.ToString());
        }

        var clean = builder.ToString();
        if (multiline)
        {
            try { clean = ManyBlankLines.Replace(clean, "\n\n\n"); }
            catch (RegexMatchTimeoutException) { /* keep the text as it is */ }
        }

        return CutUtf8(clean.Trim(), maxBytes).Trim();
    }

    /// <summary>Steam tags: at most 8, each at most 64 characters, no comma or control character, de-duplicated; the joined text fits 1024 bytes.</summary>
    public static string SanitizeTags(IEnumerable<string?> tags)
    {
        var kept = new List<string>();
        foreach (var raw in tags)
        {
            var tag = Sanitize(raw, MaxTagChars * 4, false).Replace(",", string.Empty).Trim();
            if (tag.Length > MaxTagChars)
            {
                tag = CutChars(tag, MaxTagChars);
            }

            if (tag.Length == 0 || kept.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            kept.Add(tag);
            if (kept.Count >= MaxTags)
            {
                break;
            }
        }

        return CutUtf8(string.Join(",", kept), TagsBytes).TrimEnd(',');
    }

    /// <summary>Longest prefix of at most <paramref name="maxBytes"/> UTF-8 bytes that ends on a code-point boundary.</summary>
    public static string CutUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var used = 0;
        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (used + size > maxBytes)
            {
                break;
            }

            used += size;
            end += rune.Utf16SequenceLength;
        }

        return text[..end];
    }

    private static string CutChars(string text, int maxChars)
    {
        var end = 0;
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count >= maxChars)
            {
                break;
            }

            count++;
            end += rune.Utf16SequenceLength;
        }

        return text[..end];
    }

    /// <summary>Lone surrogates become U+FFFD (a pair stays intact).</summary>
    public static string FixSurrogates(string text)
    {
        var needs = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                needs = true;
                break;
            }
        }

        if (!needs)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c).Append(text[i + 1]);
                i++;
            }
            else
            {
                builder.Append(char.IsSurrogate(c) ? '�' : c);
            }
        }

        return builder.ToString();
    }

    public static string StripBBCode(string text)
    {
        try
        {
            text = UrlPair.Replace(text, m =>
                m.Groups[1].Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || m.Groups[1].Value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? m.Groups[2].Value + " (" + m.Groups[1].Value + ")"
                    : m.Groups[2].Value);
            text = UrlBare.Replace(text, "$1");
            text = Dropped.Replace(text, string.Empty);
            text = Rule.Replace(text, "\n");
            text = Bullet.Replace(text, "- ");
            return KnownTag.Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private static bool IsDropped(Rune rune, bool multiline)
    {
        var v = rune.Value;
        if (v == '\n' || v == '\t')
        {
            return !multiline;
        }

        if (v < 0x20 || v == 0x7F || (v >= 0x80 && v <= 0x9F))
        {
            return true; // C0, DEL, C1 (incl. U+0085)
        }

        return v == 0x2028 || v == 0x2029 || v == 0x061C || // U+061C Arabic letter mark (bidi format character)
              
               (v >= 0x200B && v <= 0x200F) ||   // zero-width space/joiners, LRM, RLM
               (v >= 0x202A && v <= 0x202E) ||   // embeddings and overrides
               (v >= 0x2066 && v <= 0x2069) ||   // isolates
               v == 0xFEFF ||
               (v >= 0xE0000 && v <= 0xE007F); // tag characters
    }

    /// <summary>Compares two texts for the "did the admin change it" rule: CRLF/LF and surrounding blanks do not count.</summary>
    public static string NormalizeForCompare(string? text) =>
        (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    /// <summary>"Workshop item 123": the placeholder a row has until a real title arrives (digits only after the prefix).</summary>
    public static bool IsPlaceholderTitle(string? title)
    {
        const string prefix = "Workshop item ";
        if (string.IsNullOrEmpty(title) || !title.StartsWith(prefix, StringComparison.Ordinal) || title.Length == prefix.Length)
        {
            return false;
        }

        for (var i = prefix.Length; i < title.Length; i++)
        {
            if (title[i] < '0' || title[i] > '9')
            {
                return false;
            }
        }

        return true;
    }
}
