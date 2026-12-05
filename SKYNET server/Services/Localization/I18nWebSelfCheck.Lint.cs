using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Localization;

/// <summary>
/// Source checks of `--verify-i18n-web` for the translated pages: English text left in a Razor page or its scripts, and the service
/// messages that pages translate at display. Needs the source tree (skipped from a publish folder).
/// </summary>
public static partial class I18nWebSelfCheck
{
    // Pages and scripts whose text is translated: every page with visible text (the pages without any, such as the redirect-only ones, are not in the list).
    private static readonly string[] LintPages =
    {
        "Auth/Login.cshtml", "Auth/Register.cshtml", "Setup/Index.cshtml", "Index.cshtml", "Users/Index.cshtml", "Users/Profile.cshtml",
        "Friends/Index.cshtml", "Games/Index.cshtml", "Achievements/Index.cshtml", "Privacy.cshtml", "Error.cshtml",
        "Shared/_LangMenu.cshtml", "Shared/_StatusToast.cshtml",
        "Admin/Index.cshtml", "Admin/_Coordinators.cshtml", "Admin/GcConsole.cshtml", "Backends/Index.cshtml", "Backends/View.cshtml", "Captures/Index.cshtml", "Captures/View.cshtml", "Shared/_Layout.cshtml", "Admin/Dota.cshtml", "Admin/Dota/_Installation.cshtml", "Admin/Dota/_Version.cshtml", "Admin/Dota/_Items.cshtml", "Admin/Dota/_Updates.cshtml",
        "Admin/Dota/_ContentIndex.cshtml", "Admin/Dota/_Workshop.cshtml", "Admin/Workshop.cshtml", "Admin/_WorkshopImportFields.cshtml"
    };

    private static readonly string[] LintScripts = { "setup-wizard.js", "FriendActions.js", "BackendsCommon.js", "CaptureDelete.js", "site.js", "CallHelper.js" };

    // Names and technical words that are the same in every language.
    private static readonly HashSet<string> NeverTranslated = new(StringComparer.OrdinalIgnoreCase)
    {
        "SKYNET", "SKYNETEMU", "Steam", "SteamID", "AccountID", "AppID", "steamcmd", "Dota", "Workshop", "Steamworks", "johndoe", "admin", "setup-code", "txt", "http", "ABCD", "exe", "inf", "insecure"
    };

    // Statements that put text in front of a person. The i18n-ignore marker is not honoured on a line that has one.
    private static readonly Regex JsSink = new(
        @"showToast\(|showConfirm\(|\.textContent\s*=|\.innerHTML\s*=|\.title\s*=|\.placeholder\s*=|setAttribute\(\s*['""](aria-label|title|placeholder)['""]|setError\(|announce\(|setBusy\(|createTextNode\(|\bmessage\s*:|\btext\s*:|\balert\(|\bconfirm\(",
        RegexOptions.CultureInvariant);

