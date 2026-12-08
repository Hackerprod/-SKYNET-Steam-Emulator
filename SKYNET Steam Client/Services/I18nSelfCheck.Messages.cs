using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SKYNET.Client.Diag;
using SKYNET.Client.Models;
using SKYNET.Client.Services.Updates;
using SKYNET.Client.Views;

namespace SKYNET.Client.Services;

/// <summary>
/// `--verify-i18n`, the messages that other layers produce (apply run, Steam state file, version guard, unfinished update, launch and capture errors, diagnostics verdicts):
/// each one keeps its old English text byte for byte (<c>Message</c>, logs, verdict.json) and renders in Spanish at display time, with no English or placeholder left over.
/// </summary>
internal static partial class I18nSelfCheck
{
    // Words of the English texts; none may be left in a Spanish rendering of these messages (the arguments below are chosen to contain none of them).
    private static readonly Regex EnglishLeftovers = new(@"\b(the|and|is|was|were|are|file|files|server|press|could|cannot|not|has|have|nothing|changed|update|updated|game|folder|free|space|try|again|close|wait|open|started|running|steam's|install|path|version|link|junction)\b");

    private static string Size(long b) => UpdateStatus.Size(b);

    /// <summary>(key, arguments, the old English text rebuilt from the code before this change, with the same sample values).</summary>
    private static IEnumerable<(string Key, object[] Args, string Old)> OldMessages()
    {
        const string rel = "pak01_dir.vpk", busy = "dota2.exe", drive = @"D:\", err = "boom", acfKey = "buildid";
        var req = Size(5L * 1024 * 1024 * 1024); var have = Size(1024L * 1024 * 1024);
        var nl = Environment.NewLine;
        yield return ("Apply.Paused", new object[0], "Update paused. Press UPDATE to continue where it stopped.");
        yield return ("Apply.Unsupported", new object[0], "Only a Dota 2 install (a folder with game\\dota\\steam.inf above the exe) can be updated.");
        yield return ("Apply.GameRunning", new object[] { busy }, "Close the game or the dedicated server first (" + busy + " is running).");
        yield return ("Apply.NotSignedIn", new object[0], "Sign in on the SKYNET web page first.");
        yield return ("Apply.ServerUpdating", new object[0], "The server is updating the game. Try again in a few minutes.");
        yield return ("Apply.IndexPreparing", new object[0], "The server is preparing the update for the new build. Try again in a few minutes.");
        yield return ("Apply.NotIndexed", new object[0], "The server has not indexed this game yet.");
        yield return ("Apply.ServerRereading", new object[0], "The server is still re-reading its files. Try again in a few minutes.");
        yield return ("Apply.Notice.Waiting", new object[0], "The server is re-reading its files; waiting for it.");
        yield return ("Apply.ManifestRefused", new object[] { err }, "The server's file list was refused: " + err + ".");
        yield return ("Apply.Notice.Changed", new object[0], "The server's file list changed; comparing again.");
        yield return ("Apply.Notice.Busy", new object[0], "The server was busy re-reading its files; comparing again.");
        yield return ("Apply.Notice.SlowDown", new object[0], "The server asked to slow down; comparing again.");
        yield return ("Apply.Notice.NoFile", new object[0], "The server no longer lists a file; comparing again.");
        yield return ("Apply.Notice.FirstCompare", new object[0], "Comparing every file with the server's list (the first comparison of an install reads all of them; later ones skip files that did not change).");
        yield return ("Apply.Notice.Trusted", new object[] { 40, 50 }, 40 + " of " + 50 + " files are unchanged since they were last verified (size and modification time) and are not read.");
        yield return ("Guard.NoVersion", new object[0], "The server did not say which version it has.");
        yield return ("Guard.NoLocal", new object[0], "The installed version cannot be determined (steam.inf is missing or unreadable), so nothing was changed.");
        yield return ("Guard.LocalNewer", new object[] { 7010u, 7007u }, "Your install (" + 7010u + ") is newer than the server's (" + 7007u + "). SKYNET does not install older versions.");
        yield return ("Guard.LocalNewerUnfinished", new object[] { 7010u, 7007u }, "Your install (" + 7010u + ") is newer than the server's (" + 7007u + "). SKYNET does not install older versions." + " An earlier update was not finished and cannot be completed from this server; you can still launch the game anyway.");
        yield return ("Guard.Current", new object[] { 7007u }, "You already have the server's version (" + 7007u + ").");
        yield return ("Guard.SteamNoState", new object[0], "The server does not publish Steam's state for this version, so SKYNET cannot record an update in Steam. Update it from Steam; nothing was changed.");
        yield return ("Guard.SteamBlocked", new object[] { new LocText("Acf.Unreadable") }, "Steam's state file could not be read." + " Nothing was changed.");
        yield return ("Apply.NoNetwork", new object[0], "Cannot reach the server.");
        yield return ("Apply.NotOffered", new object[0], "The server does not offer this game.");
        yield return ("Apply.SlowDown", new object[0], "The server asked to slow down. Wait a moment and try again.");
        yield return ("Apply.Refused", new object[0], "The server refused this session.");
        yield return ("Apply.BadAnswer", new object[0], "The server sent an answer the launcher cannot use.");
        yield return ("Apply.LinkUpdateFolder", new object[0], "The update folder is a link or junction, so nothing was changed.");
        yield return ("Apply.PathTooLongStaging", new object[] { 259 }, "The install folder path is too long for the update's staging area (over " + 259 + " characters), so nothing was changed.");
        yield return ("Apply.PathTooLong", new object[] { rel, 259 }, "The path of " + rel + " is too long for Windows (over " + 259 + " characters), so nothing was changed.");
        yield return ("Apply.PathUnusable", new object[] { rel }, "The path of " + rel + " cannot be used inside this folder, so nothing was changed.");
        yield return ("Apply.LinkInstall", new object[0], "A folder of the install is a link or junction, so nothing was changed.");
        yield return ("Apply.PathNoFit", new object[0], "A path of the file list does not fit in this folder, so nothing was changed.");
        yield return ("Apply.AlreadyMatch", new object[0], "You already have the server's version, and every file matches it.");
        yield return ("Apply.NoSpace", new object[] { req, drive, have }, "The update needs " + req + " free on " + drive + " and there is " + have + ". Free some space and try again.");
        yield return ("Apply.RecordNotFinished", new object[] { err }, "The files were updated but the record could not be finished (" + err + "). Press UPDATE to finish it.");
        yield return ("Apply.AnotherUpdate", new object[0], "Another launcher is updating this install.");
        yield return ("Apply.FolderNotPrepared", new object[] { err }, "The update folder could not be prepared: " + err);
        yield return ("Apply.Done.Completed", new object[] { 7007u }, "The unfinished update was completed: every file matches the server's version " + 7007u + ".");
        yield return ("Apply.Done.Updated.one", new object[] { 1, 7007u, req }, "Updated to version " + 7007u + ": " + 1 + (1 == 1 ? " file" : " files") + " changed, " + req + " downloaded.");
        yield return ("Apply.Done.Updated.other", new object[] { 3, 7007u, req }, "Updated to version " + 7007u + ": " + 3 + (3 == 1 ? " file" : " files") + " changed, " + req + " downloaded.");
        yield return ("Apply.Done.AllMatch", new object[] { 7007u }, "Every file already matches the server's version " + 7007u.ToString(CultureInfo.InvariantCulture) + ".");
        foreach (var (step, what) in new[] { ("Preparing", "preparing "), ("Saving", "saving "), ("Writing", "writing "), ("Replacing", "replacing ") })
        {
            yield return ("Apply.DiskFull." + step, new object[] { rel, drive }, "The disk is full while " + what + rel + ". Free some space on " + drive + " and press UPDATE to continue.");
            yield return ("Apply.WriteFailed." + step, new object[] { rel, err }, "Could not write while " + what + rel + ": " + err);
        }
        yield return ("Apply.NextFileSpace", new object[] { req, drive, have }, "The next file needs " + req + " free on " + drive + " and there is " + have + ". Free some space and press UPDATE to continue.");
        yield return ("Apply.ServerCantRead", new object[0], "The server could not read a file right now. Try again in a few minutes.");
        yield return ("Apply.DataNotVerified", new object[] { rel }, "The data the server sent for " + rel + " did not verify. Nothing was replaced; try again later.");
        yield return ("Apply.ConnectionLost", new object[0], "The connection to the server was lost. Press UPDATE to continue.");
        yield return ("Apply.LinkWhileUpdating", new object[] { rel }, "A folder on the path of " + rel + " became a link or junction while updating, so it was not written. Nothing was lost; press UPDATE after removing the link.");
        yield return ("Apply.GameStarted", new object[] { busy }, "The game was started while updating (" + busy + "). Close it and press UPDATE to continue.");
        yield return ("Apply.BackupSpace", new object[] { rel, req, drive, have }, "The backup of " + rel + " needs " + req + " free on " + drive + " and there is " + have + ". Free some space and press UPDATE to continue.");
        yield return ("Apply.AccessDenied", new object[] { rel }, "Windows denied access to " + rel + " (permissions or a protected file). The original is untouched; fix its permissions and press UPDATE to continue.");
        yield return ("Apply.InUse", new object[] { rel }, rel + " is in use by another program (an antivirus or indexer?). The original is untouched; close it and press UPDATE to continue.");
        yield return ("Apply.ReadBack.Restored", new object[] { rel }, rel + " did not read back correctly after it was written" + "; the previous copy was put back.");
        yield return ("Apply.ReadBack.NotRestored", new object[] { rel }, rel + " did not read back correctly after it was written" + "; restoring the previous copy failed, the install needs a repair.");
        yield return ("Apply.NotReplaced", new object[] { rel }, rel + " could not be replaced; the previous copy was kept. Press UPDATE to try again.");
        yield return ("Apply.SteamOpenNote", new object[0], "Close Steam and press UPDATE again. Steam's helper (steamwebhelper) can take a few seconds to exit after the window closes.");
        yield return ("Apply.SteamRunning", new object[0], "Steam is running. Close it and press UPDATE to continue; nothing more was changed. (steamwebhelper can take a few seconds to exit.)");
        yield return ("Apply.SteamLayout", new object[0], "This Steam install is not laid out as steamapps\\common\\<game> with its appmanifest beside it, so SKYNET cannot record an update in Steam. Update it from Steam.");
        yield return ("Apply.GameStartedSteam", new object[] { busy }, "The game was started (" + busy + "), so Steam was not closed. Close the game and press UPDATE again.");
        yield return ("Apply.FileChanged", new object[] { rel }, "A file changed while updating (" + rel + "), so Steam's state file was left alone. Press UPDATE again.");
        yield return ("Apply.AcfFailed.Updated", new object[] { new LocText("Acf.NoChange").LowerFirst() }, "The files are updated, but " + char.ToLowerInvariant("Steam's state file already says this version."[0]) + "Steam's state file already says this version.".Substring(1) + " Nothing else is needed: press UPDATE again once that is fixed.");
        yield return ("Apply.AcfFailed.Match", new object[] { new LocText("Acf.NoChange").LowerFirst() }, "The files already match, but " + char.ToLowerInvariant("Steam's state file already says this version."[0]) + "Steam's state file already says this version.".Substring(1) + " Nothing else is needed: press UPDATE again once that is fixed.");
        yield return ("Apply.SteamRecorded", new object[] { new LocText("Apply.AlreadyMatch") }, "You already have the server's version, and every file matches it." + " Steam's state file now says this version; you can open Steam.");
        yield return ("Acf.Bom", new object[0], "Steam's state file starts with a byte-order mark (BOM), which SKYNET does not handle, so it was left alone.");
        yield return ("Acf.Unreadable", new object[0], "Steam's state file could not be read.");
        yield return ("Acf.NotGame", new object[0], "Steam's state file does not look like a game's.");
        yield return ("Acf.RepeatsKey", new object[] { acfKey }, "Steam's state file repeats the key " + acfKey + ", so it was left alone.");
        yield return ("Acf.RepeatsDepot", new object[0], "Steam's state file repeats a depot, so it was left alone.");
        yield return ("Acf.RepeatsDepotValue", new object[0], "Steam's state file repeats a depot value, so it was left alone.");
        yield return ("Acf.NoBuild", new object[0], "Steam's state file has no readable build.");
        yield return ("Acf.Newer", new object[0], "Steam's state file is already at a newer build than the server's.");
        yield return ("Acf.DepotUnreadable", new object[0], "Steam's state file has a depot entry SKYNET cannot read.");
        yield return ("Acf.DepotSize", new object[0], "Steam's state file has a depot size SKYNET cannot read.");
        yield return ("Acf.DepotsMissing", new object[] { 2 }, "Steam's state file lacks " + 2 + " of the depots the server expects, so it was left alone.");
        yield return ("Acf.NotPatchable", new object[0], "Steam's state file could not be patched safely.");
        yield return ("Acf.NoParse", new object[0], "The new state file did not parse, so it was not written.");
        yield return ("Acf.ValueMissing", new object[0], "A value of Steam's state file went missing, so it was not written.");
        yield return ("Acf.ValueOutside", new object[0], "A value outside the planned list would change, so the state file was not written.");
        yield return ("Acf.ValueAdded", new object[0], "A value would be added to Steam's state file, so it was not written.");
        yield return ("Acf.SizeMismatch", new object[0], "SizeOnDisk would not equal the depot sizes, so it was not written.");
        yield return ("Acf.SteamRunning", new object[0], "Steam is running. Close it (and wait a few seconds for steamwebhelper to exit), then press UPDATE again.");
        yield return ("Acf.TooLarge", new object[0], "Steam's state file is larger than expected, so it was left alone.");
        yield return ("Acf.InUse", new object[0], "Steam's state file is in use (is Steam still closing?). Wait a moment and press UPDATE again.");
        yield return ("Acf.NoChange", new object[0], "Steam's state file already says this version.");
        yield return ("Acf.BackupNoVerify", new object[0], "The copy of Steam's state file did not verify, so it was left alone.");
        yield return ("Acf.BackupFailed", new object[] { err }, "The copy of Steam's state file could not be made (" + err + "), so it was left alone.");
        yield return ("Acf.StartedNow", new object[0], "Steam was started just now, so its state file was left alone. Close Steam and press UPDATE again.");
        yield return ("Acf.Written", new object[0], "Steam's state file now says this version.");
        const string lost = "Steam's state file was not updated; Steam may want to verify the game.";
        yield return ("Acf.Lost", new object[0], lost);
        yield return ("Acf.Failed.Plain", new object[] { err }, lost + "" + " (" + err + ")");
        yield return ("Acf.Failed.Restored", new object[] { err }, lost + " The original was put back." + " (" + err + ")");
        yield return ("Acf.Failed.NotRestored", new object[] { @"D:\b\x.acf", err }, lost + " Putting the original back failed: a copy is in " + @"D:\b\x.acf" + "." + " (" + err + ")");
        yield return ("Unfinished.Updating", new object[] { nl }, "The update from the server was not finished, so the game files are a mix of two versions." + nl + "Open the game's settings and press UPDATE to finish it, or launch anyway at your own risk.");
        yield return ("Unfinished.NeedsRepair", new object[] { nl }, "A file could not be restored after a failed update, so the game needs a repair." + nl + "Open the game's settings and press UPDATE to repair it, or launch anyway at your own risk.");
        const string exe = @"D:\Games\a.exe", gname = "Dota 2";
        yield return ("Launch.NotFound", new object[] { exe }, $"Executable not found:\n{exe}");
        yield return ("Launch.NoAppId", new object[] { gname, exe }, $"No AppID for {gname}: there is no steam_appid.txt next to\n{exe}\nand the library entry has no AppID. Set the AppID in the game settings.");
        yield return ("Launch.IniFailed", new object[] { err }, $"Failed to write steam_api.ini:\n{err}");
        yield return ("Launch.InjectFailed", new object[] { err }, $"Failed to inject into the game:\n{err}");
        yield return ("Launch.Arch.Read", new object[] { exe, err }, $"Cannot read the executable to check its architecture:\n{exe}\n{err}");
        yield return ("Launch.Arch.X86", new object[] { "a.exe" }, $"{"a.exe"} is a 32-bit (x86) executable, and this action works with 64-bit games only.");
        ushort machine = 0x01C4;
        yield return ("Launch.Arch.Other", new object[] { "a.exe", machine.ToString("X4") }, $"{"a.exe"} is neither an x86 nor an x64 executable (PE machine type 0x{machine:X4}), so SKYNET cannot launch it.");
        yield return ("Launch.X86.HookMissing", new object[] { "a.exe", "SKYNET.Hook.x86.dll" }, $"{"a.exe"} is a 32-bit game, and {"SKYNET.Hook.x86.dll"} is missing beside the launcher. The game was not started; reinstall SKYNET so the launcher folder is complete.");
        yield return ("Launch.X86.Role", new object[] { "a.exe" }, $"{"a.exe"} is a 32-bit game. The 32-bit hook runs the client role only, so it cannot be started as a dedicated server.");
        yield return ("Launch.X86.Capture", new object[] { "a.exe" }, $"{"a.exe"} is a 32-bit game. Recording network and GC traffic works with 64-bit games only: switch the capture options off in Options to launch it.");
        yield return ("Launch.Arch.NotPe", new object[] { "a.exe" }, $"{"a.exe"} is not a valid Windows executable (no PE header).");
        yield return ("CapErr.Busy", new object[0], "A capture is already running.");
        yield return ("CapErr.NoAppId", new object[] { gname }, "No AppID for " + gname + ": there is no steam_appid.txt next to the executable and the library entry has no AppID. Set the AppID in the game settings.");
        yield return ("CapErr.SteamFirst", new object[0], "Start Steam and sign in first.");
        yield return ("CapErr.Running", new object[] { gname }, gname + " is already running. Close it first (a game launched by SKYNET Steam Client or a dedicated server counts too): " + "a capture has to start the game itself so the recorders are in place from the beginning.");
        yield return ("CapErr.Nothing", new object[0], "Nothing to record: turn on Game Coordinator capture or Network capture.");
        yield return ("CapErr.Unreachable", new object[] { "http://10.0.0.5:5000/" }, "The SKYNET server at " + "http://10.0.0.5:5000/" + " is not reachable: the capture is stored on the server.");
        yield return ("CapErr.NoHook", new object[0], "SKYNET.Hook.dll is missing beside the launcher.");
        yield return ("CapErr.StartFailed", new object[] { err }, "The capture could not start: " + err);
        yield return ("CapErr.NoGame", new object[] { gname }, "Steam did not start " + gname + " within 2 minutes.");
        yield return ("CapErr.Inject", new object[] { err }, "The recorders could not be injected: " + err);
    }

