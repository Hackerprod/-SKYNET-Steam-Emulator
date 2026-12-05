using System.Diagnostics;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Part of `--verify-workshop`: the service behind the admin page (list, edit, show/hide, delete, conflict resolution, steamcmd job).
public sealed partial class SteamApiStateService
{
    private static void RunWorkshopAdminChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, SteamApiStateService state, string work, Action<bool, string> check)
    {
        Func<ulong> owner = state.EnsureWorkshopPseudoOwner;
        var import = new WorkshopImportService(factory, storage, owner);
        var runner = new FakeRunner();
        var options = new SteamCmdOptions { ExePath = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe", Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 };
        var admin = new WorkshopAdminService(factory, import, new SteamCmdService(import, options, runner), null);

        var source = Path.Combine(work, "admin-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "hero_selection.lua"), "function Think() end");
        File.WriteAllText(Path.Combine(source, "LICENSE"), "MIT");

        // The page's own limits and parsing.
        check(WorkshopAdminService.TryParseOptionalId("", out var empty) && empty == 0 && WorkshopAdminService.TryParseOptionalId(" 123 ", out var padded) && padded == 123, "admin: an empty id means a local id, digits are parsed");
        check(!WorkshopAdminService.TryParseOptionalId("12; calc", out _) && !WorkshopAdminService.TryParseOptionalId("../x", out _) && !WorkshopAdminService.TryParseOptionalId("-1", out _), "admin: a non-numeric id is refused");
        check(WorkshopAdminService.CleanText("a\0b\r\nc\u0007d", 50, false) == "abcd" && WorkshopAdminService.CleanText("a\r\nb\tc", 50, true) == "a\nb\tc" && WorkshopAdminService.CleanText(new string('x', 500), 128, false).Length == 128, "admin: control characters are dropped, multiline keeps line breaks, the limit is applied");
        check(!admin.ListHosted().Any(i => i.Id >= 5050000 && i.Id < 5051000) && !admin.ListForeignRows().Any(i => i.Id >= 5050000 && i.Id < 5051000), "admin: nothing of this check is listed yet");

        // Imports through the page's service.
        check(!admin.ImportFolder("", "", "t", "", "").Success && !admin.ImportFolder(source, "12; calc", "t", "", "").Success, "admin: no folder, or a bad id, is refused before anything is imported");
        check(!admin.ImportFolder(@"\\server\share\x", "", "t", "", "").Success && !admin.ImportFolder("relative\\path", "", "t", "", "").Success && !admin.ImportFolder(new string('a', 500), "", "t", "", "").Success, "admin: UNC, relative and over-long folder paths are refused");
        var first = admin.ImportFolder(source, "5050501", "My <b>script</b>\r\nsecond line", "", "from here");
        var item = admin.ListHosted().SingleOrDefault(i => i.Id == 5050501);
        check(first.Success && item != null && item.Title == "My <b>script</b>second line" && item.Revision == 1 && item.FileCount == 2 && !item.Public && item.PackagePresent && item.License.Length == 0 && item.Source == "folder",
            "admin: a folder import is listed hidden, revision 1, package present, title single-line (HTML stays text for the view to encode)");

        // Show/hide (no licence note is required: an item without one is just open source).
        check(admin.SetVisibility(5050501, true).Success && admin.ListHosted().Single(i => i.Id == 5050501).Public && admin.ListHosted().Single(i => i.Id == 5050501).License.Length == 0 && admin.SetVisibility(5050501, false).Success, "admin: showing an item without a licence note is allowed"); // was: refused
        check(!admin.Update(5050501, "   ", "d", "MIT", "").Success && !admin.Update(5050999, "x", "", "", "").Success && !admin.Update(0, "x", "", "", "").Success, "admin: an empty title, an unknown id and id 0 are refused on edit");
        check(admin.Update(5050501, "Renamed", "Line1\r\nLine2", "MIT", "note").Success, "admin: edit saves title, description, licence and source note");
        var edited = admin.ListHosted().Single(i => i.Id == 5050501);
        check(edited.Title == "Renamed" && edited.Description == "Line1\nLine2" && edited.License == "MIT" && edited.SourceNote == "note", "admin: edited fields are stored as given (cleaned)");
        check(admin.SetVisibility(5050501, true).Success && GetRow(factory, 5050501).Visibility == WorkshopConstants.VisibilityPublic && IsServable(GetRow(factory, 5050501), 570), "admin: show makes the item servable");
        check(admin.Update(5050501, "Renamed", "", "", "").Success && GetRow(factory, 5050501).Visibility.Equals(WorkshopConstants.VisibilityPublic) && IsServable(GetRow(factory, 5050501), 570), "admin: clearing the licence note of a public item keeps it public"); // was: hid it again
        admin.Update(5050501, "Renamed", "", "MIT", "");
        check(admin.SetVisibility(5050501, true).Success && admin.SetVisibility(5050501, false).Success && !IsServable(GetRow(factory, 5050501), 570), "admin: hide takes the item out of what clients see");
        SetHostedRow(factory, 5050501, r => r.Banned = true);
        check(!admin.SetVisibility(5050501, true).Success, "admin: a banned item cannot be shown");
        SetHostedRow(factory, 5050501, r => r.Banned = false);

        // The package must exist to show an item.
        var packageDirectory = storage.RevisionDirectory(570, 5050501, 1);
        var packageFile = Path.Combine(packageDirectory, "package.zip");
        File.Move(packageFile, packageFile + ".bak");
        check(!admin.ListHosted().Single(i => i.Id == 5050501).PackagePresent && !admin.SetVisibility(5050501, true).Success, "admin: a missing package file is shown as such and the item cannot be made public");
        File.Move(packageFile + ".bak", packageFile);

        // Subscribers are counted, delete removes row, subscriptions and files.
        using (var db = factory.CreateDbContext())
        {
            db.WorkshopSubscriptions.Add(new WorkshopSubscriptionRecord { SteamId = 76561197960287930UL, AppId = 570, PublishedFileId = 5050501, SubscribedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
        }

        check(admin.ListHosted().Single(i => i.Id == 5050501).Subscribers == 1, "admin: the subscriber count comes from the subscription rows");

        // Re-import keeps the id, bumps the revision and the page keeps the typed licence.
        var second = admin.ImportFolder(source, "5050501", "", "", "");
        check(second.Success && admin.ListHosted().Single(i => i.Id == 5050501).Revision == 2 && admin.ListHosted().Single(i => i.Id == 5050501).License == "MIT", "admin: importing the same id again makes revision 2 and keeps the licence note");

        // Zip import (a server-made path, like the upload handler does).
        var zipPath = Path.Combine(work, "admin-upload.zip");
        ZipFile.CreateFromDirectory(source, zipPath);
        var zipResult = admin.ImportZip(zipPath, "", "From zip", "GPL-3.0", "");
        check(zipResult.Success && zipResult.PublishedFileId >= WorkshopConstants.AliasBase && zipResult.PublishedFileId <= WorkshopConstants.AliasMax && admin.ListHosted().Any(i => i.Id == zipResult.PublishedFileId && i.Source == "zip" && i.License == "GPL-3.0"), "admin: a zip import without an id gets a local id and is listed");
        var badZip = Path.Combine(work, "admin-bad.zip");
        File.WriteAllText(badZip, "this is not a zip");
        check(!admin.ImportZip(badZip, "", "bad", "", "").Success, "admin: a file that is not a zip is refused");
        var hostileZip = Path.Combine(work, "admin-hostile.zip");
        using (var zip = new ZipArchive(File.Create(hostileZip), ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("hero_selection.lua").Open()))
            {
                writer.Write("x");
            }

            using (var dll = new StreamWriter(zip.CreateEntry("evil.dll").Open()))
            {
                dll.Write("MZ");
            }
        }

        var listedBefore = admin.ListHosted().Count;
        check(!admin.ImportZip(hostileZip, "", "hostile", "", "").Success && admin.ListHosted().Count == listedBefore, "admin: a zip with a forbidden file type is refused and nothing is added");

        check(admin.Delete(5050501).Success && !admin.ListHosted().Any(i => i.Id == 5050501) && !Directory.Exists(storage.ItemDirectory(570, 5050501)), "admin: delete removes the row and the files");
        using (var db = factory.CreateDbContext())
        {
            check(!db.WorkshopSubscriptions.Any(s => s.PublishedFileId == 5050501), "admin: delete removes the subscriptions of the item");
        }

        check(!admin.Delete(5050501).Success && !admin.Delete(0).Success, "admin: deleting an unknown id or id 0 does nothing");

        // Client-registered rows: listed, never edited/hidden/deleted by the hosted actions, resolved by the two explicit actions.
        using (var db = factory.CreateDbContext())
        {
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050601, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = 76561197960287930UL, Title = "Client row" });
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050602, ConsumerAppId = 480, CreatorAppId = 480, OwnerSteamId = 76561197960287930UL, Title = "Other app" });
            db.WorkshopSubscriptions.Add(new WorkshopSubscriptionRecord { SteamId = 76561197960287930UL, AppId = 570, PublishedFileId = 5050601, SubscribedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
        }

        var foreign = admin.ListForeignRows().Where(r => r.Id >= 5050000 && r.Id < 5051000).ToList();
        check(foreign.Count == 1 && foreign[0].Id == 5050601 && foreign[0].Subscribers == 1, "admin: client-registered rows of app 570 are listed with their subscribers (other apps are not)");
        check(!admin.Delete(5050601).Success && !admin.Update(5050601, "x", "", "", "").Success && !admin.SetVisibility(5050601, true).Success && GetRow(factory, 5050601).Title == "Client row", "admin: the hosted actions never touch a client-registered row");
        var conflict = admin.ImportFolder(source, "5050601", "t", "", "");
        check(!conflict.Success && conflict.Message.Contains("client", StringComparison.OrdinalIgnoreCase) && conflict.PublishedFileId == 5050601 && !GetRow(factory, 5050601).Hosted, "admin: importing over a client row reports the conflict and changes nothing");
        check(conflict.Conflict && !admin.ImportFolder(source, "", "t", "", "").Conflict && !admin.Delete(5050601).Conflict, "admin: only an import over a client row sets the conflict flag the page scrolls on (no text is read)");
        check(admin.AdoptForeignRow(5050601).Success && GetRow(factory, 5050601).Hosted && admin.ListHosted().Any(i => i.Id == 5050601 && !i.Public && !i.PackagePresent), "admin: adopt turns the row into a hidden hosted item without a package");
        check(!admin.SetVisibility(5050601, true).Success, "admin: an adopted item without a package cannot be shown");
        check(!admin.AdoptForeignRow(5050601).Success && !admin.DeleteForeignRow(5050601).Success, "admin: adopt/delete-foreign refuse a hosted row");
        check(admin.Delete(5050601).Success, "admin: an adopted item can then be deleted like any hosted item");
        using (var db = factory.CreateDbContext())
        {
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050603, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = 76561197960287930UL, Title = "To delete" });
            db.SaveChanges();
        }

        check(admin.DeleteForeignRow(5050603).Success && admin.ImportFolder(source, "5050603", "after", "", "").Success, "admin: delete-foreign frees the id for the import");
        check(!admin.DeleteForeignRow(5050602).Success && GetRow(factory, 5050602).Title == "Other app", "admin: a row of another app is not touched");

        // steamcmd job: validation, one at a time, outcomes.
        check(!admin.StartFetch("12; calc", "", "").Success && !admin.StartFetch("", "", "").Success && !admin.StartFetch("0", "", "").Success && admin.FetchStatus.State == "idle", "admin fetch: a bad id is refused and no job starts");
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        runner.Behavior = request =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(20));
            WriteTree(request.WorkingDirectory, 4200001, ("hero_selection.lua", "function Think() end"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var begin = admin.StartFetch("4200001", "MIT", "");
        check(begin.Success && started.Wait(TimeSpan.FromSeconds(10)) && admin.FetchStatus.State == "running" && admin.FetchStatus.ItemId == 4200001, "admin fetch: a job starts in the background and reports running");
        var busy = admin.StartFetch("4200002", "", "");
        check(!busy.Success && busy.Message.Contains("Busy", StringComparison.Ordinal) && runner.Requests.Count(r => r.Arguments.Contains("4200002")) == 0, "admin fetch: a second job while one runs answers busy and never starts steamcmd");
        release.Set();
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.State == "done" && admin.FetchStatus.Success && admin.FetchStatus.Outcome == "Imported" && admin.ListHosted().Any(i => i.Id == 4200001 && i.Source == "steamcmd" && i.License == "MIT" && !i.Public),
            "admin fetch: the job finishes, imports hidden with the typed licence and says Imported");

        runner.Behavior = _ => new WorkshopProcessResult(0, false, false, "no subscription");
        admin.StartFetch("4200003", "", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.State == "done" && !admin.FetchStatus.Success && admin.FetchStatus.Outcome == "Failed" && admin.FetchStatus.Message.Contains("local folder", StringComparison.OrdinalIgnoreCase), "admin fetch: a licence-bound item reports a short failure that points to the folder import");

        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4200004, ("hero_selection.lua", new string('a', 2 * 1024 * 1024)));
            var abort = request.ShouldAbort != null && request.ShouldAbort();
            return new WorkshopProcessResult(null, false, abort, string.Empty);
        };
        admin.StartFetch("4200004", "", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.Outcome == "TooLarge" && admin.FetchStatus.Message.StartsWith("Too large", StringComparison.Ordinal), "admin fetch: the size cap outcome is shown as Too large");

        runner.Behavior = _ => new WorkshopProcessResult(null, true, false, string.Empty);
        admin.StartFetch("4200005", "", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.Outcome == "TimedOut", "admin fetch: a timeout outcome is shown");

        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4200006, ("evil.dll", "MZ"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        admin.StartFetch("4200006", "", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.Outcome == "Rejected" && !admin.ListHosted().Any(i => i.Id == 4200006), "admin fetch: hostile downloaded content is rejected by the validator and not listed");

        using (var db = factory.CreateDbContext())
        {
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 4200007, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = 76561197960287930UL, Title = "Client" });
            db.SaveChanges();
        }

        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4200007, ("hero_selection.lua", "x"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        admin.StartFetch("4200007", "", "");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(admin.FetchStatus.Outcome == "Conflict" && admin.FetchStatus.Message.Contains("Delete or adopt", StringComparison.Ordinal), "admin fetch: an id used by a client row ends as Conflict with the resolution hint");

        // A finished status is shown once and then cleared.
        var shown = admin.TakeFetchStatus();
        check(shown.State == "done" && admin.TakeFetchStatus().State == "idle" && admin.FetchStatus.State == "idle", "admin fetch: a finished result is shown once on page load and then cleared");

        // A missing steamcmd fails before any network call (the details lookup would take seconds).
        var handler = new CountingHandler();
        var missing = new WorkshopAdminService(factory, import, new SteamCmdService(import, new SteamCmdOptions { ExePath = Path.Combine(work, "no-such-steamcmd.exe") }, runner), new WorkshopMetadataClient(handler));
        var missingWatch = Stopwatch.StartNew();
        var notConfigured = missing.StartFetch("4200008", "", "");
        check(!notConfigured.Success && notConfigured.Message.Contains("not configured", StringComparison.Ordinal) && handler.Calls == 0 && missing.FetchStatus.State == "idle" && missingWatch.Elapsed < TimeSpan.FromSeconds(2),
            "admin fetch: a missing steamcmd answers 'not configured' at once, with no details lookup and no job");

        // Server shutdown: the stopping token aborts the running job (the runner kills the tree) and the job folder goes.
        using var stopping = new CancellationTokenSource();
        using var jobStarted = new ManualResetEventSlim(false);
        var killed = false;
        runner.Behavior = request =>
        {
            jobStarted.Set();
            WriteTree(request.WorkingDirectory, 4200009, ("hero_selection.lua", "x"));
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (request.ShouldAbort != null && request.ShouldAbort())
                {
                    killed = true;
                    return new WorkshopProcessResult(null, false, true, string.Empty);
                }

                Thread.Sleep(20);
            }

            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var stoppable = new WorkshopAdminService(factory, import, new SteamCmdService(import, options, runner), null, null, stopping.Token);
        stoppable.StartFetch("4200009", "", "");
        var stopWatch = Stopwatch.StartNew();
        check(jobStarted.Wait(TimeSpan.FromSeconds(10)), "admin fetch: (shutdown) the job is running");
        stopping.Cancel();
        stoppable.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(killed && stopWatch.Elapsed < TimeSpan.FromSeconds(10) && stoppable.FetchStatus.State == "done" && !stoppable.FetchStatus.Success && !stoppable.ListHosted().Any(i => i.Id == 4200009)
              && (!Directory.Exists(storage.SteamCmdRoot) || !Directory.EnumerateDirectories(storage.SteamCmdRoot).Any()),
            $"admin fetch: stopping the server aborts the running job, imports nothing and removes the job folder ({stopWatch.ElapsedMilliseconds} ms)");

        RunWorkshopSuggestionChecks(factory, state, import, options, runner, check);

        // Defence in depth in the P1a service: another app's row is not deleted or adopted, even called directly.
        using (var db = factory.CreateDbContext())
        {
            db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5050730, ConsumerAppId = 730, CreatorAppId = 730, OwnerSteamId = 76561197960287930UL, Title = "CS row" });
            db.WorkshopSubscriptions.Add(new WorkshopSubscriptionRecord { SteamId = 76561197960287930UL, AppId = 730, PublishedFileId = 5050730, SubscribedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
        }

        check(!import.DeleteForeignRow(5050730) && !import.AdoptForeignRow(5050730) && GetRow(factory, 5050730).Title == "CS row" && !GetRow(factory, 5050730).Hosted, "import service: DeleteForeignRow/AdoptForeignRow refuse a row of app 730 when called directly");
        using (var db = factory.CreateDbContext())
        {
            check(db.WorkshopSubscriptions.Any(s => s.PublishedFileId == 5050730), "import service: the other app's subscriptions are untouched");
        }

        // Files of a deleted item that could not be removed do not survive a later import of the same id.
        var orphan = Path.Combine(storage.ItemDirectory(570, 5050801), "r7");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "package.zip"), "stale");
        check(admin.ImportFolder(source, "5050801", "t", "", "").Success && !Directory.Exists(orphan) && Directory.Exists(storage.RevisionDirectory(570, 5050801, 1)), "admin: stale revision folders of an id without a row are removed before its import");

        // The foreign rows list is capped; the page shows the total.
        using (var db = factory.CreateDbContext())
        {
            for (var i = 0; i < WorkshopAdminService.MaxForeignRows + 5; i++)
            {
                db.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 5060000UL + (ulong)i, ConsumerAppId = 570, CreatorAppId = 570, OwnerSteamId = 76561197960287930UL, Title = "bulk" });
            }

            db.SaveChanges();
        }

        check(admin.ListForeignRows().Count == WorkshopAdminService.MaxForeignRows && admin.CountForeignRows() >= WorkshopAdminService.MaxForeignRows + 5, "admin: the client-row list is capped and the total is reported (the page tells the admin)");

        // The gate filter refuses a non-admin before the body (and the antiforgery filter that reads it) is touched.
        RunAdminGateChecks(state, check);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    // A request body that fails the check if anything reads it.
    private sealed class ForbiddenBody : Stream
    {
        public long Reads;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 25L * 1024 * 1024;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Interlocked.Increment(ref Reads); return 0; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Interlocked.Increment(ref Reads); return Task.FromResult(0); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Reads); return ValueTask.FromResult(0); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void RunAdminGateChecks(SteamApiStateService state, Action<bool, string> check)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSingleton(state).BuildServiceProvider();
        foreach (var (name, cookie, ajax) in new[] { ("no cookie", (string?)null, true), ("bogus session cookie", "not-a-session", true), ("no cookie, plain form post", null, false) })
        {
            var body = new ForbiddenBody();
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
            http.Request.Method = "POST";
            http.Request.ContentType = "multipart/form-data; boundary=x";
            http.Request.ContentLength = body.Length;
            http.Request.Body = body;
            if (ajax) http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
            if (cookie != null) http.Request.Headers["Cookie"] = SteamApiStateService.WebSessionCookieName + "=" + cookie;
            var context = new Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext(
                new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
                new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>());
            var gate = new AdminRequestGateAttribute(WorkshopUploadModelLimit) { MaxMultipartBytes = WorkshopUploadModelLimit };
            gate.OnAuthorizationAsync(context).GetAwaiter().GetResult();
            var refused = ajax ? context.Result is Microsoft.AspNetCore.Mvc.JsonResult { StatusCode: 401 } : context.Result is Microsoft.AspNetCore.Mvc.RedirectToPageResult;
            check(refused && body.Reads == 0 && http.Features.Get<Microsoft.AspNetCore.Http.Features.IFormFeature>() == null && gate.Order == int.MinValue,
                $"gate: a 25 MB upload from a non-admin ({name}) is refused before the body is read; the form feature is never set up");
        }
    }

    private const long WorkshopUploadModelLimit = 257L * 1024 * 1024;
}