    private static readonly Regex JsLiteral = new(@"'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant);

    // A literal that reads like English for a person: a capitalised word or sentence, or several plain words.
    private static readonly Regex Wordy = new(@"^\s*([A-Z][a-z]+(\s+[A-Za-z']+)*|[A-Za-z']+(\s+[A-Za-z']+)+)[.!?…:]*\s*$", RegexOptions.CultureInvariant);

    private static void Lint(Action<bool, string> check)
    {
        var root = FindSourceRoot();
        if (root == null)
        {
            check(true, "lint: SKIPPED (source tree not found next to this build)");
            return;
        }

        var problems = new List<string>();
        foreach (var relative in LintPages)
        {
            var path = Path.Combine(root, "Pages", relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                problems.Add($"{relative}: file not found");
                continue;
            }

            problems.AddRange(LintRazor(relative, File.ReadAllText(path)));
        }

        foreach (var script in LintScripts)
        {
            var path = Path.Combine(root, "wwwroot", "js", script);
            problems.AddRange(File.Exists(path) ? LintScript(script, File.ReadAllLines(path)) : new[] { $"{script}: file not found" });
        }

        LintModels_(check, root);
        check(problems.Count == 0, $"lint: no English text left in the translated pages and scripts ({LintPages.Length} pages, {LintScripts.Length} scripts){(problems.Count > 0 ? ": " + string.Join(" | ", problems.Take(60)) : "")}");

        // The linter itself: it must see what it is for, and the opt-out marker must not hide text that reaches a person.
        check(LintRazor("t", "<p class=\"a\">Hello there</p>").Count == 1 && LintRazor("t", "<input placeholder=\"Your name\">").Count == 1 && LintRazor("t", "<p>@L[\"A.B.C\"] SteamID</p>").Count == 0, "lint self-test: Razor text nodes and attributes");
        check(LintRazor("t", "<button onclick=\"showConfirm('Delete item', 'x')\">@L[\"A.B.C\"]</button>").Count >= 1 && LintRazor("t", "<button onclick=\"showConfirm(SN.t('Js.A.B'), SN.t('Js.A.C'))\">@L[\"A.B.C\"]</button>").Count == 0, "lint self-test: text inside an event handler attribute");
        check(LintScript("t", new[] { "showToast('Something broke', 'error');" }).Count == 1
              && LintScript("t", new[] { "showToast('Something broke', 'error'); // i18n-ignore: no" }).Count == 1
              && LintScript("t", new[] { "var h = 'Request'; // i18n-ignore: code name" }).Count == 0
              && LintScript("t", new[] { "var h = 'Request';" }).Count == 1
              && LintScript("t", new[] { "showToast(SN.t('Js.A.B'), 'error');" }).Count == 0, "lint self-test: scripts, and the marker is not honoured on a line that shows text");
    }

    /// <summary>English text nodes and attribute texts left in a Razor page, and English literals in its inline scripts.</summary>
    internal static List<string> LintRazor(string name, string source)
    {
        var problems = new List<string>();
        var text = Regex.Replace(source, @"@\*.*?\*@", " ", RegexOptions.Singleline);

        // Inline scripts: linted as scripts, then removed.
        foreach (Match m in Regex.Matches(text, @"<script\b[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            problems.AddRange(LintScript(name + " <script>", m.Groups[1].Value.Split('\n')));
        }

        text = Regex.Replace(text, @"<script\b[^>]*>.*?</script>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<style\b[^>]*>.*?</style>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"^\s*@(model|using|page|inject|namespace|addTagHelper|layout)\b[^\r\n]*", " ", RegexOptions.Multiline);
        text = StripRazorCode(text);
        text = Regex.Replace(text, @"\}\s*else\s*\{", " ");

        // Event handler attributes (onclick="showConfirm('Delete', ...)") are script: their literals are linted like the scripts.
        foreach (Match m in Regex.Matches(text, @"\bon[a-z]+=""([^""]*)"""))
        {
            problems.AddRange(LintScript(name + " handler", new[] { WebUtilityDecode(m.Groups[1].Value) }));
        }

        foreach (Match m in Regex.Matches(text, @"\b(placeholder|title|aria-label|alt)=""([^""]*)"""))
        {
            if (HasEnglish(m.Groups[2].Value)) problems.Add($"{name}: attribute {m.Groups[1].Value}=\"{m.Groups[2].Value.Trim()}\"");
        }

        var nodes = Regex.Replace(text, @"<[A-Za-z/!][^>]*>", "\n");
        foreach (var node in nodes.Split('\n'))
        {
            // A line of C# inside a code block (a statement or the continuation of one) is not text.
            var trimmed = node.Trim();
            if (Regex.IsMatch(trimmed, @"^(var|string|int|bool|const)\s") || trimmed.StartsWith('?') || trimmed.StartsWith(':') || (trimmed.EndsWith(';') && !node.Contains('&'))) continue;
            var clean = WebUtilityDecode(node).Replace("{", " ").Replace("}", " ");
            if (HasEnglish(clean)) problems.Add($"{name}: text \"{clean.Trim()}\"");
        }

        return problems;
    }

    private static string WebUtilityDecode(string value) => System.Net.WebUtility.HtmlDecode(value);

    private static bool HasEnglish(string value)
    {
        foreach (Match word in Regex.Matches(value, @"[A-Za-z][A-Za-z'-]*"))
        {
            var w = word.Value;
            if (w.Length < 3 || NeverTranslated.Contains(w) || w.All(c => char.IsUpper(c) || c == '-' || c == '\'')) continue;
            return true;
        }

        return false;
    }

    /// <summary>Removes Razor code (blocks, control statements, inline expressions) and leaves the markup.</summary>
    private static string StripRazorCode(string text)
    {
        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c != '@')
            {
                result.Append(c);
                i++;
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '@')
            {
                result.Append('@');
                i += 2;
                continue;
            }

            var rest = text.AsSpan(i + 1);
            if (rest.Length > 0 && rest[0] == '{')
            {
                i = SkipBalanced(text, i + 1, '{', '}');
                continue;
            }

            var keyword = Regex.Match(text.Substring(i + 1, Math.Min(12, text.Length - i - 1)), @"^(if|foreach|for|while|switch|using|lock)\b");
            if (keyword.Success)
            {
                var open = text.IndexOf('(', i + 1 + keyword.Length);
                i = open < 0 ? text.Length : SkipBalanced(text, open, '(', ')');
                continue;
            }

            var section = Regex.Match(text.Substring(i + 1, Math.Min(40, text.Length - i - 1)), @"^section\s+\w+\s*");
            if (section.Success)
            {
                i += 1 + section.Length;
                continue;
            }

            if (rest.Length > 0 && rest[0] == '(')
            {
                i = SkipBalanced(text, i + 1, '(', ')');
                continue;
            }

            // @Identifier.Member(args)[index]...
            var j = i + 1;
            while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == '_' || text[j] == '.')) j++;
            while (j < text.Length && (text[j] == '(' || text[j] == '['))
            {
                j = text[j] == '(' ? SkipBalanced(text, j, '(', ')') : SkipBalanced(text, j, '[', ']');
                while (j < text.Length && (char.IsLetterOrDigit(text[j]) || text[j] == '_' || text[j] == '.')) j++;
            }

            result.Append(' ');
            i = Math.Max(j, i + 1);
        }

