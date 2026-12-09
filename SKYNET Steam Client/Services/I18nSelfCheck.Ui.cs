using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SKYNET.Client.Models;
using SKYNET.Client.Views;

namespace SKYNET.Client.Services;

/// <summary>The WPF and source-scan half of `--verify-i18n`: the XAML mechanism follows Loc, every key used in the translated files exists in both tables, no hard-coded text is left in them, and (with --shots) the windows rendered in Spanish.</summary>
internal static partial class I18nSelfCheck
{
    // The files translated so far (relative to the project folder); each later slice adds its own here.
    private static readonly string[] TranslatedXaml = { "Views/OptionsWindow.xaml", "Views/Dialog.xaml", "MainWindow.xaml", "Views/GameSettingsWindow.xaml" };
    // Dialog/label/tooltip statements are linted in these; the view models are linted for every sentence-like literal.
    private static readonly string[] TranslatedCs = { "Views/OptionsWindow.xaml.cs", "Views/Dialog.xaml.cs", "Services/TrayIconService.cs", "MainWindow.xaml.cs", "Views/GameSettingsWindow.xaml.cs", "Views/PlayFlow.cs" };
    private static readonly string[] TranslatedVmCs = { "ViewModels/GameCardVm.cs", "ViewModels/UserItemVm.cs", "ViewModels/AdminOverviewVm.cs" };
    // Texts that are the same in both languages on purpose (names, file names, a word that is identical in Spanish).
    private static readonly HashSet<string> SameInBoth = new() { "Common.No", "Settings.IniHeader", "Hs.Basis.Verified", "Upd.Speed", "Library.Sort.AppId", "Card.AppId", "User.App", "Problem.HeadNoConf", "Client.Server.Error", "Client.Server.ErrorAt", "Client.Admin.RoleAdmin" };

    private static readonly Regex KeyLiteral = new("\"[A-Z][A-Za-z0-9]*(?:\\.[A-Za-z0-9]+)+\"");

    private sealed class Row { public int A { get; } = 2; public int B { get; } = 5; }

    private static void Flush() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    private static void Ui(string? srcDir, string? shotsDir)
    {
        if (Application.Current == null) { Check(false, "ui: there is no WPF application to run the window checks in"); return; }
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Mechanism();
        Windows();
        MainWindowChecks();
        SettingsChecks();
        UpdatesChecks();
        MessageChecks();
        Scan(srcDir);
        ScanMessages(srcDir);
        if (shotsDir != null) { try { Shots(shotsDir); ShotsMain(shotsDir); ShotsUpdates(shotsDir); ShotsMessages(shotsDir); Check(true, "visual: the translated windows were rendered to " + shotsDir); } catch (Exception ex) { Check(false, "visual: " + ex); } }
    }

