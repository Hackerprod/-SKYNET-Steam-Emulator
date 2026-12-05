using System.Globalization;
using System.IO.Compression;
using System.Net;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Part of `--verify-workshop`: the steamcmd resolver (order, admin path validation, saved setting, messages) and the provisioner
// (fake downloader and fake runner only: no network, no real steamcmd).
public sealed partial class SteamApiStateService
{
    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public int Calls;
        public ManualResetEventSlim? Hold { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Hold?.Wait(TimeSpan.FromSeconds(10), cancellationToken);
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class StallStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Thread.Sleep(Timeout.Infinite); return 0; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private static byte[] MakeZip(params (string Name, byte[] Data)[] entries)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            foreach (var (name, data) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(data, 0, data.Length);
            }
        }

        return memory.ToArray();
    }

    private static byte[] FakeExe(int size = 4096)
    {
        var data = new byte[size];
        data[0] = (byte)'M';
        data[1] = (byte)'Z';
        return data;
    }

    private static void RunSteamCmdResolverChecks(string work, Action<bool, string> check)
    {
        var root = Path.Combine(work, "sc");
        Directory.CreateDirectory(root);

        // ---- resolver order ----
        var explicitExe = Path.Combine(root, "explicit", "steamcmd.exe");
        var savedExe = Path.Combine(root, "saved", "steamcmd.exe");
        var managedFolder = Path.Combine(root, "data", "steamcmd");
        var pathDir = Path.Combine(root, "pathdir");
        var pathExe = Path.Combine(pathDir, "steamcmd.exe");
        var legacyExe = Path.Combine(root, "legacy", "steamcmd.exe");
        var settings = Path.Combine(root, "data", "steamcmd-path.json");
        foreach (var f in new[] { explicitExe, savedExe, pathExe, legacyExe, Path.Combine(managedFolder, "steamcmd.exe") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        }

        void Touch(string f) => File.WriteAllBytes(f, FakeExe());
        var clock = DateTime.UtcNow;
        SteamCmdLocator Make(string? explicitPath) => new(explicitPath, managedFolder, settings, () => pathDir + ";" + "relative;" + "\"" + Path.Combine(root, "nope") + "\"", null, legacyExe, () => clock);

        var locator = Make(explicitExe);
        check(!locator.Resolve().Found && locator.MissingMessage().Contains(managedFolder, StringComparison.OrdinalIgnoreCase), "steamcmd resolver: nothing found names the managed folder in the message");
        Touch(legacyExe);
        check(locator.Resolve().Path == legacyExe && locator.Resolve().Source == "default", "steamcmd resolver: the developer default is the last resort");
        Touch(pathExe);
        check(locator.Resolve().Path == legacyExe, "steamcmd resolver: a PATH answer is reused for a short time");
        clock += SteamCmdLocator.PathCacheTime + TimeSpan.FromSeconds(1);
        check(locator.Resolve().Path == pathExe && locator.Resolve().Source == "PATH", "steamcmd resolver: PATH comes before the developer default (relative and missing PATH entries ignored)");
        Touch(Path.Combine(managedFolder, "steamcmd.exe"));
        check(new SteamCmdLocator(null, managedFolder, settings, () => "", null, null).Resolve() is { Found: false, Unprepared: true } && locator.Resolve().Path == pathExe, "steamcmd resolver: a managed exe that never had its first run is not used yet");
        File.WriteAllText(Path.Combine(managedFolder, SteamCmdLocator.PreparedMarker), "x");
        check(locator.Resolve().Path == Path.Combine(managedFolder, "steamcmd.exe") && locator.Resolve().Source == "managed", "steamcmd resolver: the prepared managed copy comes before PATH");
        Touch(savedExe);
        check(locator.TrySetSaved(Path.GetDirectoryName(savedExe), out _) && locator.Resolve().Path == savedExe && locator.Resolve().Source == "saved", "steamcmd resolver: the saved admin path (a folder was given) comes before the managed copy");
        Touch(explicitExe);
        check(locator.Resolve().Path == explicitExe && locator.Resolve().Source == "config", "steamcmd resolver: explicit config comes first");
        File.Delete(explicitExe);
        check(locator.Resolve().Path == savedExe, "steamcmd resolver: a configured file that does not exist is skipped");
        check(Make(null).Resolve().Path == savedExe && Make(null).SavedPath == savedExe, "steamcmd resolver: the saved path survives a new resolver (it is stored on disk)");
        check(locator.TrySetSaved("", out _) && !File.Exists(settings) && locator.Resolve().Path == Path.Combine(managedFolder, "steamcmd.exe"), "steamcmd resolver: an empty value clears the saved path");

        // ---- admin path validation ----
        Touch(savedExe);
        var notepad = Path.Combine(root, "saved", "notepad.exe");
        Touch(notepad);
        var rejects = new (string Text, string Why)[]
        {
            ("steamcmd.exe", "relative"), (@"..\steamcmd.exe", "relative"), (@"saved\steamcmd.exe", "relative"), (@"\\server\share\steamcmd.exe", "UNC"), (@"//server/share/steamcmd.exe", "UNC"),
            (@"\\?\C:\steamcmd\steamcmd.exe", "extended"), (@"\\.\C:\steamcmd\steamcmd.exe", "device"), (notepad, "wrong file name"), (Path.Combine(root, "missing", "steamcmd.exe"), "missing file"),
            (Path.Combine(root, "saved", "..", "saved", "steamcmd.exe"), "dot segments"), (savedExe + ":stream", "stream"), ("C:", "drive only"), ("a\0b", "NUL"), (savedExe + "*", "wildcard"),
        };
        foreach (var (text, why) in rejects)
        {
            check(!SteamCmdLocator.TryValidate(text, null, null, out _, out var error) && error.Length > 0 && !locator.TrySetSaved(text, out _), $"steamcmd path: {why} is refused");
        }

        check(!File.Exists(settings), "steamcmd path: a refused value saves nothing");
        check(SteamCmdLocator.TryValidate("\"" + savedExe + "\"", null, null, out var accepted, out _) && accepted == savedExe, "steamcmd path: the exe is accepted (quotes trimmed)");
        check(SteamCmdLocator.TryValidate(Path.Combine(root, "saved"), null, null, out accepted, out _) && accepted == savedExe, "steamcmd path: the folder that holds the exe is accepted");

        // PATH entries that are network or device paths are never probed; a probe is reused for 30 s
        var probed = new List<string>();
        var uncLocator = new SteamCmdLocator(null, managedFolder + "-none", null, () => @"\\deadhost\share;//deadhost/share;\\?\C:\x;" + pathDir, p => { probed.Add(p); return p == pathExe; }, null, () => clock);
        var firstHit = uncLocator.Resolve();
        var probesAfterFirst = probed.Count(p => p == pathExe);
        uncLocator.Resolve();
        check(firstHit.Path == pathExe && !probed.Any(p => p.StartsWith(@"\\") || p.StartsWith("//")) && probed.Count(p => p == pathExe) == probesAfterFirst, "steamcmd resolver: UNC and device PATH entries are skipped and the PATH probe is cached");
        clock += SteamCmdLocator.PathCacheTime + TimeSpan.FromSeconds(1);
        uncLocator.Resolve();
        check(probed.Count(p => p == pathExe) > probesAfterFirst, "steamcmd resolver: the PATH probe is repeated after the cache time");

        // a damaged or hostile saved-path file never crashes and is ignored
        var badSettings = Path.Combine(root, "badsettings.json");
        foreach (var content in new[] { "{not json", "{\"path\":\"..\\\\x\\\\steamcmd.exe\"}", "{\"path\":\"\\\\\\\\srv\\\\s\\\\steamcmd.exe\"}", "{\"path\":\"" + notepad.Replace("\\", "\\\\") + "\"}", "{\"path\":5}", "[]" })
        {
            File.WriteAllText(badSettings, content);
            var damaged = new SteamCmdLocator(null, managedFolder, badSettings, () => "", null, null);
            check(damaged.SavedPath.Length == 0 && damaged.Resolve().Path == Path.Combine(managedFolder, "steamcmd.exe"), $"steamcmd resolver: an invalid saved path file is ignored ({WorkshopPathRules.Printable(content)[..Math.Min(24, content.Length)]})");
        }

        // ---- messages and Spanish ----
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("es");
            var es = UiText.Message(new SteamCmdLocator(null, managedFolder, null, () => "", _ => false, null).MissingMessage());
            check(es.StartsWith("No se encontró steamcmd. Pon steamcmd.exe en ", StringComparison.Ordinal) && es.Contains(managedFolder, StringComparison.OrdinalIgnoreCase), "steamcmd message: the missing text is translated and keeps the path");
            check(UiText.Message(SteamCmdLocator.PreparingMessage).StartsWith("steamcmd se está preparando", StringComparison.Ordinal) && UiText.Message(SteamCmdProvisioner.ReasonOffline).Contains("sin conexión", StringComparison.Ordinal) && UiText.Message("steamcmd.exe was not found there.") == "No se encontró steamcmd.exe ahí.", "steamcmd message: preparing, reasons and path errors are translated");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }

        RunSteamCmdProvisionerChecks(root, check);
    }

    private static void RunSteamCmdProvisionerChecks(string root, Action<bool, string> check)
    {
        SteamCmdProvisioner Make(string name, StubHttpHandler http, FakeRunner runner, SteamCmdGate? gate = null, CancellationToken stopping = default, Func<string, bool>? exists = null)
        {
            var folder = Path.Combine(root, name, "steamcmd");
            var locator = new SteamCmdLocator(null, folder, null, () => "", exists, null);
            return new SteamCmdProvisioner(locator, runner, gate ?? new SteamCmdGate(), () => http, null, stopping) { DownloadTimeout = TimeSpan.FromSeconds(5), BootstrapTimeout = TimeSpan.FromSeconds(5) };
        }

        static void Wait(SteamCmdProvisioner p) => p.CurrentJob?.Wait(TimeSpan.FromSeconds(20));
        static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        string Folder(string name) => Path.Combine(root, name, "steamcmd");

        // success, single flight
        var http = new StubHttpHandler { Respond = _ => Ok(MakeZip(("steamcmd.exe", FakeExe()))), Hold = new ManualResetEventSlim(false) };
        var runner = new FakeRunner();
        var ok = Make("ok", http, runner);
        check(ok.GetStatus().State == "notinstalled", "steamcmd provision: the state starts as not installed");
        var first = ok.Start();
        var second = ok.Start();
        check(first && second && ok.GetStatus().State == "downloading", "steamcmd provision: a second start while running joins the same job");
        http.Hold.Set();
        Wait(ok);
        check(http.Calls == 1 && runner.Requests.Count == 1, "steamcmd provision: single flight (one download, one bootstrap)");
        var request = runner.Requests.Count > 0 ? runner.Requests[0] : null;
        check(request != null && request.Arguments.SequenceEqual(new[] { "+quit" }) && request.ExePath.EndsWith("steamcmd.staging\\steamcmd.exe", StringComparison.OrdinalIgnoreCase) && request.Timeout == TimeSpan.FromSeconds(5), "steamcmd provision: the bootstrap is a bounded '+quit' run of the staged copy");
        check(ok.GetStatus().State == "ready" && File.Exists(Path.Combine(Folder("ok"), "steamcmd.exe")) && File.Exists(Path.Combine(Folder("ok"), SteamCmdLocator.PreparedMarker)) && !Directory.Exists(Folder("ok") + ".staging"), "steamcmd provision: the prepared copy is moved into place and staging is removed");
        check(!ok.Start() && http.Calls == 1, "steamcmd provision: nothing is downloaded when steamcmd is already usable");

        // offline
        var offline = Make("offline", new StubHttpHandler { Respond = _ => throw new HttpRequestException("no route") }, new FakeRunner());
        offline.Start();
        Wait(offline);
        var offlineMessage = offline.GetStatus().State == "failed" ? offline.GetStatus().Reason : string.Empty;
        check(offlineMessage == SteamCmdProvisioner.ReasonOffline && !Directory.Exists(Folder("offline")), "steamcmd provision: offline fails soft with the offline reason and puts nothing in place");
        var msg = offline.GetStatus().State == "failed" ? new SteamCmdLocator(null, Folder("offline")) { Provisioner = offline }.MissingMessage() : string.Empty;
        check(msg.Contains("offline", StringComparison.Ordinal) && msg.Contains(Folder("offline"), StringComparison.OrdinalIgnoreCase), "steamcmd provision: the failure message names the exact folder to copy steamcmd.exe into");
        check(offline.Start() && offline.GetStatus().State is "downloading" or "failed", "steamcmd provision: Retry starts a new job");
        Wait(offline);

        // hostile or wrong content
        void Refused(string name, Func<HttpRequestMessage, HttpResponseMessage> respond, string reason, string label)
        {
            var handler = new StubHttpHandler { Respond = respond };
            var r = new FakeRunner();
            var p = Make(name, handler, r);
            p.Start();
            Wait(p);
            var status = p.GetStatus();
            check(status.State == "failed" && status.Reason == reason && r.Requests.Count == 0 && !Directory.Exists(Folder(name)) && !File.Exists(Path.Combine(root, name, "evil.exe")) && !Directory.Exists(Folder(name) + ".staging"), $"steamcmd provision: {label}");
        }

        Refused("trav1", _ => Ok(MakeZip(("../evil.exe", FakeExe()))), SteamCmdProvisioner.ReasonInvalid, "a zip entry that escapes the folder is refused");
        Refused("trav2", _ => Ok(MakeZip(("sub/steamcmd.exe", FakeExe()))), SteamCmdProvisioner.ReasonInvalid, "an entry in a sub folder is refused");
        Refused("trav3", _ => Ok(MakeZip(("steamcmd.exe", FakeExe()), ("extra.dll", FakeExe()))), SteamCmdProvisioner.ReasonInvalid, "more than the single expected entry is refused");
        Refused("wrong1", _ => Ok(new byte[] { 1, 2, 3, 4, 5 }), SteamCmdProvisioner.ReasonInvalid, "content that is not a zip is refused");
        Refused("wrong2", _ => Ok(MakeZip(("steamcmd.exe", new byte[4096]))), SteamCmdProvisioner.ReasonInvalid, "an entry that is not an executable is refused");
        Refused("wrong3", _ => new HttpResponseMessage(HttpStatusCode.Found), SteamCmdProvisioner.ReasonOffline, "a redirect or an error status is a failed download");
        Refused("big1", _ => Ok(new byte[(int)SteamCmdProvisioner.MaxZipBytes + 1]), SteamCmdProvisioner.ReasonTooLarge, "an oversize download is refused");
        Refused("big2", _ => Ok(MakeZip(("steamcmd.exe", new byte[(int)SteamCmdProvisioner.MaxExeBytes + 1024]))), SteamCmdProvisioner.ReasonTooLarge, "an archive that expands beyond the cap is refused");

        // a body that stalls after the headers must still end: by the timeout, and quickly by a stop
        var stall = new StubHttpHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallStream()) } };
        var stalled = Make("stall", stall, new FakeRunner());
        stalled.DownloadTimeout = TimeSpan.FromSeconds(1);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        stalled.Start();
        Wait(stalled);
        check(stalled.GetStatus().State == "failed" && stalled.GetStatus().Reason == SteamCmdProvisioner.ReasonTimeout && watch.Elapsed < TimeSpan.FromSeconds(10), "steamcmd provision: a download that stalls after the headers fails by the timeout");
        using var stopStall = new CancellationTokenSource();
        var stoppable = Make("stall2", stall, new FakeRunner(), null, stopStall.Token);
        stoppable.DownloadTimeout = TimeSpan.FromSeconds(60);
        watch.Restart();
        stoppable.Start();
        Thread.Sleep(300);
        stopStall.Cancel();
        Wait(stoppable);
        check(stoppable.GetStatus().Reason == SteamCmdProvisioner.ReasonStopping && watch.Elapsed < TimeSpan.FromSeconds(10), "steamcmd provision: a stop ends a stalled download quickly");

        // bootstrap failures
        var failRunner = new FakeRunner { Behavior = _ => new WorkshopProcessResult(1, false, false, string.Empty) };
        var bad = Make("firstrun", new StubHttpHandler { Respond = _ => Ok(MakeZip(("steamcmd.exe", FakeExe()))) }, failRunner);
        bad.Start();
        Wait(bad);
        check(bad.GetStatus().Reason == SteamCmdProvisioner.ReasonFirstRun && !File.Exists(Path.Combine(Folder("firstrun"), "steamcmd.exe")) && !Directory.Exists(Folder("firstrun") + ".staging"), "steamcmd provision: a failed first run leaves no half-installed steamcmd");
        var busyGate = new SteamCmdGate();
        busyGate.TryEnter();
        var busy = Make("busy", new StubHttpHandler { Respond = _ => Ok(MakeZip(("steamcmd.exe", FakeExe()))) }, new FakeRunner(), busyGate);
        busy.Start();
        Wait(busy);
        check(busy.GetStatus().Reason == SteamCmdProvisioner.ReasonBusy, "steamcmd provision: the bootstrap waits for the shared steamcmd gate (busy is reported)");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stopped = Make("stop", new StubHttpHandler { Respond = _ => Ok(MakeZip(("steamcmd.exe", FakeExe()))) }, new FakeRunner(), null, cancelled.Token);
        stopped.Start();
        Wait(stopped);
        check(stopped.GetStatus().Reason == SteamCmdProvisioner.ReasonStopping, "steamcmd provision: a stopping server cancels the download");

        // copied by hand: only the first run is missing, no download
        var handFolder = Folder("hand");
        Directory.CreateDirectory(handFolder);
        File.WriteAllBytes(Path.Combine(handFolder, "steamcmd.exe"), FakeExe());
        var handHttp = new StubHttpHandler();
        var handRunner = new FakeRunner();
        var hand = Make("hand", handHttp, handRunner);
        hand.Start();
        Wait(hand);
        check(handHttp.Calls == 0 && handRunner.Requests.Count == 1 && hand.GetStatus().State == "ready" && File.Exists(Path.Combine(handFolder, SteamCmdLocator.PreparedMarker)), "steamcmd provision: an exe copied into the managed folder is only prepared, never downloaded again");

        // atomic placement into an existing folder: nothing is overwritten, the exe lands last
        var staging = Path.Combine(root, "inst", "steamcmd.staging");
        var target = Path.Combine(root, "inst", "steamcmd");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(staging, "steamcmd.exe"), "new");
        File.WriteAllText(Path.Combine(staging, "other.dll"), "new");
        File.WriteAllText(Path.Combine(target, "other.dll"), "keep");
        SteamCmdProvisioner.Install(staging, target);
        check(File.ReadAllText(Path.Combine(target, "steamcmd.exe")) == "new" && File.ReadAllText(Path.Combine(target, "other.dll")) == "keep", "steamcmd provision: placing into an existing folder never overwrites a file there");
        var staging2 = Path.Combine(root, "inst2", "steamcmd.staging");
        Directory.CreateDirectory(staging2);
        File.WriteAllText(Path.Combine(staging2, "steamcmd.exe"), "whole");
        SteamCmdProvisioner.Install(staging2, Path.Combine(root, "inst2", "steamcmd"));
        check(File.ReadAllText(Path.Combine(root, "inst2", "steamcmd", "steamcmd.exe")) == "whole" && !Directory.Exists(staging2), "steamcmd provision: a new folder is put in place with one rename");
    }
}
