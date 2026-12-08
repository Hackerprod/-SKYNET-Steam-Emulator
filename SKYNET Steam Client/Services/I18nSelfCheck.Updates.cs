using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SKYNET.Client.Models;
using SKYNET.Client.Services.Updates;
using SKYNET.Client.Views;

namespace SKYNET.Client.Services;

/// <summary>`--verify-i18n`, the UPDATES block of the game settings: the texts of the check, the gate, the Steam close step and the window follow the language, English stays byte-identical, plurals and numbers are right.</summary>
internal static partial class I18nSelfCheck
{
    private static readonly Regex EnglishWords = new(@"\b(the|server's|files?|update available|your|check|cannot|was|is|has)\b", RegexOptions.IgnoreCase);

    private static GameSettingsWindow NewDotaSettings()
        => new(new GameEntry { Name = "Dota 2", AppId = 570, ExecutablePath = @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe" }) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 20, Top = 20 };

    // The states of the check that the window can show, built without a server.
    private static UpdateStatus St(UpdateState state, Action<UpdateStatus>? set = null) { var s = new UpdateStatus { State = state }; set?.Invoke(s); return s; }

    private static UpdateStatus Case(string name) => HeadlineCases().First(c => c.Name == name).Status;

    private static IEnumerable<(string Name, UpdateStatus Status)> HeadlineCases()
    {
        yield return ("unsupported", St(UpdateState.Unsupported, s => s.SetDetail("Chk.OnlyDota")));
        yield return ("uptodate-verified", St(UpdateState.UpToDate, s => { s.Verified = true; s.LocalVersion = s.ServerVersion = 7007; }));
        yield return ("uptodate-sizes", St(UpdateState.UpToDate, s => s.LocalVersion = s.ServerVersion = 7007));
        yield return ("uptodate-record", St(UpdateState.UpToDate, s => { s.ExactByRecord = true; s.UnchangedFiles = 41230; s.LocalVersion = s.ServerVersion = 7007; }));
        yield return ("unverified-1", St(UpdateState.UpToDate, s => { s.ExactByRecord = true; s.UnverifiedFiles = 1; s.ProbablyDifferFiles = 1; s.UnchangedFiles = 5000; }));
        yield return ("unverified-3", St(UpdateState.UpToDate, s => { s.ExactByRecord = true; s.UnverifiedFiles = 3; s.ProbablyDifferFiles = 2; s.UnchangedFiles = 5000; }));
        yield return ("available-1", St(UpdateState.UpdateAvailable, s => { s.LocalVersion = 7004; s.ServerVersion = 7007; s.ChangedFiles = 1; s.DownloadBytes = 3 * 1024 * 1024; }));
        yield return ("available-many", St(UpdateState.UpdateAvailable, s => { s.LocalVersion = 7004; s.ServerVersion = 7007; s.ChangedFiles = 123; s.DownloadBytes = 1_288_490_188L; }));
        yield return ("available-record", St(UpdateState.UpdateAvailable, s => { s.ExactByRecord = true; s.UnverifiedFiles = 2; s.ProbablyDifferFiles = 1; s.ChangedFiles = 5; s.DownloadBytes = 1_610_612_736L; s.LocalVersion = s.ServerVersion = 7007; }));
        yield return ("behind-record", St(UpdateState.UpdateAvailable, s => { s.ExactByRecord = true; s.LocalVersion = 7004; s.ServerVersion = 7007; }));
        yield return ("behind-sizes", St(UpdateState.UpdateAvailable, s => { s.LocalVersion = 7004; s.ServerVersion = 7007; }));
        yield return ("hotfix", St(UpdateState.UpdateAvailable, s => { s.LocalVersion = s.ServerVersion = 7007; s.RecordedBuild = 100; s.ServerBuild = 101; s.ChangedFiles = 2; s.DownloadBytes = 5 * 1024 * 1024; }));
        yield return ("repair", St(UpdateState.UpdateAvailable, s => { s.Verified = true; s.LocalVersion = s.ServerVersion = 7007; s.ChangedFiles = 3; s.DownloadBytes = 3 * 1024 * 1024; }));
        yield return ("unfinished", St(UpdateState.UpToDate, s => { s.Unfinished = true; s.LocalVersion = s.ServerVersion = 7007; }));
        yield return ("steam-offered", St(UpdateState.UpdateAvailable, s => { s.ManagedBySteam = true; s.SteamAcfSupported = s.SteamUpdateOffered = true; s.Verified = true; s.LocalVersion = 7004; s.ServerVersion = 7007; s.ChangedFiles = 3; s.DownloadBytes = 3 * 1024 * 1024; }));
        yield return ("steam-layout", St(UpdateState.UpdateAvailable, s => { s.ManagedBySteam = true; s.Verified = true; s.LocalVersion = 7004; s.ServerVersion = 7007; s.ChangedFiles = 3; s.DownloadBytes = 3 * 1024 * 1024; }));
        yield return ("steam-nostate", St(UpdateState.UpdateAvailable, s => { s.ManagedBySteam = true; s.SteamAcfSupported = true; s.Verified = true; s.LocalVersion = 7004; s.ServerVersion = 7007; s.ChangedFiles = 3; s.DownloadBytes = 3 * 1024 * 1024; }));
        yield return ("noindex", St(UpdateState.NoIndex));
        yield return ("serverupdating", St(UpdateState.ServerUpdating));
        yield return ("indexpreparing", St(UpdateState.ServerUpdating, s => s.IndexStale = true));
        yield return ("nonetwork", St(UpdateState.NoNetwork));
        yield return ("notsignedin", St(UpdateState.NotSignedIn));
        yield return ("error-refused", St(UpdateState.Error, s => s.SetDetail("Chk.Refused")));
        yield return ("error-plain", St(UpdateState.Error));
    }

    private static TextBlock Tb(Window w, string name) => (TextBlock)w.FindName(name);
    private static Button Bt(Window w, string name) => (Button)w.FindName(name);

    private static void UpdatesChecks()
    {
        Loc.SetLanguage("en");
        var subscribers = Loc.SubscriberCount;

        // ---- English stays byte-identical (the update self-checks assert these exact texts; a few of them again here, through the real window)
        var w = NewDotaSettings(); w.Show(); Flush();
        var en = ScreenTexts(w);
        Check(Loc.SubscriberCount == subscribers + 1, "updates: the settings window subscribes once to the language change");
        Check(en.Contains("UPDATES") && en.Contains("CHECK") && en.Contains("FULL CHECK") && en.Contains("UPDATE") && en.Contains("Not checked yet. A check only reads; UPDATE then downloads just the files that differ from the server."), "updates (English): header, buttons and the first status line are the old literals");
        Check(Bt(w, "BUpdate").ToolTip as string == "Run a check first." && Bt(w, "BCheck").ToolTip as string == "Compares file names and sizes with the server's list. Quick; reads nothing but folder entries."
              && Bt(w, "BCheckFull").ToolTip as string == "Reads every file and compares its contents with the server. Can take a long while on a big game; you can cancel."
              && Bt(w, "BUpdateCancel").ToolTip as string == "Stops now. What was already downloaded is kept and UPDATE continues from there.", "updates (English): the tooltips are the old literals");
        Check(GameSettingsWindow.CloseSteamText.StartsWith("Steam is running. To update this game SKYNET asks Steam to close, once the update is ready to change files;") && GameSettingsWindow.CloseSteamText.EndsWith("never forces Steam to close and does not open it again."), "updates (English): the Close Steam confirmation text is the old literal");

        // ---- every state of the check, rendered in English, switched live to Spanish and back
        var stale = new List<string>(); var notBack = new List<string>();
        foreach (var (name, st) in HeadlineCases())
        {
            w.ShowDesignState(st, () => st.Headline, null, false); Flush();
            var english = Tb(w, "TUpdateStatus").Text;
            Loc.SetLanguage("es"); Flush();
            var spanish = Tb(w, "TUpdateStatus").Text;
            Loc.SetLanguage("en"); Flush();
            var back = Tb(w, "TUpdateStatus").Text;
            if (spanish == english || EnglishWords.IsMatch(Regex.Replace(spanish, @"\b(SKYNET|Steam|UPDATE)\b", ""))) stale.Add(name + ": " + spanish);
            if (back != english) notBack.Add(name);
        }
        Check(stale.Count == 0, "updates: every Headline state reads Spanish when the language is switched while the window is open" + (stale.Count == 0 ? "" : " (" + string.Join(" | ", stale) + ")"));
        Check(notBack.Count == 0, "updates: switching back gives the exact English text again for every state" + (notBack.Count == 0 ? "" : " (" + string.Join(", ", notBack) + ")"));

        // ---- specific sentences (plurals, numbers, composed clauses)
        Loc.SetLanguage("es");
        var avail1 = Case("available-1").Headline; var availN = Case("available-many").Headline;
        var unv1 = Case("unverified-1").Headline; var unv3 = Case("unverified-3").Headline; var availRec = Case("available-record").Headline;
        Check(avail1.StartsWith("Actualizaci\u00f3n disponible (tienes la 7004, el servidor la 7007): 1 archivo difiere, hasta 3 MB por descargar (seg\u00fan el tama\u00f1o de los archivos).")
              && availN.Contains("123 archivos difieren, hasta 1.2 GB por descargar"), "updates (Spanish): 1 archivo difiere / 123 archivos difieren, sizes keep their form (3 MB, 1.2 GB)");
        Check(unv1.Contains("1 archivo no se puede comparar sin leerlo (1 probablemente difiere)") && unv3.Contains("3 archivos no se pueden comparar sin leerlos (2 probablemente difieren)"), "updates (Spanish): the unverified counts agree in number (1 archivo / 3 archivos, probablemente difiere / difieren)");
        Check(availRec.Contains("2 archivos m\u00e1s no se pueden comparar sin leerlos (1 probablemente difiere)") && availRec.Contains("5 archivos difieren, hasta 1.5 GB por descargar (seg\u00fan el \u00faltimo registro)."), "updates (Spanish): the 'other unverified' note and the record basis");
        Loc.SetLanguage("en");
        Check(Case("unverified-1").Headline == "No difference found, but 1 file cannot be compared without reading it (1 probably differ); 5000 are unchanged since they were last verified (size and modification time). Run a full check to read the files."
              && Case("available-record").Headline == "Update available (yours 7007, server 7007): 5 files differ, up to 1.5 GB to download (by the last record). 2 other files cannot be compared without reading them (1 probably differ): run a full check. The version matches but files differ: UPDATE repairs them.", "updates (English): the composed sentences equal the old concatenations (singular, plural, record basis)");

        // ---- plural pairs of the UPDATES area and of the capture counters: 0, 1 and 2 in both languages (one/other not swapped)
        var bad = new List<string>();
        void Pair(string one, string other, object[] more, Func<int, string> wantEn, Func<int, string> wantEs)
        {
            foreach (var (lang, want) in new[] { ("en", wantEn), ("es", wantEs) })
            {
                Loc.SetLanguage(lang);
                for (var n = 0; n <= 2; n++) { var got = Loc.N(one, other, n, more); if (got != want(n)) bad.Add(lang + " " + one + " n=" + n + ": " + got); }
            }
        }
        Pair("Hs.Differ.one", "Hs.Differ.other", new object[] { "x", "." },
            n => n + (n == 1 ? " file differs" : " files differ") + ", up to x to download.", n => n + (n == 1 ? " archivo difiere" : " archivos difieren") + ", hasta x por descargar.");
        Pair("Hs.Unverified.one", "Hs.Unverified.other", new object[] { "" },
            n => n + (n == 1 ? " other file cannot be compared without reading it" : " other files cannot be compared without reading them") + ": run a full check.",
            n => n + (n == 1 ? " archivo m\u00e1s no se puede comparar sin leerlo" : " archivos m\u00e1s no se pueden comparar sin leerlos") + ": haz una comprobaci\u00f3n completa.");
        Pair("Hs.Probably.one", "Hs.Probably.other", new object[0], n => " (" + n + " probably differ)", n => " (" + n + (n == 1 ? " probablemente difiere)" : " probablemente difieren)"));
        Pair("Capture.Counts.Records.one", "Capture.Counts.Records.other", new object[0], n => n + (n == 1 ? " network record" : " network records"), n => n + (n == 1 ? " registro de red" : " registros de red"));
        Pair("Capture.Counts.Requests.one", "Capture.Counts.Requests.other", new object[0], n => n + (n == 1 ? " relayed request" : " relayed requests"), n => n + (n == 1 ? " solicitud por el relay" : " solicitudes por el relay"));
        Loc.SetLanguage("en");
        Check(bad.Count == 0, "plurals: 0, 1 and 2 of the file-difference, unverified, probably-differ, network-record and relayed-request texts read right in English and Spanish" + (bad.Count == 0 ? "" : " (" + string.Join(" | ", bad) + ")"));

        // ---- the buttons and the gate live in the open window
        var availSt = Case("available-many");
        w.ShowDesignState(availSt, () => availSt.Headline, null, false); Flush();
        Check(Bt(w, "BUpdate").IsEnabled && Bt(w, "BUpdate").ToolTip as string == "Downloads only the files that differ from the server, checks every piece and replaces files one by one.", "updates: with an update available the UPDATE button is enabled with its English tooltip");
        Loc.SetLanguage("es"); Flush();
        Check(Bt(w, "BUpdate").Content as string == "ACTUALIZAR" && Bt(w, "BUpdate").ToolTip as string == Loc.T("Upd.Update.Tip") && Bt(w, "BCheckFull").Content as string == "COMPROBACI\u00d3N COMPLETA", "updates: the buttons and the UPDATE tooltip relabel live in Spanish");
        var nothing = Case("uptodate-sizes");
        w.ShowDesignState(nothing, () => nothing.Headline, null, false); Flush();
        Check(Bt(w, "BUpdate").ToolTip as string == "No hay nada que actualizar.", "updates: the gate's reason is the UPDATE tooltip in Spanish");
        Loc.SetLanguage("en"); Flush();
        Check(Bt(w, "BUpdate").ToolTip as string == "Nothing to update." && !Bt(w, "BUpdate").IsEnabled, "updates: the gate's reason follows the switch back (Nothing to update.)");

        var gateCases = new (UpdateStatus? S, string En, string Es)[]
        {
            (null, "Run a check first.", "Primero haz una comprobaci\u00f3n."),
            (Case("steam-layout"), "This Steam install is not laid out as steamapps\\common\\<game> with its appmanifest beside it, so SKYNET cannot record an update in Steam. Update it from Steam.", Loc.SpanishTable["Gate.SteamLayout"]),
            (Case("steam-nostate"), "The server does not publish Steam's state for this version, so SKYNET cannot record an update in Steam. Update it from Steam.", Loc.SpanishTable["Gate.SteamNoState"]),
            (St(UpdateState.UpdateAvailable, s => { s.LocalVersion = s.ServerVersion = 7007; }), "You already have the server's version.", "Ya tienes la versi\u00f3n del servidor."),
            (St(UpdateState.UpdateAvailable, s => { s.LocalVersion = 7010; s.ServerVersion = 7007; }), "Your install is newer than the server's; SKYNET never installs older versions.", "Tu instalaci\u00f3n es m\u00e1s nueva que la del servidor; SKYNET nunca instala versiones anteriores."),
            (St(UpdateState.NoNetwork), "Not available right now.", "No disponible por ahora."),
        };
        var gateBad = new List<string>();
        foreach (var (s, e, es) in gateCases)
        {
            Loc.SetLanguage("en"); UpdateGate.CanUpdate(s, out var re);
            Loc.SetLanguage("es"); UpdateGate.CanUpdate(s, out var rs);
            if (re != e || rs != es) gateBad.Add(e + " -> " + re + " / " + rs);
        }
        Loc.SetLanguage("en");
        Check(gateBad.Count == 0, "updates: every UpdateGate refusal reason is the old English text and has its Spanish text" + (gateBad.Count == 0 ? "" : " (" + string.Join(" | ", gateBad) + ")"));

        // running update, closing Steam, errors: the lines are renderers, so they follow the language while the work goes on
        var steps = new (string Name, Func<string> Status, Func<string>? Detail, string En, string Es)[]
        {
            ("checking", () => Loc.T("Upd.Checking"), null, "Checking...", "Comprobando..."),
            ("reading", () => Loc.T("Upd.ReadingFiles"), null, "Reading files...", "Leyendo archivos..."),
            ("applying", () => Loc.T("Upd.FileOf", 3, 12), () => Loc.T("Upd.Bytes", UpdateStatus.Size(566231040), UpdateStatus.Size(1288490188), Loc.T("Upd.Speed", UpdateStatus.Size(19293798))) + "\nfile.vpk",
                "Updating: file 3 of 12.", "Actualizando: archivo 3 de 12."),
            ("closing-steam", () => Loc.T("Upd.Closing", 12, SteamCloser.TimeoutSeconds), null, "Closing Steam... 12 s of up to 60 s.", "Cerrando Steam... 12 s de un m\u00e1ximo de 60 s."),
            ("stopping", () => Loc.T("Upd.Stopping"), null, "Stopping...", "Deteniendo..."),
            ("comparing", () => Loc.T("Upd.Comparing"), null, "Comparing your files with the server's...", "Comparando tus archivos con los del servidor..."),
            ("check-failed", () => Loc.T("Upd.CheckFailed", "boom"), null, "The check failed: boom", "La comprobaci\u00f3n fall\u00f3: boom"),
            ("update-failed", () => Loc.T("Upd.UpdateFailed", "boom"), null, "The update failed: boom", "La actualizaci\u00f3n fall\u00f3: boom"),
        };
        foreach (var (name, status, detail, e, es) in steps)
        {
            Loc.SetLanguage("en");
            w.ShowDesignState(null, status, detail, detail != null); Flush();
            var t1 = Tb(w, "TUpdateStatus").Text; var d1 = Tb(w, "TUpdateDetail").Text;
            Loc.SetLanguage("es"); Flush();
            var t2 = Tb(w, "TUpdateStatus").Text; var d2 = Tb(w, "TUpdateDetail").Text;
            Check(t1 == e && t2 == es, "updates: '" + name + "' reads \"" + e + "\" and then \"" + es + "\" when the language is switched while it is on screen" + (t1 == e && t2 == es ? "" : " (got \"" + t1 + "\" / \"" + t2 + "\")"));
            if (detail != null) Check(d1 == "540 MB of 1.2 GB  -  18.4 MB/s\nfile.vpk" && d2 == "540 MB de 1.2 GB  -  18.4 MB/s\nfile.vpk", "updates: the progress detail (sizes and speed) keeps 540 MB / 1.2 GB / 18.4 MB/s in both languages");
        }
        Loc.SetLanguage("en");

        // ---- numbers do not depend on the machine's regional format either
        var oldCulture = CultureInfo.CurrentCulture; var oldUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-ES"); CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("es-ES");
            Loc.SetLanguage("es");
            Check(UpdateStatus.Size(1_610_612_736L) == "1.5 GB" && UpdateStatus.Size(1_572_864L) == "1.5 MB" && UpdateStatus.Size(3 * 1024 * 1024) == "3 MB" && UpdateStatus.Size(0) == "0 MB", "numbers: UpdateStatus.Size is '1.5 GB' / '1.5 MB' / '3 MB' in Spanish with a Spanish regional format (decimal point, never a comma)");
            Check(Case("available-record").Headline.Contains("1.5 GB"), "numbers: a Spanish sentence with a size under es-ES keeps '1.5 GB'");
            Check(Loc.T("Upd.FileOf", 1234567, 7654321) == "Actualizando: archivo 1234567 de 7654321.", "numbers: counts are plain digits in Spanish (no thousands separator, same as the logs)");
        }
        finally { CultureInfo.CurrentCulture = oldCulture; CultureInfo.CurrentUICulture = oldUi; Loc.SetLanguage("en"); }

        // ---- the message code of results that carry text from another layer
        var coded = ApplyResult.Coded(ApplyOutcome.Cancelled, "Steam.TimedOut.Asked", true, 60);
        var codedEn = coded.Display; Loc.SetLanguage("es");
        var codedEs = coded.Display;
        Loc.SetLanguage("en");
        Check(coded.Message == SteamCloser.TimedOutText(60, true) && codedEn == coded.Message && codedEs.StartsWith("Steam no se cerr\u00f3 en 60 s.") && coded.Message.StartsWith("Steam did not close in 60 seconds. The request to close it was sent"), "result messages: ApplyResult.Coded keeps the English Message and renders the key in the current language at display time");
        Check(new ApplyResult { Outcome = ApplyOutcome.Failed, Message = "Could not write while x" }.Display == "Could not write while x"
              && new ApplyResult { Outcome = ApplyOutcome.Failed, Message = "English text", MessageKey = "No.Such.Key" }.Display == "English text", "result messages: a result without a key is shown exactly as written, and a key this build does not know falls back to the English Message instead of showing the key");
        var fake = new SteamCloseDeps { Probe = () => SteamPresence.Client, SteamExe = () => @"C:\fake\steam.exe", Shutdown = _ => { }, Delay = (ms, ct) => Task.CompletedTask, TimeoutMs = 1000, PollMs = 500 };
        var outcome = SteamCloser.CloseAsync(fake, CancellationToken.None, null).GetAwaiter().GetResult();
        Loc.SetLanguage("es");
        var outEs = Loc.T(outcome.MessageKey, outcome.MessageArgs); Loc.SetLanguage("en");
        Check(outcome.Result == SteamCloseResult.TimedOut && outcome.Message == SteamCloser.TimedOutText(1, true) && outcome.MessageKey == "Steam.TimedOut.Asked" && outEs.StartsWith("Steam no se cerr\u00f3 en 1 s.") && !outEs.Contains("segundos"), "result messages: the Steam close outcome carries its key (fakes only, no real Steam is touched): English Message unchanged, Spanish at display");
        var noExe = SteamCloser.CloseAsync(new SteamCloseDeps { Probe = () => SteamPresence.Unknown }, CancellationToken.None, null).GetAwaiter().GetResult();
        Check(noExe.Result == SteamCloseResult.CannotAsk && noExe.Message.StartsWith("SKYNET could not ask Steam to close (steam.exe was not found") && noExe.MessageKey == "Steam.CannotAsk", "result messages: the 'could not ask Steam' outcome keeps its English text and key");
        var st2 = St(UpdateState.Error); st2.SetDetail("Chk.RateLimited");
        var st3 = St(UpdateState.Error); st3.SetDetail("Chk.RateLimited"); st3.Detail = "Server says no";
        Check(st2.Detail == "Too many checks; wait a moment." && st2.Headline == "The check failed. Too many checks; wait a moment." && st3.DetailKey == "" && st3.Headline == "The check failed. Server says no", "result messages: UpdateStatus.Detail stays the English text; a server text assigned later has no key and is shown as written");
        Loc.SetLanguage("es"); var h2 = st2.Headline; var h3 = st3.Headline; Loc.SetLanguage("en");
        Check(h2 == "La comprobaci\u00f3n fall\u00f3. Demasiadas comprobaciones; espera un momento." && h3 == "La comprobaci\u00f3n fall\u00f3. Server says no", "result messages: the keyed reason is Spanish, the server's own text is not touched");

        // ---- closing the window leaves no subscriber behind
        w.Close(); Flush();
        Check(Loc.SubscriberCount == subscribers, "updates: closing the settings window unsubscribes it from the language change");
        Loc.SetLanguage("es");
        var w2 = NewDotaSettings(); w2.Show(); Flush();
        var es2 = ScreenTexts(w2);
        Check(es2.Contains("ACTUALIZACIONES") && es2.Contains("COMPROBAR") && es2.Contains("ACTUALIZAR") && StaleEnglish(w2).Length == 0, "updates (Spanish): a window opened in Spanish shows the UPDATES block translated, no English of the table left" + Stale(w2));
        w2.Close(); Flush();
        Loc.SetLanguage("en");
    }

    // ---- renders: the block in each state, Spanish and English, at 100% and 150%
    private static void ShotsUpdates(string dir)
    {
        var detailApplying = new Func<string>(() => Loc.T("Upd.Bytes", UpdateStatus.Size(566231040), UpdateStatus.Size(1288490188), Loc.T("Upd.Speed", UpdateStatus.Size(19293798))) + "\ngame/dota/maps/dota_with_a_rather_long_name/very_long_folder_name/pak01_dir.vpk");
        var names = new[] { "idle", "checking", "available", "exact-record", "unverified", "steam-layout", "applying", "closing-steam", "error", "timeout" };
        foreach (var lang in new[] { "es", "en" })
        {
            Loc.SetLanguage(lang);
            foreach (var scale in new[] { 1.0, 1.5 })
            {
                foreach (var name in names)
                {
                    var w = NewDotaSettings(); w.Show(); Flush();
                    UpdateStatus? last = null; Func<string>? status = null, detail = null; var busy = false;
                    switch (name)
                    {
                        case "checking": status = () => Loc.T("Upd.Checking"); busy = true; break;
                        case "available": last = Case("available-many"); break;
                        case "exact-record": last = Case("uptodate-record"); break;
                        case "unverified": last = Case("available-record"); break;
                        case "steam-layout": last = Case("steam-layout"); break;
                        case "applying": last = Case("available-many"); status = () => Loc.T("Upd.FileOf", 3, 12); detail = detailApplying; busy = true; break;
                        case "closing-steam": last = Case("steam-offered"); status = () => Loc.T("Upd.Closing", 12, SteamCloser.TimeoutSeconds); busy = true; break;
                        case "error": last = Case("error-refused"); break;
                        case "timeout": { last = Case("steam-offered"); var r = ApplyResult.Coded(ApplyOutcome.SteamOpen, "Steam.TimedOut.Asked", true, 60); status = () => r.Display; break; }
                    }
                    if (name != "idle") w.ShowDesignState(last, status ?? (last != null ? (() => last.Headline) : null), detail, busy);
                    FindScrollViewer(w)?.ScrollToEnd();
                    Flush();
                    Snap(w, Path.Combine(dir, "updates-" + name + "-" + lang + "-" + (int)(scale * 100) + ".png"), scale);
                    w.Close();
                }
                var dlg = Dialog.ForPicture(Loc.T("Upd.CloseSteam.Title"), Loc.T("Upd.CloseSteam.Text"), Loc.T("Upd.CloseSteam.Button"));
                dlg.WindowStartupLocation = WindowStartupLocation.Manual; dlg.Left = 40; dlg.Top = 40; dlg.Show();
                Snap(dlg, Path.Combine(dir, "updates-close-steam-dialog-" + lang + "-" + (int)(scale * 100) + ".png"), scale); dlg.Close();
            }
        }
        Loc.SetLanguage("en");
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root) => VisualTree(root).OfType<ScrollViewer>().FirstOrDefault();
}