    // ---- the XAML mechanism, on a synthetic catalog
    private static void Mechanism()
    {
        using (Loc.OverrideForCheck(
            D("k.hi", "Hello", "k.fmt", "{0} of {1}"),
            D("k.hi", "Hola", "k.fmt", "{0} de {1}")))
        {
            var tb = new TextBlock(); var tf = new TextBlock { DataContext = new Row() };
            tb.SetBinding(TextBlock.TextProperty, new TExtension("k.hi").ToBinding());
            tf.SetBinding(TextBlock.TextProperty, new FExtension("k.fmt") { Path = "A", Path2 = "B" }.ToBinding());
            Flush();
            Check(tb.Text == "Hello" && tf.Text == "2 of 5", "xaml: {loc:T} and {loc:F} show the English text and the formatted arguments");
            Loc.SetLanguage("es");
            Flush();
            Check(tb.Text == "Hola" && tf.Text == "2 de 5", "xaml: a language change updates bound texts live, with no window rebuilt ({loc:T} and {loc:F})");
            // the event is raised under Loc's lock on any thread: a switch from a worker while the UI thread is busy must not deadlock or throw
            var t = Task.Run(() => { Loc.SetLanguage("en"); Loc.SetLanguage("es"); Loc.SetLanguage("en"); });
            Check(t.Wait(5000), "xaml: switching the language from a worker thread returns at once (the notification is queued to the UI thread)");
            Flush();
            Check(tb.Text == "Hello" && tf.Text == "2 of 5", "xaml: the queued notification applies the language that is current when it runs");
            using (Loc.OverrideForCheck(D("a[b]c", "EN br", "x,y^z", "EN odd", "p]", "EN p"), D("a[b]c", "ES br", "x,y^z", "ES odd", "p]", "ES p")))
            {
                Loc.SetLanguage("en");
                var odd = new[] { "a[b]c", "x,y^z", "p]", "[", "" }.Select(k => { var t = new TextBlock(); t.SetBinding(TextBlock.TextProperty, new TExtension(k).ToBinding()); return t; }).ToArray();
                Flush();
                Check(odd[0].Text == "EN br" && odd[1].Text == "EN odd" && odd[2].Text == "EN p" && odd[3].Text == "[" , "xaml: keys containing [ ] , ^ do not throw when bound and still resolve");
                Loc.SetLanguage("es"); Flush();
                Check(odd[0].Text == "ES br" && odd[1].Text == "ES odd" && odd[2].Text == "ES p", "xaml: such keys follow a language change too");
            }
            var miss = new TextBlock(); miss.SetBinding(TextBlock.TextProperty, new TExtension("no.such.key").ToBinding()); Flush();
            Check(miss.Text == "no.such.key", "xaml: an unknown key shows the key, never throws");
        }
        Flush();
    }

    // ---- the real windows
    private static void Windows()
    {
        Loc.SetLanguage("en");
        var w = new OptionsWindow(new AppConfig());
        w.Show(); Flush();
        var combo = (ComboBox)w.FindName("CUiLanguage");
        var names = combo.Items.Cast<ComboBoxItem>().Select(i => (string)i.Content).ToArray();
        Check(names.SequenceEqual(new[] { "English", "Espa\u00f1ol" }) && combo.SelectedIndex == 0, "options: the selector lists each language by its own name and starts on the current one");
        Check(w.Title == "Options" && ((Button)w.FindName("DetectBtn")).Content as string == "DETECT" && ((CheckBox)w.FindName("CAutoDiscover")).Content as string == "Auto-discover on start", "options: English texts come from the English table");
        combo.SelectedIndex = 1; Flush();
        Check(Loc.Language == "es" && w.Title == "Opciones" && ((Button)w.FindName("DetectBtn")).Content as string == "DETECTAR" && ((CheckBox)w.FindName("CCloseToTray")).Content as string == "El bot\u00f3n de cerrar minimiza a la bandeja en lugar de salir", "options: choosing Espa\u00f1ol relabels the open window at once");
        Check(((ComboBoxItem)combo.Items[0]).Content as string == "English", "options: the language names do not change with the language");
        w.Close(); Flush();
        Check(Loc.Language == "en", "options: closing without SAVE restores the previous language (CANCEL discards the preview)");

        Loc.SetLanguage("es");
        var d = Dialog.ForPicture("t", "m", "OK2"); d.Show(); Flush();
        var cancel = (Button)d.FindName("CancelBtn");
        Check(cancel.Content as string == "CANCELAR", "dialog: the CANCEL button follows Loc (Spanish), not the OS language");
        Loc.SetLanguage("en"); Flush();
        Check(cancel.Content as string == "CANCEL" && ((Button)d.FindName("OkBtn")).Content as string == "OK2", "dialog: it follows Loc back to English and an explicit button text is kept");
        d.Close();
        Check(Loc.Language == "en", "windows: the checks leave Loc on English");
    }

    // ---- static scan of the sources
    private static string? FindSrc(string? given)
    {
        if (given != null) return Directory.Exists(given) ? given : null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SKYNET Steam Client.csproj"))) return dir.FullName;
        return null;
    }

