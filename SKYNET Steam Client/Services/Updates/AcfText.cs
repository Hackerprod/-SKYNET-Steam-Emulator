using System.Text;

namespace SKYNET.Client.Services.Updates;

/// <summary>One key of a Valve text key-values file with the positions it occupies, so a value can be replaced or a block removed without rewriting the rest.</summary>
internal sealed class AcfNode
{
    public string Key = "";
    public int KeyStart;
    /// <summary>Position just after the closing quote of the value, or after the closing brace of a block.</summary>
    public int End;
    public string? Value;
    /// <summary>Text between the quotes of the value (its position), for a leaf.</summary>
    public int ValueStart, ValueEnd;
    public List<AcfNode>? Children;

    public bool IsBlock => Children != null;

    public AcfNode? Child(string key)
    {
        if (Children == null) return null;
        for (var i = Children.Count - 1; i >= 0; i--)
            if (string.Equals(Children[i].Key, key, StringComparison.OrdinalIgnoreCase)) return Children[i];
        return null;
    }
}

/// <summary>
/// Reader for Valve's text key-values format that keeps character positions (a state file is patched in place, not re-serialised, so
/// everything outside the edited values stays byte for byte). The text is read as Latin-1 by the caller, so a byte is a character.
/// Quoted keys and values, <c>{ }</c> and <c>//</c> comments only; anything else is a parse failure, never a guess.
/// </summary>
internal static class AcfText
{
    private const int MaxDepth = 8;
    private const int MaxNodes = 4000;

    public static bool TryParse(string text, out AcfNode? root)
    {
        root = null;
        try
        {
            var pos = 0;
            var nodes = 0;
            if (!ReadToken(text, ref pos, out var kind, out var key, out var ks, out _, out _) || kind != 'q') return false;
            var top = new AcfNode { Key = key, KeyStart = ks };
            if (!ReadToken(text, ref pos, out kind, out _, out _, out _, out _) || kind != '{') return false;
            if (!ReadBlock(text, ref pos, top, 1, ref nodes)) return false;
            top.End = pos;
            if (SkipSpace(text, ref pos)) return false; // nothing may follow the closing brace
            root = top;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool ReadBlock(string text, ref int pos, AcfNode parent, int depth, ref int nodes)
    {
        if (depth > MaxDepth) return false;
        parent.Children = new List<AcfNode>();
        while (true)
        {
            if (!ReadToken(text, ref pos, out var kind, out var key, out var ks, out _, out _)) return false;
            if (kind == '}') return true;
            if (kind != 'q' || ++nodes > MaxNodes) return false;
            var node = new AcfNode { Key = key, KeyStart = ks };
            var save = pos;
            if (!ReadToken(text, ref pos, out kind, out var val, out var vs, out var ve, out var end)) return false;
            if (kind == '{')
            {
                if (!ReadBlock(text, ref pos, node, depth + 1, ref nodes)) return false;
                node.End = pos;
            }
            else if (kind == 'q')
            {
                node.Value = val; node.ValueStart = vs + 1; node.ValueEnd = ve - 1; node.End = end;
            }
            else return false;
            parent.Children.Add(node);
        }
    }

    // kind: 'q' quoted string, '{', '}'. start/end are the positions of the quotes (end is after the closing quote).
    private static bool ReadToken(string text, ref int pos, out char kind, out string value, out int start, out int valueEnd, out int end)
    {
        kind = ' '; value = ""; start = 0; valueEnd = 0; end = 0;
        if (!SkipSpace(text, ref pos)) return false;
        var c = text[pos];
        if (c == '{' || c == '}') { kind = c; start = pos; pos++; end = pos; valueEnd = pos; return true; }
        if (c != '"') return false;
        start = pos;
        var sb = new StringBuilder();
        pos++;
        while (pos < text.Length)
        {
            var ch = text[pos];
            if (ch == '\\' && pos + 1 < text.Length)
            {
                var n = text[pos + 1];
                sb.Append(n == 'n' ? '\n' : n == 't' ? '\t' : n);
                pos += 2;
                continue;
            }
            if (ch == '"')
            {
                pos++;
                kind = 'q'; value = sb.ToString(); valueEnd = pos; end = pos;
                return true;
            }
            if (ch == '\n' || ch == '\r') return false;
            sb.Append(ch);
            pos++;
        }
        return false;
    }

    // Skips blanks and // comments; false at the end of the text.
    private static bool SkipSpace(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            var c = text[pos];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { pos++; continue; }
            if (c == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
            {
                while (pos < text.Length && text[pos] != '\n') pos++;
                continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>Every leaf of the tree as lower-case path -> value; blocks appear as path -> "{}". Used to prove only the allowed values differ.</summary>
    public static void Flatten(AcfNode node, string prefix, Dictionary<string, string> into)
    {
        if (node.Children == null) return;
        foreach (var c in node.Children)
        {
            var path = prefix + c.Key.ToLowerInvariant();
            if (c.IsBlock) { into[path] = "{}"; Flatten(c, path + "/", into); }
            else into[path] = c.Value ?? "";
        }
    }

    /// <summary>True when the file's <c>installdir</c> names this folder (read from a state file of at most a few KiB).</summary>
    public static bool InstallDirIs(string acfPath, string folderName)
    {
        try
        {
            var bytes = File.ReadAllBytes(acfPath);
            var text = Encoding.GetEncoding(28591).GetString(bytes);
            if (text.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal)) text = text.Substring(3); // a BOM file is recognised here and refused with its own message when patched
            if (!TryParse(text, out var root) || root == null) return false;
            var dir = root.Child("installdir")?.Value;
            if (dir == null) return false;
            // the file is UTF-8: compare as bytes so a name with non-ASCII letters matches too
            var asUtf8 = Encoding.UTF8.GetString(Encoding.GetEncoding(28591).GetBytes(dir));
            return string.Equals(asUtf8, folderName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }
}
