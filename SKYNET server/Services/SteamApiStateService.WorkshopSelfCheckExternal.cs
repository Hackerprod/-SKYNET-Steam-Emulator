using System.Diagnostics;
using System.Net;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Second half of `--verify-workshop`: steamcmd service with a fake runner, outbound allowlist and metadata client with a
// stub handler, and the real process runner (timeout, tree kill, no shell).
public sealed partial class SteamApiStateService
{
    private sealed class FakeRunner : IWorkshopProcessRunner
    {
        public Func<WorkshopProcessRequest, WorkshopProcessResult> Behavior { get; set; } = _ => new WorkshopProcessResult(0, false, false, string.Empty);
        public List<WorkshopProcessRequest> Requests { get; } = new();

        public WorkshopProcessResult Run(WorkshopProcessRequest request)
        {
            Requests.Add(request);
            return Behavior(request);
        }
    }

    private sealed class MemoryLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private static void WriteTree(string jobDirectory, ulong id, params (string Name, string Content)[] files)
    {
        var content = SteamCmdService.ExpectedContentDirectory(jobDirectory, id);
        Directory.CreateDirectory(content);
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(content, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }

    private static void RunSteamCmdChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, Func<ulong> owner, Action<bool, string> check)
    {
        foreach (var bad in new[] { "12; calc", "../x", "", "   ", "123456789012345678901", "0", " 12", "-5", "99999999999999999999", "12 34", "1e5", "\u0661\u0662", "12\n" })
        {
            check(!SteamCmdService.TryParseItemId(bad, out _), $"steamcmd: id '{WorkshopPathRules.Printable(bad)}' is refused");
        }

        check(SteamCmdService.TryParseItemId("855965029", out var parsed) && parsed == 855965029UL && SteamCmdService.TryParseItemId("0855965029", out var padded) && padded == 855965029UL, "steamcmd: a numeric id is parsed and re-formatted");

        var import = new WorkshopImportService(factory, storage, owner);
        var runner = new FakeRunner();
        var logger = new MemoryLogger();
        var existingExe = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe";
        var options = new SteamCmdOptions { ExePath = existingExe, Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 };
        var service = new SteamCmdService(import, options, runner, logger);
        const ulong id = 4_100_001;
        WorkshopImportRequest Meta() => new() { Title = "Fetched" };

        check(service.Fetch(false, 570, "4100001", Meta()).Outcome == SteamCmdOutcome.NotAllowed && runner.Requests.Count == 0, "steamcmd: refused for a non-admin, nothing started");
        check(service.Fetch(true, 480, "4100001", Meta()).Outcome == SteamCmdOutcome.NotAllowed && runner.Requests.Count == 0, "steamcmd: refused for any app other than 570");
        check(service.Fetch(true, 570, "12; calc", Meta()).Outcome == SteamCmdOutcome.InvalidId && runner.Requests.Count == 0, "steamcmd: a non-numeric id never reaches the process");
        var missing = new SteamCmdService(import, new SteamCmdOptions { ExePath = Path.Combine(Path.GetTempPath(), "no-such-steamcmd.exe") }, runner, logger);
        check(missing.Fetch(true, 570, "4100001", Meta()).Outcome == SteamCmdOutcome.NotConfigured && runner.Requests.Count == 0, "steamcmd: a missing executable is reported, nothing started");
        check(new SteamCmdService(import, new SteamCmdOptions { ExePath = "steamcmd.exe" }, runner, logger).Fetch(true, 570, "4100001", Meta()).Outcome == SteamCmdOutcome.NotConfigured, "steamcmd: a relative executable path is refused");

        // Success: the exit code is non-zero but the expected folder holds files.
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, id, ("hero_selection.lua", "x"), ("sub/a.txt", "y"));
            return new WorkshopProcessResult(8, false, false, "Success. Downloaded item\npassword=hunter2 ticket abc");
        };
        var ok = service.Fetch(true, 570, "4100001", Meta());
        var request0 = runner.Requests[^1];
        var jobDir = request0.WorkingDirectory;
        var expectedArgs = new[] { "+force_install_dir", jobDir, "+login", "anonymous", "+workshop_download_item", "570", "4100001", "+quit" };
        check(ok.Success && ok.Import!.Revision == 1, "steamcmd: success is the folder, not the exit code (exit 8 with content imports)");
        check(request0.Arguments.SequenceEqual(expectedArgs) && request0.ExePath == existingExe, "steamcmd: the argument list is exactly the fixed one (force_install_dir, login anonymous, workshop_download_item 570 <id>, quit)");
        check(Path.GetFullPath(Path.GetDirectoryName(jobDir)!) == Path.GetFullPath(storage.SteamCmdRoot) && Guid.TryParseExact(Path.GetFileName(jobDir), "N", out _), "steamcmd: the job runs in a GUID folder under Data\\Workshop\\_steamcmd");
        check(!Directory.Exists(jobDir), "steamcmd: the job folder is removed afterwards");
        check(GetRow(factory, id).Source == "steamcmd" && GetRow(factory, id).Hosted, "steamcmd: the item is stored as hosted with source steamcmd");
        check(logger.Messages.Count > 0 && logger.Messages.All(m => !m.Contains("hunter2") && !m.Contains("ticket") && !m.Contains("password")), "steamcmd: the log has the job facts and no output lines or credentials");

        // Exit 0 but no folder / an empty folder.
        runner.Behavior = _ => new WorkshopProcessResult(0, false, false, "ERROR! Download item 4100002 failed (No subscription).");
        var none = service.Fetch(true, 570, "4100002", Meta());
        check(none.Outcome == SteamCmdOutcome.Failed && none.Message.Contains("licence") && !none.Message.Contains("ERROR!"), "steamcmd: exit 0 without the folder is a failure with a short classified message");
        runner.Behavior = request => { Directory.CreateDirectory(SteamCmdService.ExpectedContentDirectory(request.WorkingDirectory, 4100003)); return new WorkshopProcessResult(0, false, false, string.Empty); };
        check(service.Fetch(true, 570, "4100003", Meta()).Outcome == SteamCmdOutcome.Failed, "steamcmd: an empty expected folder is a failure");

        // Hostile output goes through the same validator and is refused; the job folder is removed.
        string? hostileJob = null;
        runner.Behavior = request =>
        {
            hostileJob = request.WorkingDirectory;
            WriteTree(request.WorkingDirectory, 4100004, ("hero_selection.lua", "x"), ("evil.dll", "MZ"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var hostile = service.Fetch(true, 570, "4100004", Meta());
        check(hostile.Outcome == SteamCmdOutcome.Rejected && !Directory.Exists(hostileJob!) && !Directory.Exists(storage.ItemDirectory(570, 4100004)), "steamcmd: hostile output is rejected by the import validator, nothing stored");

        // Hang: the runner reports a timeout (the real runner kills the process tree, see the process checks below).
        runner.Behavior = request => new WorkshopProcessResult(null, true, false, string.Empty);
        check(service.Fetch(true, 570, "4100005", Meta()).Outcome == SteamCmdOutcome.TimedOut, "steamcmd: a timeout is reported and nothing is imported");

        // Too much data: the abort callback must fire once the job folder is over the cap.
        var abortFired = false;
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4100006, ("hero_selection.lua", new string('a', 2 * 1024 * 1024)));
            abortFired = request.ShouldAbort != null && request.ShouldAbort();
            return new WorkshopProcessResult(null, false, abortFired, string.Empty);
        };
        check(service.Fetch(true, 570, "4100006", Meta()).Outcome == SteamCmdOutcome.TooLarge && abortFired, "steamcmd: writing more than the byte cap into the job folder aborts the job");

        // One single file that keeps growing past the cap must stop the job by the cap, long before the timeout.
        var growStopwatch = Stopwatch.StartNew();
        var chunksWritten = 0;
        runner.Behavior = request =>
        {
            var content = SteamCmdService.ExpectedContentDirectory(request.WorkingDirectory, 4100009);
            Directory.CreateDirectory(content);
            var aborted = false;
            using (var growing = new FileStream(Path.Combine(content, "hero_selection.lua"), FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                var chunk = new byte[256 * 1024];
                while (growStopwatch.Elapsed < TimeSpan.FromSeconds(20))
                {
                    growing.Write(chunk, 0, chunk.Length);
                    growing.Flush(true);
                    chunksWritten++;
                    if (request.ShouldAbort != null && request.ShouldAbort())
                    {
                        aborted = true;
                        break;
                    }

                    Thread.Sleep(20);
                }
            }

            return new WorkshopProcessResult(null, false, aborted, string.Empty);
        };
        var growing2 = service.Fetch(true, 570, "4100009", Meta());
        check(growing2.Outcome == SteamCmdOutcome.TooLarge && chunksWritten <= 12 && growStopwatch.Elapsed < TimeSpan.FromSeconds(10), $"steamcmd: a single file still being written past the byte cap stops the job by the cap ({chunksWritten} chunks, {growStopwatch.ElapsedMilliseconds} ms)");

        // The same with a writer that keeps the file open exclusively (FileShare.None): only the free-space delta sees it.
        var exclusiveStopwatch = Stopwatch.StartNew();
        var exclusiveChunks = 0;
        runner.Behavior = request =>
        {
            var content = SteamCmdService.ExpectedContentDirectory(request.WorkingDirectory, 4100010);
            Directory.CreateDirectory(content);
            var aborted = false;
            using (var exclusive = new FileStream(Path.Combine(content, "hero_selection.lua"), FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var chunk = new byte[1024 * 1024];
                while (exclusiveStopwatch.Elapsed < TimeSpan.FromSeconds(30))
                {
                    exclusive.Write(chunk, 0, chunk.Length);
                    exclusive.Flush(true);
                    exclusiveChunks++;
                    if (request.ShouldAbort != null && request.ShouldAbort())
                    {
                        aborted = true;
                        break;
                    }

                    Thread.Sleep(20);
                }
            }

            return new WorkshopProcessResult(null, false, aborted, string.Empty);
        };
        var exclusiveResult = service.Fetch(true, 570, "4100010", Meta());
        check(exclusiveResult.Outcome == SteamCmdOutcome.DiskSpace && exclusiveStopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"steamcmd: a file held with FileShare.None that grows past the cap stops the job by the cap, not by the timeout ({exclusiveChunks} MB, {exclusiveStopwatch.ElapsedMilliseconds} ms)");

        var sizeResult = growing2;
        check(sizeResult.Outcome == SteamCmdOutcome.TooLarge && exclusiveResult.Outcome == SteamCmdOutcome.DiskSpace && sizeResult.Message != exclusiveResult.Message &&
              exclusiveResult.Message.Contains("free space") && sizeResult.Message.Contains("size limit"), "steamcmd: the result tells 'file size limit' and 'volume free space' apart");

        // Heavy parallel writing by ANOTHER process on the same volume must not stop a job whose files are all measurable.
        var parallelDirectory = Path.Combine(storage.Root, "_parallel");
        Directory.CreateDirectory(parallelDirectory);
        var stopParallel = false;
        var parallel = new Thread(() =>
        {
            using var noise = new FileStream(Path.Combine(parallelDirectory, "noise.bin"), FileMode.Create, FileAccess.Write, FileShare.None);
            var block = new byte[1024 * 1024];
            while (!stopParallel)
            {
                noise.Write(block, 0, block.Length);
                noise.Flush(true);
                Thread.Sleep(10);
            }
        });
        parallel.Start();
        var polls = 0;
        var falseStop = false;
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4100011, ("hero_selection.lua", "small"));
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(2))
            {
                polls++;
                if (request.ShouldAbort != null && request.ShouldAbort())
                {
                    falseStop = true;
                    break;
                }

                Thread.Sleep(25);
            }

            return new WorkshopProcessResult(0, false, falseStop, string.Empty);
        };
        var parallelResult = service.Fetch(true, 570, "4100011", Meta());
        stopParallel = true;
        parallel.Join();
        WorkshopStorage.TryDelete(parallelDirectory);
        check(!falseStop && parallelResult.Success && polls > 10, $"steamcmd: heavy parallel writes on the same volume do not stop a job whose files are all measurable ({polls} polls)");

        // One job at a time.
        SteamCmdFetchResult? nested = null;
        runner.Behavior = request =>
        {
            nested = service.Fetch(true, 570, "4100007", Meta());
            WriteTree(request.WorkingDirectory, 4100008, ("hero_selection.lua", "x"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        service.Fetch(true, 570, "4100008", Meta());
        check(nested != null && nested.Outcome == SteamCmdOutcome.Busy, "steamcmd: a second job while one runs answers busy");
        check(Directory.GetDirectories(storage.SteamCmdRoot).Length == 0, "steamcmd: no job folder is left behind");

        // Output filter.
        var tail = new SteamCmdOutputTail(4096);
        foreach (var line in new[] { "Logging in anonymous user", "password: x", "Steam Guard code needed", "two-factor code", "SteamGuard", "ticket=abc", "Success. Downloaded item" })
        {
            tail.Add(line);
        }

        var tailText = tail.ToString();
        check(tailText.Contains("Logging in anonymous user") && tailText.Contains("Success") && !tailText.Contains("password") && !tailText.Contains("Guard") && !tailText.Contains("two-factor") && !tailText.Contains("ticket"),
            "steamcmd: output lines about passwords, guard, two-factor and tickets are dropped; the normal anonymous login line is kept");
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Respond(request));
        }
    }

    private static void RunOutboundChecks(Action<bool, string> check)
    {
        static bool Details(string url) => WorkshopOutbound.IsAllowedDetailsUri(new Uri(url));
        static bool Preview(string url) => WorkshopOutbound.IsAllowedPreviewUri(new Uri(url));
        check(Details("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/") &&
              !Details("http://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/") &&
              !Details("https://api.steampowered.com:8443/ISteamRemoteStorage/GetPublishedFileDetails/v1/") &&
              !Details("https://evil.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/") &&
              !Details("https://api.steampowered.com/other") &&
              !Details("https://u:p@api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"), "outbound: only the one details URL is allowed");
        check(Preview("https://images.steamusercontent.com/ugc/1/2/") && Preview("https://cdn.steamstatic.com/x.jpg") && Preview("https://steamuserimages-a.akamaihd.net/ugc/1/") &&
              !Preview("https://evil.akamaihd.net/x") && !Preview("https://steamusercontent.com.evil.com/x") && !Preview("http://images.steamusercontent.com/x") &&
              !Preview("https://images.steamusercontent.com:444/x") && !Preview("https://127.0.0.1/x") && !Preview("https://user@images.steamusercontent.com/x") && !Preview("https://localhost/x"),
            "outbound: preview hosts must match the exact suffix list, https, port 443, no userinfo, no IP literals");
        check(!WorkshopOutbound.IsPublicAddress(IPAddress.Parse("127.0.0.1")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("10.0.0.5")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("192.168.1.1")) &&
              !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("172.16.0.1")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("169.254.1.1")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("0.0.0.0")) &&
              !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("::1")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("fe80::1")) && !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("fd00::1")) &&
              !WorkshopOutbound.IsPublicAddress(IPAddress.Parse("::ffff:10.0.0.1")) && WorkshopOutbound.IsPublicAddress(IPAddress.Parse("8.8.8.8")) && WorkshopOutbound.IsPublicAddress(IPAddress.Parse("2606:4700::1111")),
            "outbound: private, loopback, link-local and unspecified addresses are not public");
        var embedded = new[] { "64:ff9b::7f00:1", "64:ff9b::a00:1", "64:ff9b::c0a8:101", "2002:7f00:1::", "2002:a00:1::", "::7f00:1", "::a00:1", "64:ff9b:1::1", "2001:db8::1", "192.0.2.1", "198.51.100.7", "203.0.113.9" };
        check(embedded.All(a => !WorkshopOutbound.IsPublicAddress(IPAddress.Parse(a))) &&
              WorkshopOutbound.IsPublicAddress(IPAddress.Parse("64:ff9b::808:808")) && WorkshopOutbound.IsPublicAddress(IPAddress.Parse("2002:808:808::")),
            "outbound: embedded IPv4 in 64:ff9b::/96, 2002::/16 and ::/96 follows the IPv4 rules; 64:ff9b:1::/48 and documentation ranges are refused");

        var stub = new StubHandler();
        var client = new WorkshopMetadataClient(stub);
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"response":{"result":1,"resultcount":1,"publishedfiledetails":[{"publishedfileid":"4100001","result":1,"consumer_appid":570,"title":"T","description":"D","time_updated":1700000000,"preview_url":"https://images.steamusercontent.com/ugc/1/","file_size":"1234","tags":[{"tag":"botscript"}]}]}}""") };
        var details = client.GetDetailsAsync(4100001).GetAwaiter().GetResult();
        check(details != null && details.Title == "T" && details.TimeUpdated == 1700000000 && details.Tags == "botscript" && details.FileSize == 1234 &&
              stub.Requests[0].Method == HttpMethod.Post && stub.Requests[0].RequestUri!.ToString() == "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/", "metadata: the details call is a POST to the one allowed URL and parses");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.Found);
        check(client.GetDetailsAsync(4100001).GetAwaiter().GetResult() == null, "metadata: a redirect is a failure (not followed)");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"response":{"publishedfiledetails":[{"publishedfileid":"4100001","result":1,"consumer_appid":440,"title":"Other game"}]}}""") };
        check(client.GetDetailsAsync(4100001).GetAwaiter().GetResult() == null, "metadata: an item of another app is refused");
        stub.Respond = _ => throw new HttpRequestException("boom");
        check(client.GetDetailsAsync(4100001).GetAwaiter().GetResult() == null, "metadata: a network failure returns null (the admin edits the fields by hand)");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") };
        check(client.GetDetailsAsync(4100001).GetAwaiter().GetResult() == null, "metadata: garbage returns null");

        var requestsBefore = stub.Requests.Count;
        check(client.GetPreviewAsync("https://evil.com/x.png", 1 << 20).GetAwaiter().GetResult() == null && stub.Requests.Count == requestsBefore, "preview: a host outside the allowlist is never contacted");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/png") } } };
        check(client.GetPreviewAsync("https://images.steamusercontent.com/ugc/1/", 1 << 20).GetAwaiter().GetResult()?.Length == png.Length, "preview: image/png with png magic bytes is accepted");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) { Headers = { ContentType = new("image/jpeg") } } };
        check(client.GetPreviewAsync("https://images.steamusercontent.com/ugc/1/", 1 << 20).GetAwaiter().GetResult() == null, "preview: a content type that disagrees with the magic bytes is refused");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[3000]) { Headers = { ContentType = new("image/png") } } };
        check(client.GetPreviewAsync("https://images.steamusercontent.com/ugc/1/", 1000).GetAwaiter().GetResult() == null, "preview: a body above the byte cap is refused");
        stub.Respond = _ => new HttpResponseMessage(HttpStatusCode.Found);
        check(client.GetPreviewAsync("https://images.steamusercontent.com/ugc/1/", 1 << 20).GetAwaiter().GetResult() == null, "preview: a redirect is refused");
    }

    // The real process runner: no shell, timeout, whole-tree kill.
    private static void RunProcessRunnerChecks(string work, Action<bool, string> check)
    {
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(powershell))
        {
            check(true, "process runner checks SKIPPED (no Windows PowerShell)");
            return;
        }

        var runner = new WorkshopProcessRunner();
        var pidFile = Path.Combine(work, "child.pid");
        var script = $"$p = Start-Process -PassThru -WindowStyle Hidden ping.exe -ArgumentList '-n','90','127.0.0.1'; $p.Id | Out-File -Encoding ascii '{pidFile}'; Start-Sleep 90";
        var stopwatch = Stopwatch.StartNew();
        var result = runner.Run(new WorkshopProcessRequest(powershell, new[] { "-NoProfile", "-NonInteractive", "-Command", script }, work, TimeSpan.FromSeconds(8), null));
        check(result.TimedOut && stopwatch.Elapsed < TimeSpan.FromSeconds(40), $"process runner: a hanging process is killed at the timeout ({stopwatch.ElapsedMilliseconds} ms)");
        var childGone = false;
        if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
        {
            try
            {
                using var child = Process.GetProcessById(pid);
                childGone = child.HasExited || !string.Equals(child.ProcessName, "PING", StringComparison.OrdinalIgnoreCase);
                if (!childGone)
                {
                    child.Kill();
                }
            }
            catch (ArgumentException)
            {
                childGone = true;
            }
        }

        check(childGone, "process runner: the whole process tree is killed (the child ping.exe of the hung process is gone)");

        var aborted = runner.Run(new WorkshopProcessRequest(powershell, new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep 60" }, work, TimeSpan.FromSeconds(60), () => true));
        check(aborted.Aborted && !aborted.TimedOut, "process runner: the abort callback stops the process");
        var echoed = runner.Run(new WorkshopProcessRequest(powershell, new[] { "-NoProfile", "-NonInteractive", "-Command", "Write-Output 'a b; calc'; Write-Output 'password=zzz'; exit 3" }, work, TimeSpan.FromSeconds(60), null));
        check(echoed.ExitCode == 3 && echoed.OutputTail.Contains("a b; calc") && !echoed.OutputTail.Contains("password"), "process runner: arguments are passed as data (no shell), exit code and filtered output are captured");
    }
}