    private static void MessageChecks()
    {
        Loc.SetLanguage("en");
        // ---- LocText itself
        var lt = new LocText("Apply.GameRunning", "dota2.exe");
        Loc.SetLanguage("es"); var ltEs = lt.Display; var ltEn = lt.English; Loc.SetLanguage("en");
        Check(lt.English == lt.Display && lt.Display == "Close the game or the dedicated server first (dota2.exe is running)." && ltEn == lt.English && ltEs == "Cierra primero el juego o el servidor dedicado (dota2.exe est\u00e1 en ejecuci\u00f3n).", "messages: a LocText renders English in English, Spanish in Spanish, and .English is English whatever the language is");
        var nested = new LocText("Guard.SteamBlocked", new LocText("Acf.NoChange").LowerFirst());
        Loc.SetLanguage("es"); var nEs = nested.Display; Loc.SetLanguage("en");
        Check(nested.English == "steam's state file already says this version. Nothing was changed." && nEs == "El archivo de estado de Steam ya indica esta versi\u00f3n. No se cambi\u00f3 nada." && nested.Display == nested.English, "messages: a message inside a message renders in the outer language; the lower-casing of a clause is an English-only rule");
        Check(LocText.Literal("Server says {0}").English == "Server says {0}" && LocText.Literal("Server says {0}").Display == "Server says {0}" && new LocText("No.Such.Key", 1).Display == "No.Such.Key" && new LocText("Apply.NoSpace").English.Contains("{0}"), "messages: literal text is shown as written (no format applied); an unknown key never throws; missing arguments never throw");

        // ---- every coded message: the English text is the old literal byte for byte, and the Spanish one has nothing left over
        var wrong = new List<string>(); var leftovers = new List<string>(); var seen = new HashSet<string>(); var count = 0;
        foreach (var (key, args, old) in OldMessages())
        {
            count++; seen.Add(key);
            var english = new LocText(key, args).English;
            Loc.SetLanguage("es"); var spanish = new LocText(key, args).Display; Loc.SetLanguage("en");
            if (english != old) wrong.Add(key + ": \"" + english + "\" != \"" + old + "\"");
            if (spanish == english || spanish.Contains('{') || spanish.Contains('}') || EnglishLeftovers.IsMatch(Regex.Replace(spanish, @"game\\dota\\steam\.inf|<game>|\b(Steam|SKYNET|UPDATE|SizeOnDisk|steamwebhelper|appmanifest|steam\.inf|steam_api\.ini)\b", ""))) leftovers.Add(key + ": " + spanish);
        }
        Check(count >= 110 && wrong.Count == 0, "messages: all " + count + " coded messages keep the old English text byte for byte (rebuilt from the replaced literals)" + (wrong.Count == 0 ? "" : " (" + string.Join(" | ", wrong) + ")"));
        Check(leftovers.Count == 0, "messages: every one reads Spanish with no English word or {placeholder} left" + (leftovers.Count == 0 ? "" : " (" + string.Join(" | ", leftovers) + ")"));
        var l2b = Loc.EnglishTable.Keys.Where(k => k.StartsWith("Apply.") || k.StartsWith("Guard.") || k.StartsWith("Acf.") || k.StartsWith("Unfinished.") || k.StartsWith("Launch.") || k.StartsWith("CapErr.")).ToList();
        var untested = l2b.Where(k => !seen.Contains(k)).ToList();
        Check(untested.Count == 0, "messages: every key of the apply / guard / state-file / unfinished / launch / capture groups is covered by the old-text table" + (untested.Count == 0 ? "" : " (not covered: " + string.Join(", ", untested) + ")"));

        // ---- the real producers: result, guard, notice, state file, unfinished record, launch and capture errors
        var r = ApplyResult.Coded(ApplyOutcome.NoNetwork, "Apply.NoNetwork", true);
        Loc.SetLanguage("es"); var rEs = r.Display; var pr = new ApplyProgress { Notice = "The server's file list changed; comparing again.", NoticeKey = "Apply.Notice.Changed" }; var prEs = pr.NoticeDisplay; Loc.SetLanguage("en");
        Check(r.Message == "Cannot reach the server." && r.Resumable && rEs == "No se puede conectar con el servidor." && pr.NoticeDisplay == pr.Notice && prEs == "La lista de archivos del servidor cambi\u00f3; comparando de nuevo."
              && new ApplyProgress { Notice = "free text" }.NoticeDisplay == "free text" && new ApplyProgress { Notice = "english", NoticeKey = "No.Such.Key" }.NoticeDisplay == "english", "messages: ApplyResult and the progress notice keep the English text and render the key; no key or an unknown key shows the English text");
        var g = VersionGuard.Evaluate(7010, 0, 0, 7007, 0);
        Loc.SetLanguage("es"); var gEs = Guarded(g); Loc.SetLanguage("en");
        Check(g.Verdict == GuardVerdict.LocalNewer && g.Message == "Your install (7010) is newer than the server's (7007). SKYNET does not install older versions." && g.MessageKey == "Guard.LocalNewer" && gEs == "Tu instalaci\u00f3n (7010) es m\u00e1s nueva que la del servidor (7007). SKYNET no instala versiones anteriores.", "messages: VersionGuard keeps its English Message and carries its key");

        var acf = SteamAcfPatcher.Compute("not an acf file", new SteamInfo(1, new List<SteamDepotInfo>()), 1);
        Loc.SetLanguage("es"); var acfEs = acf.ReasonText.Display; Loc.SetLanguage("en");
        Check(acf.Status == AcfPatchStatus.Refused && acf.Reason == "Steam's state file could not be read." && acfEs == "No se pudo leer el archivo de estado de Steam.", "messages: a state-file refusal keeps its English Reason and renders in Spanish");

        var dir = Path.Combine(Path.GetTempPath(), "skynet-i18n-l2b-" + System.Diagnostics.Process.GetCurrentProcess().Id);
        try
        {
            string Exe(string state)
            {
                var root = Path.Combine(dir, state);
                Directory.CreateDirectory(Path.Combine(root, "game", "dota"));
                File.WriteAllText(Path.Combine(root, "game", "dota", "steam.inf"), "ClientVersion=7007");
                InstallRecord.WriteHeader(root, 570, new InstallHeader { State = state });
                return Path.Combine(root, "game", "bin", "win64", "dota2.exe");
            }
            var nl = Environment.NewLine;
            var up = InstallRecord.UnfinishedText(Exe("updating")); var rep = InstallRecord.UnfinishedText(Exe("needs-repair")); var none = InstallRecord.UnfinishedText(Exe("clean"));
            Loc.SetLanguage("es"); var upEs = up!.Display; var repEs = rep!.Display; Loc.SetLanguage("en");
            Check(none == null && InstallRecord.UnfinishedMessage(Exe("updating")) == "The update from the server was not finished, so the game files are a mix of two versions." + nl + "Open the game's settings and press UPDATE to finish it, or launch anyway at your own risk."
                  && InstallRecord.UnfinishedMessage(Exe("needs-repair")) == "A file could not be restored after a failed update, so the game needs a repair." + nl + "Open the game's settings and press UPDATE to repair it, or launch anyway at your own risk."
                  && upEs.StartsWith("La actualizaci\u00f3n desde el servidor no se termin\u00f3") && upEs.Contains(nl) && repEs.StartsWith("No se pudo restaurar un archivo") && !EnglishLeftovers.IsMatch(upEs + repEs),
                "messages: the unfinished-update text keeps its English (nothing of it is stored) and renders in Spanish for both states");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        // launch and capture errors: through the real producers, with files that do not exist or are not executables
        var missing = Path.Combine(Path.GetTempPath(), "skynet-i18n-no-such-" + System.Diagnostics.Process.GetCurrentProcess().Id, "game.exe");
        var lr = new GameLauncher().Launch(new GameEntry { Name = "Zed", ExecutablePath = missing }, new AppConfig(), null);
        Loc.SetLanguage("es"); var lrEs = lr.ErrorDisplay; Loc.SetLanguage("en");
        Check(!lr.Success && lr.Error == "Executable not found:\n" + missing && lr.ErrorDisplay == lr.Error && lrEs == "No se encontr\u00f3 el ejecutable:\n" + missing && LaunchResult.Fail("plain").ErrorDisplay == "plain", "messages: a launch failure keeps its English Error (log) and shows Spanish in the dialog; a plain text shows as written");
        var pre = new RealSteamCapture().Preflight(new GameEntry { Name = "Zed", ExecutablePath = missing });
        var junk = Path.Combine(Path.GetTempPath(), "skynet-i18n-junk-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".exe");
        string? junkEn = null, junkEs = null;
        try
        {
            File.WriteAllText(junk, "not a pe file");
            var t = GameLauncher.CheckX64Text(junk); junkEn = t?.English; Loc.SetLanguage("es"); junkEs = t?.Display; Loc.SetLanguage("en");
            Check(GameLauncher.CheckX64(junk) == junkEn && junkEn == Path.GetFileName(junk) + " is not a valid Windows executable (no PE header)." && junkEs == Path.GetFileName(junk) + " no es un ejecutable de Windows v\u00e1lido (sin encabezado PE).", "messages: the architecture check keeps its English text and has a Spanish one");
        }
        finally { try { File.Delete(junk); } catch { } }
        Check(pre != null && pre.English == "Executable not found:\n" + missing, "messages: the capture pre-check keeps its English text");

        // the architecture gate picks the hook build from the PE header (synthetic headers, no game file)
        var peDir = Path.Combine(Path.GetTempPath(), "skynet-i18n-pe-" + System.Diagnostics.Process.GetCurrentProcess().Id);
        try
        {
            Directory.CreateDirectory(peDir);
            byte[] Pe(ushort machine, bool clr, uint corFlags)
            {
                var b = new byte[0x400]; b[0] = 0x4D; b[1] = 0x5A; BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
                BitConverter.GetBytes(0x00004550).CopyTo(b, 0x80); BitConverter.GetBytes(machine).CopyTo(b, 0x84); BitConverter.GetBytes((ushort)1).CopyTo(b, 0x86);
                BitConverter.GetBytes((ushort)0xE0).CopyTo(b, 0x94);                       // SizeOfOptionalHeader (PE32)
                BitConverter.GetBytes((ushort)0x10B).CopyTo(b, 0x98); BitConverter.GetBytes(16u).CopyTo(b, 0x98 + 92);
                if (clr) { BitConverter.GetBytes(0x1000u).CopyTo(b, 0x98 + 96 + 14 * 8); BitConverter.GetBytes(72u).CopyTo(b, 0x98 + 96 + 14 * 8 + 4); }
                var sec = 0x98 + 0xE0; BitConverter.GetBytes(0x200u).CopyTo(b, sec + 8); BitConverter.GetBytes(0x1000u).CopyTo(b, sec + 12); BitConverter.GetBytes(0x200u).CopyTo(b, sec + 16); BitConverter.GetBytes(0x200u).CopyTo(b, sec + 20);
                BitConverter.GetBytes(corFlags).CopyTo(b, 0x200 + 16);                      // IMAGE_COR20_HEADER.Flags
                return b;
            }
            HookArch ArchOf(string name, byte[] bytes, out bool ok) { var f = Path.Combine(peDir, name); File.WriteAllBytes(f, bytes); var e = GameLauncher.CheckArch(f, out var arch); ok = e == null; return arch; }
            var a64 = ArchOf("a64.exe", Pe(0x8664, false, 0), out var ok64);
            var a86 = ArchOf("a86.exe", Pe(0x014C, false, 0), out var ok86);
            var aAny = ArchOf("any.exe", Pe(0x014C, true, 1), out var okAny);          // managed Any CPU: runs as a 64-bit process
            var a32req = ArchOf("req.exe", Pe(0x014C, true, 3), out var ok32);         // managed x86 / Prefer 32-bit
            ArchOf("arm.exe", Pe(0x01C4, false, 0), out var okArm);
            Check(ok64 && a64 == HookArch.X64 && ok86 && a86 == HookArch.X86 && okAny && aAny == HookArch.X64 && ok32 && a32req == HookArch.X86 && !okArm, "gate: the PE header picks the x64 or the x86 hook (a managed Any CPU exe gets x64), anything else is refused");
            var x86Game = new GameEntry { Name = "Zed", ExecutablePath = Path.Combine(peDir, "a86.exe") };
            var cfg = new AppConfig();
            var dedicated = GameLauncher.CheckX86Launch(x86Game, cfg, null, new LaunchOptions { Role = "dedicated", ObserveOnly = true });
            var client = GameLauncher.CheckX86Launch(x86Game, cfg, null, new LaunchOptions { Role = "client", ObserveOnly = true });
            Loc.SetLanguage("es"); var dedEs = dedicated?.Display; Loc.SetLanguage("en");
            Check(dedicated != null && dedicated.English.Contains("client role only") && dedEs != null && dedEs != dedicated.English && client == null, "gate: a 32-bit game is refused as a dedicated server (English and Spanish text) and accepted as a client");
        }
        finally { try { Directory.Delete(peDir, true); } catch { } }

        // diagnostics: every problem verdict, in English as before (verdict.json) and in Spanish for the dialog
        var th = new DiagThresholds();
        var bad = new List<string>(); var shown = 0;
        foreach (var (name, facts, wantSummary) in VerdictCases())
        {
            var v = RunVerdict.Classify(facts, th);
            Loc.SetLanguage("es");
            var sumEs = v.SummaryDisplay; var evEs = v.Evidence.Select(v.EvidenceDisplay).ToList();
            var problem = ProblemTextOf(v);
            Loc.SetLanguage("en");
            var sumEn = v.SummaryDisplay;
            shown++;
            if (v.Summary != wantSummary || sumEn != v.Summary) bad.Add(name + " summary en: " + v.Summary);
            if (v.SummaryText == null || sumEs == v.Summary || EnglishLeftovers.IsMatch(Regex.Replace(sumEs, @"\b(Workshop|hook|GC|UGC|CPU|DLL|IsHungAppWindow|STALL-GAP|SHIM-WARN)\b", ""))) bad.Add(name + " summary es: " + sumEs);
            for (var i = 0; i < v.Evidence.Count; i++)
                if (v.EvidenceText.ContainsKey(v.Evidence[i]) && (evEs[i] == v.Evidence[i] && !v.Evidence[i].StartsWith("log: ") && !Regex.IsMatch(v.Evidence[i], @"^CPU [\d.?]+ % of one core$") && !v.Evidence[i].StartsWith("exit code") || evEs[i].Contains('{'))) bad.Add(name + " evidence es: " + evEs[i]);
            if (!problem.Contains(sumEs)) bad.Add(name + " dialog es");
        }
        Check(shown >= 11 && bad.Count == 0, "messages: " + shown + " problem verdicts keep their English summary (verdict.json) and read Spanish in the dialog and on the card, evidence lines included" + (bad.Count == 0 ? "" : " (" + string.Join(" | ", bad) + ")"));
        var lines = new RunFacts { RootAlive = false, ExitCode = unchecked((int)0xC0000005), ExitAtMs = 3000, EndAtMs = 3000, NowMs = 9000, LastLines = new List<string> { "shim: boom {0} \"x\"" } };
        var vv = RunVerdict.Classify(lines, th);
        Loc.SetLanguage("es"); var ev2 = vv.Evidence.Select(vv.EvidenceDisplay).ToList(); Loc.SetLanguage("en");
        Check(vv.Evidence.Contains("log: shim: boom {0} \"x\"") && ev2.Contains("registro: shim: boom {0} \"x\"") && ev2[0] == "c\u00f3digo de salida 0xC0000005", "messages: log lines in the evidence keep their own text (braces and quotes included) behind the translated prefix");
        var tamper = new VerdictResult { Summary = "english", SummaryText = new LocText("No.Such.Key") };
        Check(new VerdictResult { Summary = "plain" }.SummaryDisplay == "plain" && new VerdictResult { Evidence = { "raw" } }.EvidenceDisplay("raw") == "raw" && tamper.SummaryDisplay == "No.Such.Key", "messages: a verdict without a code shows its text as written");

        Loc.SetLanguage("en");
    }

    private static string Guarded(GuardResult g) => new LocText(g.MessageKey, g.MessageArgs).Display;

    private static string ProblemTextOf(VerdictResult v) => MainWindow.ProblemText(v, "Zed", false);

    // Synthetic facts for each problem state, with the English summary the classifier wrote before the codes existed.
    private static IEnumerable<(string Name, RunFacts Facts, string Summary)> VerdictCases()
    {
        yield return ("crashed", new RunFacts { RootAlive = false, ExitCode = unchecked((int)0xC0000005), ExitAtMs = 3000, EndAtMs = 3000, NowMs = 9000 }, "crashed: exit code 0xC0000005 after 3 s");
        yield return ("crashed-fatal", new RunFacts { RootAlive = false, ExitCode = 1, ExitAtMs = 5500, EndAtMs = 5500, NowMs = 20000, FatalLines = { "fatal: x" } }, "crashed: the hook logged a fatal error after 5.5 s");
        yield return ("protected", new RunFacts { RootAlive = false, ExitCode = 0, ExitAtMs = 2000, EndAtMs = 2000, NowMs = 20000, ProtectedExe = true }, "this game closed by itself within seconds of starting and carries a protection section; this is not supported");
        yield return ("hung", new RunFacts { NowMs = 90000, HungWindowMs = 20000, CpuPercent = 0.5, LogIdleMs = 30000 }, "hung: window not responding for 20 s, CPU 0.5 %");
        yield return ("hung-gap", new RunFacts { NowMs = 90000, HungWindowMs = 20000, CpuPercent = 40, LogIdleMs = 100, OpenStallGapMs = 15000, HungGhost = true }, "hung: window not responding for 20 s, CPU 40.0 %");
        yield return ("not-responding", new RunFacts { NowMs = 90000, HungWindowMs = 20000, CpuPercent = 40, LogIdleMs = 100 }, "not-responding (may be loading): window not responding for 20 s, CPU 40.0 %");
        yield return ("unknown", new RunFacts { NowMs = 90000, HungWindowMs = 20000, WindowsUnprobeable = true, CpuPercent = 0.1, LogIdleMs = 30000 }, "window state unknown: the game runs elevated, its windows cannot be probed from this launcher");
        yield return ("no-server", new RunFacts { NowMs = 40000, ServerFailMs = { 38000, 39000, 39500 }, ServerFailSamples = { "a", "b", "c" } }, "no-server: 3 failed server calls within 30 s");
        yield return ("no-session", new RunFacts { NowMs = 60000, FirstHookLineMs = 1000, ArmedSeen = true, SessionOkSeen = false }, "no-server: no session with the server 59 s after the hook started");
        yield return ("no-gc", new RunFacts { NowMs = 60000, GcSendFirstMs = 10000, SessionOkSeen = true, FirstHookLineMs = 1000, ArmedSeen = true }, "no-gc: no answer from the game coordinator in 20 s");
        yield return ("ugc", new RunFacts { NowMs = 60000, UgcFailMs = { 58000, 59000, 59500 }, UgcFailSamples = { "u1", "u2", "u3" }, SessionOkSeen = true, FirstHookLineMs = 1000, ArmedSeen = true }, "ugc-failure: 3 failed Workshop calls within 60 s");
        yield return ("stalled-gap", new RunFacts { NowMs = 60000, OpenStallGapMs = 15000, SessionOkSeen = true, FirstHookLineMs = 1000, ArmedSeen = true, LogIdleMs = 100 }, "stalled: the game thread made no frame call for 15 s; may be a long load");
        yield return ("stalled-idle", new RunFacts { NowMs = 200000, CpuPercent = 0.4, LogIdleMs = 100000, SessionOkSeen = true, FirstHookLineMs = 1000, ArmedSeen = true }, "stalled: no activity for 100 s (CPU 0.4 %); may be a long load");
        yield return ("hook-silent", new RunFacts { NowMs = 60000, HitsEverSeen = true, HitsStaleMs = 30000, SessionOkSeen = true, FirstHookLineMs = 1000, ArmedSeen = true, LogIdleMs = 100 }, "hook-silent: the hook has not refreshed its hits file for 30 s");
        yield return ("exited-early", new RunFacts { RootAlive = false, ExitCode = 3, ExitAtMs = 4000, EndAtMs = 4000, NowMs = 20000 }, "exited-early: the game ended after 4 s without the hook ever arming");
        yield return ("failed-to-start", new RunFacts { RootAlive = false, ExitCode = unchecked((int)0xC0000142), ExitAtMs = 1000, EndAtMs = 1000, NowMs = 20000 }, "exited-early: failed to start (a DLL could not initialise, exit code 0xC0000142)");
    }

    // ---- lint extensions (called from the source scan)

    // The statements that put text in front of a person (the same list the dialog/label lint uses); the i18n-ignore marker is not honoured on a line that has one.
    private static readonly Regex Sink = new("(Dialog\\.(?:Info|Confirm)\\s*\\(|MessageBox\\.Show\\s*\\(|\\.Text\\s*=(?!=)|\\.Content\\s*=(?!=)|\\bToolTip\\s*=(?!=)|AutomationProperties\\.SetName|Items\\.Add\\s*\\(|\\.Header\\s*=(?!=)|\\.Title\\s*=(?!=)|\\.DiagStatus\\s*=(?!=)|SetDiagStatus\\s*\\(|(?:^|,\\s*)(?:Text|Content|ToolTip|Title|Header)\\s*=(?!=)|\\bSet(?:Tool)?Tip\\s*\\(|\\bSet(?:Status|Detail)\\s*\\()");

    // A field that carries a message to the window or the log of the update, launch and diagnostics layers.
    private static readonly Regex MessageAssign = new("\\b(Detail|Message|Reason|Notice|Error|Headline|Summary|Hint|Text)\\s*=\\s*\\$?\"");

    // Statements that are logs or exception texts: English by design (logs, DiagMarkers, ex.Message that only travels as an argument).
    private static readonly Regex NotUserText = new("\\bLogLine\\s*\\(|\\bnew\\s+\\w*Exception\\s*\\(|\\bbase\\s*\\(|\\b[Ll]og\\s*\\(|\\bLogToFile\\s*\\(|_lastReplan\\s*=|DiagMarkers|ILogger|Debug\\.|Trace\\.");

    /// <summary>Splits C# at ; { } outside of string and char literals, so a literal that holds one of them (a log text) stays whole.</summary>
    private static IEnumerable<string> SplitStatements(string code)
    {
        var sb = new System.Text.StringBuilder();
        var inStr = false;
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '\n') inStr = false;   // a string never spans lines here (and the comment stripper may have cut one that holds //)
            if (inStr)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < code.Length) sb.Append(code[++i]);
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; sb.Append(c); continue; }
            if (c == '\'' && i + 2 < code.Length)
            {
                var end = code[i + 1] == '\\' ? i + 3 : i + 2;   // 'x' or '\x'
                if (end < code.Length && code[end] == '\'') { sb.Append(code, i, end - i + 1); i = end; continue; }
            }
            if (c == ';' || c == '{' || c == '}') { yield return sb.ToString(); sb.Clear(); continue; }
            sb.Append(c);
        }
        yield return sb.ToString();
    }

    /// <summary>The apply run, Steam state file, version guard, install record, launch and capture sources: nothing user-facing may be left in them except through a key.</summary>
    private static void ScanMessages(string? given)
    {
        var src = FindSrc(given);
        if (src == null) { Check(true, "scan: skipped, the project sources were not found next to the exe (pass --src <project folder>)"); return; }
        var files = new[]
        {
            "Services/Updates/ApplyRun.cs", "Services/Updates/ApplyRun.File.cs", "Services/Updates/ApplyRun.Steam.cs", "Services/Updates/SteamAcfWriter.cs", "Services/Updates/VersionGuard.cs",
            "Services/Updates/InstallRecord.cs", "Services/Updates/UpdatePlanner.cs", "Services/Updates/UpdateFileOps.cs", "Services/Updates/UpdateLayout.cs", "Services/Updates/GameBusyGuard.cs",
            "Services/GameLauncher.cs", "Services/RealSteamCapture.cs", "Services/Diag/RunVerdict.cs",
            "Services/Updates/UpdateChecker.cs", "Services/Updates/UpdateApplier.cs", "Services/Updates/SteamCloser.cs",
        };
        var bad = new List<string>();
        foreach (var rel in files)
        {
            var path = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) { bad.Add(rel + ": file not found"); continue; }
            foreach (var stmt in SplitStatements(ReadCode(path)))
            {
                var flat = Regex.Replace(stmt, "\\s+", " ").Trim();
                if (flat.Length == 0 || NotUserText.IsMatch(flat)) continue;
                var isSink = Sink.IsMatch(flat) || MessageAssign.IsMatch(flat);
                foreach (Match m in StringLiteral.Matches(flat))
                {
                    var inner = m.Value.Substring(1, m.Value.Length - 2);
                    if (KeyLiteral.IsMatch(m.Value) || inner == "SKYNET" || !Regex.IsMatch(inner, "[A-Za-z]")) continue;
                    var sentence = Regex.IsMatch(inner, "[A-Za-z]{2}") && (Regex.IsMatch(inner, "[A-Za-z]+\\s+[A-Za-z]+") || inner.EndsWith("."));
                    // text-carrying fields and sinks: one letter and one lowercase word count too (`Detail = "refused"`, `{ Text = "x" }`)
                    if (sentence || isSink) bad.Add(rel + ": " + flat);
                }
            }
        }
        Check(bad.Count == 0, "lint: no sentence-like literal, and no text assigned to a message field, left in ApplyRun*.cs, SteamAcfWriter, VersionGuard, InstallRecord, the launch and capture errors and the verdicts except through a key; logs and exception texts stay English" + (bad.Count == 0 ? "" : " (" + string.Join("; ", bad.Distinct()) + ")"));
    }

    // ---- renders: the messages in Spanish (and English) in the dialogs and states where they appear
    private static void ShotsMessages(string dir)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "skynet-i18n-l2b-shots-" + System.Diagnostics.Process.GetCurrentProcess().Id);
        try
        {
            string Exe(string state)
            {
                var root = Path.Combine(tmp, state);
                Directory.CreateDirectory(Path.Combine(root, "game", "dota"));
                File.WriteAllText(Path.Combine(root, "game", "dota", "steam.inf"), "ClientVersion=7007");
                InstallRecord.WriteHeader(root, 570, new InstallHeader { State = state });
                return Path.Combine(root, "game", "bin", "win64", "dota2.exe");
            }
            var th = new DiagThresholds();
            foreach (var lang in new[] { "es", "en" })
            {
                Loc.SetLanguage(lang);
                foreach (var scale in new[] { 1.0, 1.5 })
                {
                    var sfx = "-" + lang + "-" + (int)(scale * 100) + ".png";
                    void Dlg(string file, string title, string text, string ok, bool cancel = true)
                    {
                        var d = Dialog.ForPicture(title, text, ok);
                        d.WindowStartupLocation = WindowStartupLocation.Manual; d.Left = 40; d.Top = 40; d.Show();
                        Snap(d, Path.Combine(dir, file + sfx), scale); d.Close();
                    }
                    // the Play button's dialog for an unfinished update ("LAUNCH ANYWAY"), both states of the record
                    Dlg("play-unfinished-updating", Loc.T("Play.UnfinishedTitle"), InstallRecord.UnfinishedText(Exe("updating"))!.Display, Loc.T("Play.LaunchAnyway"));
                    Dlg("play-unfinished-needs-repair", Loc.T("Play.UnfinishedTitle"), InstallRecord.UnfinishedText(Exe("needs-repair"))!.Display, Loc.T("Play.LaunchAnyway"));
                    // "Problem detected": a crash, a hang and a failed start, composed by the real function of the main window
                    foreach (var (name, facts, _) in VerdictCases().Where(c => c.Name == "crashed" || c.Name == "hung-gap" || c.Name == "failed-to-start" || c.Name == "no-gc"))
                    {
                        var v = RunVerdict.Classify(facts, th);
                        if (name == "failed-to-start") v.EvidenceText.Clear();
                        Dlg("problem-" + name, Loc.T("Problem.Title"), MainWindow.ProblemText(v, "Dota 2", name == "no-gc") + "\n" + Loc.T("Problem.Saved"), Loc.T("Problem.Open"));
                    }
                    // a launch that failed before the game started
                    Dlg("launch-failed-x86", Loc.T("Dlg.LaunchFailed"), new LocText("Launch.Arch.X86", "game.exe").Display, Loc.T("Common.Ok"));
                    Dlg("launch-failed-noappid", Loc.T("Dlg.LaunchFailed"), new LocText("Launch.NoAppId", "Dota 2", @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe").Display, Loc.T("Common.Ok"));
                    // apply failures in the UPDATES block (the window shows result.Display)
                    foreach (var (name, result) in new[]
                    {
                        ("no-space", ApplyResult.Coded(ApplyOutcome.NotEnoughSpace, "Apply.NextFileSpace", true, "5.4 GB", @"D:\", "1.1 GB")),
                        ("in-use", ApplyResult.Coded(ApplyOutcome.FileInUse, "Apply.InUse", true, "game/dota/pak01_dir.vpk")),
                        ("steam-failed", ApplyResult.Coded(ApplyOutcome.SteamRecordFailed, "Apply.AcfFailed.Updated", true, new LocText("Acf.InUse").LowerFirst())),
                        ("link", ApplyResult.Coded(ApplyOutcome.UnsafePath, "Apply.LinkWhileUpdating", true, "game/dota/maps/dota.vpk")),
                    })
                    {
                        var w = NewDotaSettings(); w.Show(); Flush();
                        var last = Case("available-many");
                        w.ShowDesignState(last, () => result.Display, null, false);
                        FindScrollViewer(w)?.ScrollToEnd();
                        Flush();
                        Snap(w, Path.Combine(dir, "apply-failure-" + name + sfx), scale); w.Close();
                    }
                    // the comparison notice under a running update
                    var notice = new ApplyProgress { Phase = ApplyPhase.Comparing, Notice = "x", NoticeKey = "Apply.Notice.FirstCompare" };
                    var wn = NewDotaSettings(); wn.Show(); Flush();
                    wn.ShowDesignState(Case("available-many"), () => Loc.T("Upd.Comparing"), () => notice.NoticeDisplay, true);
                    FindScrollViewer(wn)?.ScrollToEnd();
                    Flush();
                    Snap(wn, Path.Combine(dir, "apply-notice" + sfx), scale); wn.Close();
                }
            }
        }
        finally { Loc.SetLanguage("en"); try { Directory.Delete(tmp, true); } catch { } }
    }
}