    private static void Scan(string? given)
    {
        var src = FindSrc(given);
        if (src == null) { Check(true, "scan: skipped, the project sources were not found next to the exe (pass --src <project folder>)"); return; }
        var skip = new[] { Path.Combine("bin", ""), Path.Combine("obj", "") };
        var files = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".xaml")) && !f.Substring(src.Length).Split(Path.DirectorySeparatorChar).Any(seg => seg == "bin" || seg == "obj")).ToList();
        // The Aether client (sibling folder, when present) uses the Client.* keys of the same tables: its sources count as users, and a key it misses is caught too.
        var aether = Path.Combine(Path.GetFullPath(Path.Combine(src, "..")), "SKYNET Aether Client");
        var aetherFound = Directory.Exists(aether);
        if (aetherFound)
            files.AddRange(Directory.EnumerateFiles(aether, "*.cs", SearchOption.AllDirectories).Where(f => !f.Substring(aether.Length).Split(Path.DirectorySeparatorChar).Any(seg => seg == "bin" || seg == "obj")));
        var en = Loc.EnglishTable; var es = Loc.SpanishTable;
        var prefixes = new HashSet<string>(en.Keys.Select(k => k.Split('.')[0]));
        var keyLiteral = new Regex("\"([A-Z][A-Za-z0-9]*(?:\\.[A-Za-z0-9]+)+)\"");
        var call = new Regex("Loc\\.T\\(\\s*\"([^\"]+)\"");
        var plural = new Regex("Loc\\.N\\(\\s*\"([^\"]+)\"\\s*,\\s*\"([^\"]+)\"");
        var xk = new Regex("\\{loc:[TF]\\s+(?:Key=)?([A-Za-z0-9_.]+)");
        var used = new HashSet<string>(); var seen = new HashSet<string>(); var missing = new List<string>();
        foreach (var f in files)
        {
            var name = Path.GetFileName(f);
            if (name == "LocStrings.cs" || name.StartsWith("I18nSelfCheck")) continue;
            var text = File.ReadAllText(f);
            IEnumerable<string> calls = f.EndsWith(".xaml") ? xk.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value) : call.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value)
                .Concat(plural.Matches(text).Cast<Match>().SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }));
            foreach (var k in calls) { used.Add(k); if (!en.ContainsKey(k) || !es.ContainsKey(k)) missing.Add(name + ": " + k); }
            if (f.EndsWith(".cs"))
                foreach (Match m in keyLiteral.Matches(text)) { var k = m.Groups[1].Value; seen.Add(k); if (prefixes.Contains(k.Split('.')[0]) && !en.ContainsKey(k)) missing.Add(name + ": " + k); }
            else foreach (var k in xk.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value)) seen.Add(k);
        }
        Check(missing.Count == 0, "scan: every key used by a {loc:T}/{loc:F}/Loc.T/Loc.N call site or key literal exists in English and in Spanish" + (missing.Count == 0 ? "" : " (missing: " + string.Join("; ", missing.Distinct()) + ")"));
        // the confidence codes the diagnostics really produce (read from the producer, not typed here) each have a word in both languages
        var verdictSrc = Path.Combine(src, "Services", "Diag", "RunVerdict.cs");
        if (File.Exists(verdictSrc))
        {
            var codes = Regex.Matches(File.ReadAllText(verdictSrc), "(?:Make|Coded)\\(VerdictState\\.\\w+,\\s*\"([a-z]+)\"").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().ToList();
            var unmapped = new List<string>();
            Loc.SetLanguage("es");
            foreach (var c in codes) if (MainWindow.ConfidenceWord(c) == c || !en.ContainsKey("Conf." + c) || !es.ContainsKey("Conf." + c)) unmapped.Add(c);
            Loc.SetLanguage("en");
            Check(codes.Count >= 3 && unmapped.Count == 0, "scan: every confidence code RunVerdict produces (" + string.Join(", ", codes) + ") has a Spanish word" + (unmapped.Count == 0 ? "" : " (missing: " + string.Join(", ", unmapped) + ")"));
        }
        else Check(false, "scan: RunVerdict.cs not found, the confidence codes could not be read");
        var orphans = en.Keys.Where(k => !seen.Contains(k) && !used.Contains(k) && (aetherFound || !k.StartsWith("Client."))).ToList();   // without the Aether client folder its keys cannot be seen as used
        Check(orphans.Count == 0, "scan: no key of the tables is unused" + (orphans.Count == 0 ? "" : " (unused: " + string.Join(", ", orphans) + ")"));
        Check(en.Keys.All(es.ContainsKey) && es.Keys.All(en.ContainsKey), "tables: the English and Spanish key sets are identical (no orphan Spanish key, no untranslated key)");
        var same = en.Where(kv => es.TryGetValue(kv.Key, out var v) && v == kv.Value && !SameInBoth.Contains(kv.Key)).Select(kv => kv.Key).ToList();
        Check(same.Count == 0, "tables: no Spanish text equals the English one (nothing left untranslated)" + (same.Count == 0 ? "" : " (same: " + string.Join(", ", same) + ")"));
        Check(es.Keys.Where(k => k.EndsWith(".one")).All(k => es.ContainsKey(k.Substring(0, k.Length - 4) + ".other")) && es.Keys.Where(k => k.EndsWith(".other")).All(k => es.ContainsKey(k.Substring(0, k.Length - 6) + ".one")), "tables: Spanish plural keys come in .one/.other pairs");
        // each call site that passes arguments: the highest placeholder must have an argument is checked by the tables' placeholder-set equality above; Loc.T never throws on a mismatch.

        // hard-coded text left in the translated files
        var attr = new Regex("\\b(Text|Content|ToolTip|Title|Header|AutomationProperties\\.Name|Watermark)=\"([^\"]*)\"");
        var elem = new Regex(">([^<>]*)<");
        bool HasWords(string v) => Regex.IsMatch(Regex.Replace(Regex.Replace(v, "&#?\\w+;", ""), "\\b(SKYNET|EMU)\\b", ""), "[A-Za-z]");
        var bad = new List<string>();
        foreach (var rel in TranslatedXaml)
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { bad.Add(rel + ": file not found"); continue; }
            var xaml = Regex.Replace(File.ReadAllText(path), "<!--.*?-->", "", RegexOptions.Singleline);
            foreach (Match m in attr.Matches(xaml))
                if (!m.Groups[2].Value.StartsWith("{") && m.Groups[2].Value != "SKYNET Steam Client" && HasWords(m.Groups[2].Value)) bad.Add(rel + ": " + m.Value);
            foreach (Match m in elem.Matches(xaml))
            {
                var v = m.Groups[1].Value.Trim();
                if (v.Length > 0 && !v.StartsWith("{") && v != "SKYNET Steam Client" && HasWords(v)) bad.Add(rel + ": element text '" + v + "'");
            }
        }
        Check(bad.Count == 0, "lint: no hard-coded Text/Content/ToolTip/Title/Header/AutomationProperties.Name attribute or element text left in the translated XAML files" + (bad.Count == 0 ? "" : " (" + string.Join("; ", bad) + ")"));
        // C#: statements are cut at ; { } so a call spread over several lines is one statement; comments are dropped
        var ctx = Sink;
        var lit = new Regex("\"[^\"]*[A-Za-z]{2}[^\"]*\"");
        var badCs = new List<string>();
        foreach (var rel in TranslatedCs)
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { badCs.Add(rel + ": file not found"); continue; }
            var code = ReadCode(path);
            foreach (var stmt in Regex.Split(code, "[;{}]"))
            {
                var flat = Regex.Replace(stmt, "\\s+", " ").Trim();
                if (!ctx.IsMatch(flat)) continue;
                var rest = flat;   // HasText lets Loc keys and the product name through; any other literal in the statement is a text
                if (HasText(rest) || HasLoneLetter(rest)) badCs.Add(rel + ": " + flat);
            }
        }
        // view models: any literal with words is a text (interpolation holes and Loc keys are not)
        foreach (var rel in TranslatedVmCs)
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { badCs.Add(rel + ": file not found"); continue; }
            var code = ReadCode(path);
            foreach (var stmt in Regex.Split(code, "[;{}]"))
            {
                var flat = Regex.Replace(stmt, "\\s+", " ").Trim();
                if (flat.Contains("StringComparison") || flat.Contains("ConvertFromString")) continue;   // the "offline" code the server sends and colour names are data, not texts
                var rest = Regex.Replace(flat, "Loc\\.[TN]\\(\\s*\"[^\"]*\"(\\s*,\\s*\"[^\"]*\")?", "Loc.T(");
                rest = Regex.Replace(rest, "\\{[^{}]*\\}", "");
                rest = KeyLiteral.Replace(rest, "\"\"");
                if (HasText(rest)) badCs.Add(rel + ": " + flat);
            }
        }
        // all statements of the translated C# files: a text moved into a local, or a literal handed to Loc.T/Loc.N as a value, is still a hard-coded text
        var local = new Regex("^(?:var|string)\\s+\\w+\\s*=\\s*\\$?\"");   // a local that starts as a literal
        var extraT = new Regex("Loc\\.T\\(\\s*\"[^\"]+\"\\s*,\\s*(\"(?:[^\"\\\\]|\\\\.)*\")");
        foreach (var rel in TranslatedCs.Concat(TranslatedVmCs).Concat(new[] { "Services/RealSteamCapture.cs" }))
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            var code = ReadCode(path);
            foreach (var stmt in Regex.Split(code, "[;{}]"))
            {
                var flat = Regex.Replace(stmt, "\\s+", " ").Trim();
                if (local.IsMatch(flat) && !rel.EndsWith("RealSteamCapture.cs") && HasText(flat)) badCs.Add(rel + ": text in a local variable: " + flat);
                foreach (Match m in extraT.Matches(flat))
                    if (Regex.IsMatch(m.Groups[1].Value, "[A-Za-z]{2}")) badCs.Add(rel + ": literal text passed as a Loc argument: " + flat);
            }
        }
        // the capture status lines RealSteamCapture shows in the Admin tab: every literal there must be a key
        {
            var path = Path.Combine(src, "Services", "RealSteamCapture.cs");
            if (!File.Exists(path)) badCs.Add("Services/RealSteamCapture.cs: file not found");
            else
            {
                var all = File.ReadAllText(path);
                var from = all.IndexOf("public string Status()", StringComparison.Ordinal); var to = all.IndexOf("private void RefreshInfo()", StringComparison.Ordinal);
                if (from < 0 || to < from) badCs.Add("Services/RealSteamCapture.cs: Status()/Counts() not found");
                else foreach (var stmt in Regex.Split(all.Substring(from, to - from), "[;{}]"))
                {
                    var flat = Regex.Replace(stmt, "\\s+", " ").Trim();
                    if (HasText(Regex.Replace(flat, "Records\\(\"[a-z]+\"\\)", "Records()"))) badCs.Add("Services/RealSteamCapture.cs: " + flat);
                }
            }
        }
        // the update layer (WPF-free): any literal that reads like a sentence is a text that belongs in the tables; protocol words (updating, ready, steam.exe) are single lowercase tokens
        foreach (var rel in new[] { "Services/Updates/UpdateChecker.cs", "Services/Updates/UpdateApplier.cs", "Services/Updates/SteamCloser.cs", "Services/Updates/UpdateGate.cs" })
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { if (!rel.EndsWith("UpdateGate.cs")) badCs.Add(rel + ": file not found"); continue; }
            foreach (Match m in StringLiteral.Matches(ReadCode(path)))
            {
                var inner = m.Value.Substring(1, m.Value.Length - 2);
                if (KeyLiteral.IsMatch(m.Value) || !Regex.IsMatch(inner, "[A-Za-z]{2}")) continue;
                if (inner.Contains(' ') || char.IsUpper(inner[0]) || inner.EndsWith(".") && !inner.Contains("exe")) badCs.Add(rel + ": text literal " + m.Value);
            }
        }
        Check(badCs.Count == 0, "lint: no hard-coded user text in dialog/label/tooltip statements (multi-line included) of the translated C# files (the UPDATES block and the update/Steam-close layer included) and in any literal of the translated view models" + (badCs.Count == 0 ? "" : " (" + string.Join("; ", badCs) + ")"));
    }

    /// <summary>
    /// A source file as the lint reads it: a line carrying the marker <c>i18n-ignore</c> (in a trailing comment) is dropped, for a literal that is not user text (a file name,
    /// a protocol word, a unit symbol); comments are removed. The marker is honoured only on a line without a UI sink (<see cref="Sink"/>): a text handed to a dialog or a
    /// label is never excused by it.
    /// </summary>
    private static string ReadCode(string path)
    {
        var lines = File.ReadAllLines(path).Select(l => l.Contains("i18n-ignore") && !Sink.IsMatch(Regex.Replace(l, "//[^\\r\\n]*", "")) ? "" : l);
        return Regex.Replace(string.Join("\n", lines), "//[^\\r\\n]*", "");
    }

    private static readonly Regex StringLiteral = new("\"(?:[^\"\\\\]|\\\\.)*\"");

    /// <summary>True when a statement that puts text in front of a person holds a literal that is a single letter ("x"): too short for HasText, still a text unless it is the product name.</summary>
    private static bool HasLoneLetter(string statement)
    {
        foreach (Match m in StringLiteral.Matches(statement))
            if (Regex.IsMatch(m.Value.Substring(1, m.Value.Length - 2), "^\\s*[A-Za-z]\\s*$")) return true;
        return false;
    }

    /// <summary>True when a C# statement holds a string literal that reads like text: two letters in a row, and not a Loc key or the product name.</summary>
    private static bool HasText(string statement)
    {
        foreach (Match m in StringLiteral.Matches(statement))
        {
            var inner = m.Value.Substring(1, m.Value.Length - 2);
            if (KeyLiteral.IsMatch(m.Value) || inner == "SKYNET") continue;
            if (Regex.IsMatch(inner, "[A-Za-z]{2}")) return true;
        }
        return false;
    }

    // ---- renders (Spanish at the windows' minimum sizes: both are fixed width, Options 480 px and Dialog 420 px)
    private static void Shots(string dir)
    {
        Directory.CreateDirectory(dir);
        var longReset = Loc.T("Options.Reset.Text");
        foreach (var lang in new[] { "es", "en" })
        {
            Loc.SetLanguage(lang);
            foreach (var scale in new[] { 1.0, 1.5 })
            {
                var o = new OptionsWindow(new AppConfig { ServerUrl = "http://10.0.0.5:5000/" }) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
                o.Show(); ((TextBlock)o.FindName("DetectStatus")).Text = Loc.T("Options.NoServer");
                Snap(o, Path.Combine(dir, "options-" + lang + "-" + (int)(scale * 100) + ".png"), scale); o.Close();
                foreach (var (file, title, text, ok, many) in new[]
                {
                    ("dialog-reset", Loc.T("Options.Reset.Title"), Loc.T("Options.Reset.Text"), Loc.T("Options.ResetClient"), true),
                    ("dialog-remove", Loc.T("Options.RemoveSettings.Title"), Loc.T("Options.RemoveSettings.Text"), Loc.T("Options.RemoveSettings.Button"), true),
                    ("dialog-confirm", Loc.T("Options.InvalidUrl.Title"), Loc.T("Options.InvalidUrl.Text"), Loc.T("Common.Confirm"), true),
                })
                {
                    var dlg = Dialog.ForPicture(title, text, ok);
                    dlg.WindowStartupLocation = WindowStartupLocation.Manual; dlg.Left = 40; dlg.Top = 40; dlg.Show();
                    Snap(dlg, Path.Combine(dir, file + "-" + lang + "-" + (int)(scale * 100) + ".png"), scale); dlg.Close();
                }
            }
        }
        Loc.SetLanguage("en");
    }

    private static void Snap(Window win, string path, double scale)
    {
        win.UpdateLayout(); Flush();
        var w = (int)Math.Ceiling(win.ActualWidth * scale); var h = (int)Math.Ceiling(win.ActualHeight * scale);
        var bmp = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(win);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path); enc.Save(fs);
    }
}
