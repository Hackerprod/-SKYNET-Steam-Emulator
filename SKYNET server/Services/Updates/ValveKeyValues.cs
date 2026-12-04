using System.Globalization;
using System.Text;

namespace SKYNET_server.Services.Updates;

/// <summary>One node of Valve's text key-values format: a string value or a block of children (keys are case-insensitive, the last duplicate wins).</summary>
public sealed class KvNode
{
    public string? Value { get; set; }
    public Dictionary<string, KvNode>? Children { get; set; }

    public KvNode? Child(string key) => Children != null && Children.TryGetValue(key, out var node) ? node : null;

    public KvNode? Path(params string[] keys)
    {
        var node = this;
        foreach (var key in keys)
        {
            node = node?.Child(key);
        }

        return node;
    }

    public string? Str(params string[] keys) => Path(keys)?.Value;

    public bool TryULong(out ulong value, params string[] keys)
    {
        value = 0;
        var text = Str(keys);
        return text != null && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>The first block named <paramref name="key"/> at any depth (breadth first, so the shallowest wins).</summary>
    public KvNode? Find(string key)
    {
        var queue = new Queue<KvNode>();
        queue.Enqueue(this);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node.Children == null)
            {
                continue;
            }

            if (node.Children.TryGetValue(key, out var hit) && hit.Children != null)
            {
                return hit;
            }

            foreach (var child in node.Children.Values)
            {
                queue.Enqueue(child);
            }
        }

        return null;
    }
}

/// <summary>
/// Tolerant reader for Valve text key-values (appmanifest .acf, steamcmd <c>app_info_print</c>). Text before the first top-level
/// block (steamcmd prints banners and an "AppID : ..." line) and after its closing brace is ignored. Bounded in size, depth and
/// node count; malformed input gives "no result", never an exception.
/// </summary>
public static class ValveKeyValues
{
    public const int MaxChars = 4 * 1024 * 1024;
    private const int MaxDepth = 32;
    private const int MaxNodes = 200_000;

    public static bool TryParse(string? text, out string rootKey, out KvNode root)
    {
        rootKey = string.Empty;
        root = new KvNode();
        if (string.IsNullOrEmpty(text) || text.Length > MaxChars)
        {
            return false;
        }

        var start = FindStart(text, out var key);
        if (start < 0)
        {
            return false;
        }

        var position = start;
        var nodes = 0;
        if (!ReadBlock(text, ref position, root, 1, ref nodes))
        {
            return false;
        }

        rootKey = key;
        return true;
    }

    // The first line that is only a quoted key and is followed (next non-blank line) by "{". Returns the index just after that "{".
    private static int FindStart(string text, out string key)
    {
        key = string.Empty;
        var index = 0;
        while (index < text.Length)
        {
            var end = text.IndexOf('\n', index);
            if (end < 0)
            {
                end = text.Length;
            }

            var line = text.AsSpan(index, end - index).Trim();
            if (line.Length >= 2 && line[0] == '"' && line[^1] == '"' && line[1..^1].IndexOf('"') < 0)
            {
                var next = end + 1;
                while (next < text.Length)
                {
                    var nextEnd = text.IndexOf('\n', next);
                    if (nextEnd < 0)
                    {
                        nextEnd = text.Length;
                    }

                    var following = text.AsSpan(next, nextEnd - next).Trim();
                    if (following.Length == 0)
                    {
                        next = nextEnd + 1;
                        continue;
                    }

                    if (following.Length == 1 && following[0] == '{')
                    {
                        key = line[1..^1].ToString();
                        return next + text.AsSpan(next, nextEnd - next).IndexOf('{') + 1;
                    }

                    break;
                }
            }

            index = end + 1;
        }

        return -1;
    }

    // Reads children until the matching "}". The cursor is just after the opening brace.
    private static bool ReadBlock(string text, ref int i, KvNode into, int depth, ref int nodes)
    {
        if (depth > MaxDepth)
        {
            return false;
        }

        into.Children ??= new Dictionary<string, KvNode>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var token = Next(text, ref i, out var kind);
            if (kind == TokenKind.End)
            {
                return false; // unterminated
            }

            if (kind == TokenKind.Close)
            {
                return true;
            }

            if (kind != TokenKind.Text || ++nodes > MaxNodes)
            {
                return false;
            }

            var key = token;
            var second = Next(text, ref i, out var secondKind);
            var node = new KvNode();
            if (secondKind == TokenKind.Text)
            {
                node.Value = second;
            }
            else if (secondKind == TokenKind.Open)
            {
                if (!ReadBlock(text, ref i, node, depth + 1, ref nodes))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            into.Children[key] = node;
        }
    }

    private enum TokenKind { Text, Open, Close, End }

    private static string Next(string text, ref int i, out TokenKind kind)
    {
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }
            }
            else if (c == '{')
            {
                i++;
                kind = TokenKind.Open;
                return string.Empty;
            }
            else if (c == '}')
            {
                i++;
                kind = TokenKind.Close;
                return string.Empty;
            }
            else if (c == '"')
            {
                var builder = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                        builder.Append(text[i] switch { 'n' => '\n', 't' => '\t', _ => text[i] });
                    }
                    else
                    {
                        builder.Append(text[i]);
                    }

                    i++;
                }

                if (i >= text.Length)
                {
                    kind = TokenKind.End;
                    return string.Empty;
                }

                i++;
                kind = TokenKind.Text;
                return builder.ToString();
            }
            else
            {
                i++; // stray character outside quotes: skipped
            }
        }

        kind = TokenKind.End;
        return string.Empty;
    }
}