        return result.ToString();
    }

    /// <summary>Index just after the bracket that closes the one at <paramref name="start"/> (string literals are skipped).</summary>
    private static int SkipBalanced(string text, int start, char open, char close)
    {
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"' || c == '\'')
            {
                var quote = c;
                i++;
                while (i < text.Length && text[i] != quote)
                {
                    if (text[i] == '\\') i++;
                    i++;
                }

                continue;
            }

            if (c == open) depth++;
            else if (c == close && --depth == 0) return i + 1;
        }

        return text.Length;
    }

    /// <summary>English literals in the lines that show text to a person.</summary>
    internal static List<string> LintScript(string name, IEnumerable<string> lines)
    {
        var problems = new List<string>();
        var number = 0;
        foreach (var raw in lines)
        {
            number++;
            var code = StripLineComment(raw);
            var sink = JsSink.IsMatch(code);
            if (raw.Contains("i18n-ignore", StringComparison.Ordinal) && !sink) continue;
            code = Regex.Replace(code, @"SN\.t\(\s*(['""])[^'""]*\1", "SN.t(");
            foreach (Match literal in JsLiteral.Matches(code))
            {
                var value = literal.Groups[1].Success ? literal.Groups[1].Value : literal.Groups[2].Value;
                if (value == "use strict" || value.StartsWith("Js.", StringComparison.Ordinal) || !Wordy.IsMatch(value) || !HasEnglish(value)) continue;
                problems.Add($"{name}:{number} \"{value.Trim()}\"");
            }
        }

        return problems;
    }

    private static string StripLineComment(string line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (c == '\\') i++;
                else if (c == quote) quote = '\0';
                continue;
            }

            if (c == '\'' || c == '"') quote = c;
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') return line[..i];
        }

        return line;
    }

    /// <summary>The English service messages that pages translate at display: round trip in both languages, and no drift from the service source.</summary>
    private static void ServiceTexts(Action<bool, string> check)
    {
        var es = CultureInfo.GetCultureInfo("es");
        var en = CultureInfo.GetCultureInfo("en");
        var before = CultureInfo.CurrentUICulture;
        var service = SkynetClientText.EnglishEntries().Where(e => e.Key.StartsWith(UiText.ServicePrefix, StringComparison.Ordinal)).OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        var badRoundTrip = new List<string>();
        try
        {
            foreach (var (key, english) in service)
            {
                var sample = Regex.Replace(english, @"\{\d+\}", "7");
                CultureInfo.CurrentUICulture = en;
                if (UiText.Message(sample) != sample) badRoundTrip.Add(key + "(en)");
                CultureInfo.CurrentUICulture = es;
                var spanish = UiText.Message(sample);
                var expected = string.Format(CultureInfo.InvariantCulture, SkynetClientText.Text(key, es), Enumerable.Repeat((object)"7", 4).ToArray());
                if (spanish != expected || spanish == sample) badRoundTrip.Add(key + "(es)");
            }

            check(service.Count > 0 && badRoundTrip.Count == 0, $"service texts: every Svc.* text translates in Spanish and stays English in English ({service.Count}){(badRoundTrip.Count > 0 ? " (" + string.Join(", ", badRoundTrip) + ")" : "")}");

            // The real producers.
            var produced = new List<string?>
            {
                SetupRules.ValidateUsername("ab"), SetupRules.ValidateUsername("bad name!"),
                SetupRules.ValidatePassword("short", "someone"), SetupRules.ValidatePassword(new string('a', 200), "someone"), SetupRules.ValidatePassword("          ", "someone"),
                SetupRules.ValidatePassword("SomeoneABCD", "SomeoneABCD"), SetupRules.ValidatePassword("password123", "someone")
            };
            CultureInfo.CurrentUICulture = es;
            check(produced.All(p => p != null && UiText.Message(p) != p && !UiText.Message(p).Contains('{')), "service texts: the setup rules' real messages translate");
            CultureInfo.CurrentUICulture = en;
            check(produced.All(p => p != null && UiText.Message(p) == p), "service texts: and stay English in English");
            check(UiText.Message("A text no service produces.") == "A text no service produces." && UiText.Message(null) == string.Empty, "service texts: an unknown text is returned unchanged");
            CultureInfo.CurrentUICulture = es;
            check(UiText.Known("Server online") == "Servidor en línea" && UiText.Known("Offline") == "Desconectado" && UiText.Known("Rich presence of a game") == "Rich presence of a game" && UiText.Known("Steamworks") == "Steamworks", "display values: known state words translate, a game's own text does not");
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }

        var root = FindSourceRoot();
        if (root == null)
        {
            check(true, "service texts: source drift SKIPPED (source tree not found next to this build)");
            return;
        }

        // The English wording of each Svc.* key must still exist in the production services (a reworded service message would silently stop
        // translating). Self-check files are left out: they repeat the wording and would hide the change.
        var servicesSource = string.Concat(Directory.EnumerateFiles(Path.Combine(root, "Services"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Contains("SelfCheck", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}Localization{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}Resources{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).Select(File.ReadAllText));
        var drift = DriftedKeys(service, servicesSource);
        check(drift.Count == 0, $"service texts: the English wording of every Svc.* key still exists in the production services{(drift.Count > 0 ? " (gone: " + string.Join(", ", drift) + ")" : "")}");
        var mutated = servicesSource.Replace("Request sent.", "Request was sent.");
        check(mutated != servicesSource && DriftedKeys(service, mutated).Contains("Svc.Friends.Sent"), "service texts: the drift check fails when a service wording changes (mutation)");
        var concatenated = servicesSource.Replace("\"Import refused: \"", "\"Import was refused: \"");
        var piecewise = servicesSource.Replace("steamcmd took longer than ", "steamcmd needed more than ");
        check(concatenated != servicesSource && DriftedKeys(service, concatenated).Contains("Svc.Workshop.ImportRefused") && piecewise != servicesSource && DriftedKeys(service, piecewise).Contains("Svc.Update.TimedOutProven"), "service texts: the drift check also sees a reworded text that the service builds by concatenation or from pieces (mutation)");
        string English(string key) => service.First(e => e.Key == key).Value;
        check(English("Svc.Workshop.Fetched") == English("Svc.Workshop.HeadPublic") + " It is hidden until you show it." && English("Svc.Workshop.FetchedDropped") == English("Svc.Workshop.HeadPublicDropped") + " It is hidden until you show it.", "service texts: the head of a published fetch message is the fetch message without its last sentence");
    }

    // Texts a service builds from pieces: the pieces that must still exist (the whole sentence is not a literal of the source).
    private static readonly Dictionary<string, string[]> DriftParts = new(StringComparer.Ordinal)
    {
        ["Svc.Update.FinishedPlain"] = new[] { "Update finished" },
        ["Svc.Update.FinishedBuild"] = new[] { "Update finished", " (build " },
        ["Svc.Update.FinishedChanged"] = new[] { "Update finished", ": build ", " to " },
        ["Svc.Update.DiskFull"] = new[] { "The disk is full: steamcmd could not write the update", ". Free some space and start the update again." },
        ["Svc.Update.DiskFullFree"] = new[] { "The disk is full: steamcmd could not write the update", " free now)", ". Free some space and start the update again." },
        ["Svc.Update.TimedOutProven"] = new[] { "steamcmd took longer than ", " hours and was stopped", ". Start the update again to continue." },
        ["Svc.Update.TimedOutUnknown"] = new[] { "steamcmd took longer than ", " hours and was stopped", ", but it could not be confirmed which step it was in. Run Verify files before starting the game." },
        ["Svc.Workshop.Imported"] = new[] { "Imported item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.ImportedDropped"] = new[] { "Imported item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.Imported1"] = new[] { "Imported item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.ImportedDropped1"] = new[] { "Imported item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.Fetched1"] = new[] { "Fetched item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.FetchedDropped1"] = new[] { "Fetched item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.HeadPublic1"] = new[] { "Fetched item ", " as revision " },
        ["Svc.Workshop.HeadPublicDropped1"] = new[] { "Fetched item ", " as revision " },
        ["Svc.Workshop.DroppedOne"] = new[] { "; ", " skipped (type not allowed): " },
        ["Svc.Workshop.Fetched"] = new[] { "Fetched item ", " as revision ", "). It is hidden until you show it." },
        ["Svc.Workshop.FetchedDropped"] = new[] { "Fetched item ", " as revision ", "). It is hidden until you show it." },
        // The head of a fetched item's message: the service cuts the last sentence of Svc.Workshop.Fetched (checked below).
        ["Svc.Workshop.HeadPublic"] = new[] { "Fetched item ", " as revision " },
        ["Svc.Workshop.HeadPublicDropped"] = new[] { "Fetched item ", " as revision " }
    };

    /// <summary>
    /// The keys whose English wording is gone from <paramref name="source"/>: the whole sentence is a literal (placeholders match any
    /// interpolation), or every literal piece of it is (a text built by concatenation), or the pieces listed in <see cref="DriftParts"/>.
    /// A backslash is compared in its source spelling too (<c>C:\\Games</c> in a literal is <c>C:\Games</c> in the text).
    /// </summary>
    private static List<string> DriftedKeys(IEnumerable<KeyValuePair<string, string>> service, string source)
    {
        var unescaped = source.Replace("\\\\", "\\");
        bool Has(string piece) => source.Contains(piece, StringComparison.Ordinal) || unescaped.Contains(piece, StringComparison.Ordinal);
        bool Whole(string value) => Regex.IsMatch(source, Regex.Replace(Regex.Escape(value), @"\\\{\d+\}|\{\d+\}", @"\{[^}]+\}")) || Regex.IsMatch(unescaped, Regex.Replace(Regex.Escape(value), @"\\\{\d+\}|\{\d+\}", @"\{[^}]+\}"));
        return service.Where(e =>
        {
            if (DriftParts.TryGetValue(e.Key, out var parts)) return !parts.All(Has);
            if (Whole(e.Value)) return false;
            var pieces = Regex.Split(e.Value, @"\{\d+\}").Select(p => p.Trim()).Where(p => p.Length >= 3).ToList();
            return !(e.Value.Contains('{') && pieces.Count > 0 && pieces.All(Has));
        }).Select(e => e.Key).ToList();
    }

    private static readonly string[] LintModels =
    {
        "Auth/Login.cshtml.cs", "Auth/Register.cshtml.cs", "Setup/Index.cshtml.cs", "Index.cshtml.cs", "Users/Index.cshtml.cs", "Users/Profile.cshtml.cs",
        "Friends/Index.cshtml.cs", "Games/Index.cshtml.cs", "Achievements/Index.cshtml.cs",
        "Admin/Index.cshtml.cs", "Admin/Dota.cshtml.cs", "Admin/Workshop.cshtml.cs", "Admin/WorkshopUpload.cshtml.cs", "Admin/WorkshopPreview.cshtml.cs"
    };

    private static readonly Regex CsSink = new(@"SetStatus\(|StatusMessage\b|ErrorMessage\b|\bmessage\s*=|AjaxResult\(|\bViewData\[""Title""\]", RegexOptions.CultureInvariant);
    private static readonly Regex CsLiteral = new(@"\$?""((?:[^""\\]|\\.)*)""", RegexOptions.CultureInvariant);

    /// <summary>English sentences set as user-facing text in a page model (message, status, title) instead of a resource key, and a status style read from text.</summary>
    internal static List<string> LintModel(string name, IEnumerable<string> lines)
    {
        var problems = new List<string>();
        var number = 0;
        foreach (var raw in lines)
        {
            number++;
            var code = StripLineComment(raw);
            if (code.Contains("StatusMessage.StartsWith", StringComparison.Ordinal)) problems.Add($"{name}:{number} the status style must not be read from the text");
            if (!CsSink.IsMatch(code)) continue;
            // Resource keys and the translation of a service text are not literals shown as they are.
            code = code.Replace("ViewData[\"Title\"]", "ViewData");
            code = Regex.Replace(code, @"UiText\.(T|Message)\((?:[^()]|\([^()]*\))*\)", "UiText()");
            foreach (Match literal in CsLiteral.Matches(code))
            {
                var value = literal.Groups[1].Value;
                if (Wordy.IsMatch(value) && HasEnglish(value)) problems.Add($"{name}:{number} \"{value.Trim()}\"");
            }
        }

        return problems;
    }

    private static void LintModels_(Action<bool, string> check, string root)
    {
        var problems = new List<string>();
        foreach (var relative in LintModels)
        {
            var path = Path.Combine(root, "Pages", relative.Replace('/', Path.DirectorySeparatorChar));
            problems.AddRange(File.Exists(path) ? LintModel(relative, File.ReadAllLines(path)) : new[] { $"{relative}: file not found" });
        }

        check(problems.Count == 0, $"lint: no English message literal in the translated page models ({LintModels.Length} files){(problems.Count > 0 ? ": " + string.Join(" | ", problems.Take(60)) : "")}");
        check(LintModel("t", new[] { "AjaxResult(true, \"Name updated.\");" }).Count == 1
              && LintModel("t", new[] { "StatusMessage = \"Could not save.\";" }).Count == 1
              && LintModel("t", new[] { "if (StatusMessage.StartsWith(\"x\")) { }" }).Count == 1
              && LintModel("t", new[] { "AjaxResult(true, UiText.T(\"Msg.Home.NameUpdated\"));" }).Count == 0
              && LintModel("t", new[] { "_logger.LogWarning(\"Could not write the file\");" }).Count == 0, "lint self-test: page model literals");
    }
}
