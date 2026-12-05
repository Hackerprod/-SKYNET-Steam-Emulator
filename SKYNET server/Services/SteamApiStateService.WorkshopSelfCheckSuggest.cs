using Microsoft.EntityFrameworkCore;
using SKYNET_server.Pages.Admin;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Part of `--verify-workshop`: the read-only suggested-scripts list (configuration, states) and its one-click Add.
public sealed partial class SteamApiStateService
{
    private static IReadOnlyList<WorkshopSuggestion> ParseSuggestions(params (string? Id, string? Name, string? Description)[] entries)
    {
        var values = new Dictionary<string, string?>();
        for (var i = 0; i < entries.Length; i++)
        {
            values[$"Workshop:Suggestions:{i}:Id"] = entries[i].Id;
            values[$"Workshop:Suggestions:{i}:Name"] = entries[i].Name;
            values[$"Workshop:Suggestions:{i}:Description"] = entries[i].Description;
        }

        return WorkshopSuggestions.FromConfiguration(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static void RunWorkshopSuggestionChecks(IDbContextFactory<SteamDbContext> factory, SteamApiStateService state, WorkshopImportService import, SteamCmdOptions options, FakeRunner runner, Action<bool, string> check)
    {
        // Configuration parsing.
        var valid = ParseSuggestions(("3246316298", "Open Hyper AI", "Full bot replacement"), ("855965029", "Ranked AI", ""));
        check(valid.Count == 2 && valid[0].Id == 3246316298UL && valid[0].Name == "Open Hyper AI" && valid[1].Description.Length == 0, "suggestions: a valid list is read in order");
        var invalid = ParseSuggestions(("abc", "a", ""), ("0", "b", ""), ("-5", "c", ""), ("18446744073709551616", "d", ""), ("12 3", "e", ""), ("", "f", ""), (null, "g", ""), ("1e5", "h", ""), ("١٢", "i", ""), ("5", "  ", ""), ("18446744073709551615", "max uint64", ""));
        check(invalid.Count == 1 && invalid[0].Id == ulong.MaxValue, "suggestions: ids that are not plain digits, zero, beyond uint64, or without a name are skipped");
        check(ParseSuggestions(("7", "a", ""), ("7", "b", ""), ("8", "c", "")).Select(x => x.Name).SequenceEqual(new[] { "a", "c" }), "suggestions: a duplicate id keeps the first entry");
        check(ParseSuggestions().Count == 0 && WorkshopSuggestions.FromConfiguration(null).Count == 0, "suggestions: an empty or missing list gives no suggestions");
        var many = ParseSuggestions(Enumerable.Range(1, 50).Select(i => ((string?)i.ToString(), (string?)("n" + i), (string?)"")).ToArray());
        check(many.Count == WorkshopSuggestions.MaxEntries && many[^1].Id == 20, "suggestions: a huge list is capped");
        var longText = ParseSuggestions(("9", new string('x', 500), new string('y', 500) + "\0\r\nz"));
        check(longText[0].Name.Length == WorkshopSuggestions.MaxName && longText[0].Description.Length == WorkshopSuggestions.MaxDescription && !longText[0].Description.Contains('\0'), "suggestions: names and descriptions are cleaned and bounded");
        var shipped = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(shipped))
        {
            var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddJsonFile(shipped, optional: false).Build();
            var defaults = WorkshopSuggestions.FromConfiguration(cfg);
            check(defaults.Select(d => d.Id).SequenceEqual(new[] { 3246316298UL, 855965029UL }) && defaults.All(d => d.Name.Length > 0 && d.Description.Length > 0), "suggestions: the shipped appsettings.json has the two defaults");
        }

        // State computation.
        var list = new List<WorkshopSuggestion> { new(111, "A", ""), new(3246316298UL, "B", ""), new(333, "C", ""), new(444, "D", "") };
        var items = new List<WorkshopAdminItem>
        {
            new() { Id = 2000000001, SourceId = 3246316298UL, Public = true },
            new() { Id = 111, SourceId = 0, Public = false }
        };
        var idle = new WorkshopFetchStatus();
        var running = new WorkshopFetchStatus { State = "running", ItemId = 333 };
        var states = WorkshopSuggestions.Compute(list, items, running);
        check(states[0].Status == WorkshopSuggestionStatus.HostedHidden && states[0].HostedId == 111, "suggestion state: hosted by id (hidden)");
        check(states[1].Status == WorkshopSuggestionStatus.HostedPublic && states[1].HostedId == 2000000001, "suggestion state: hosted by SourceId under an alias (public)");
        check(states[2].Status == WorkshopSuggestionStatus.Downloading && states[3].Status == WorkshopSuggestionStatus.Add, "suggestion state: a running job marks its own suggestion Downloading, the others Add");
        check(WorkshopSuggestions.Compute(list, items, new WorkshopFetchStatus { State = "done", ItemId = 333 })[2].Status == WorkshopSuggestionStatus.Add && WorkshopSuggestions.Compute(list, new List<WorkshopAdminItem>(), idle).All(x => x.Status == WorkshopSuggestionStatus.Add), "suggestion state: no job and no row is Add");

        // The Add handler (fake steamcmd, no network).
        var admin = new WorkshopAdminService(factory, import, new SteamCmdService(import, options, runner), null, null, default,
            new List<WorkshopSuggestion> { new(4390001, "Fixture one", "d"), new(4390002, "Fixture two", "d"), new(3246316298UL, "Big id", "d") });
        var before = runner.Requests.Count;
        check(!admin.AddSuggestion("4390099").Success && !admin.AddSuggestion("abc").Success && !admin.AddSuggestion("").Success && !admin.AddSuggestion(null).Success && !admin.AddSuggestion("0").Success
              && runner.Requests.Count == before && admin.FetchStatus.State == "idle", "suggestion add: an id that is not in the configured list is refused and no job starts");

        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4390001, ("hero_selection.lua", "function Think() end"), ("evil.exe", "MZ"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var add = admin.AddSuggestion("4390001");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        var hosted = admin.ListHosted().SingleOrDefault(i => i.Id == 4390001);
        check(add.Success && hosted != null && hosted.Public && hosted.DroppedCount == 1 && hosted.Source == "steamcmd" && admin.FetchStatus.Success && admin.FetchStatus.Message.Contains("public now", StringComparison.Ordinal),
            "suggestion add: the import skips disallowed files (option on) and the item is public afterwards without a licence note");
        check(IsServable(GetRow(factory, 4390001), 570), "suggestion add: the published item is servable");
        check(admin.SuggestionStates().Single(x => x.Suggestion.Id == 4390001).Status == WorkshopSuggestionStatus.HostedPublic && !admin.AddSuggestion("4390001").Success, "suggestion add: a hosted suggestion shows Hosted and cannot be added again");

        runner.Behavior = _ => new WorkshopProcessResult(0, false, false, "ERROR! Download item 4390002 failed (No subscription).");
        admin.AddSuggestion("4390002");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(!admin.FetchStatus.Success && admin.FetchStatus.Message.StartsWith("Could not add", StringComparison.Ordinal) && !admin.ListHosted().Any(i => i.Id == 4390002) && admin.SuggestionStates().Single(x => x.Suggestion.Id == 4390002).Status == WorkshopSuggestionStatus.Add,
            "suggestion add: a failed download says so in plain words, publishes nothing and offers Add again");
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 4390002, ("only.exe", "MZ"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        admin.AddSuggestion("4390002");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        check(!admin.FetchStatus.Success && !admin.ListHosted().Any(i => i.Id == 4390002 || i.SourceId == 4390002), "suggestion add: content with nothing allowed is refused and nothing is hosted or published");

        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, 3246316298UL, ("hero_selection.lua", "function Think() end"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        admin.AddSuggestion("3246316298");
        admin.FetchTask.Wait(TimeSpan.FromSeconds(30));
        var alias = admin.ListHosted().SingleOrDefault(i => i.SourceId == 3246316298UL);
        check(alias != null && alias.Id >= WorkshopConstants.AliasBase && alias.Id <= WorkshopConstants.AliasMax && alias.Public && admin.SuggestionStates().Single(x => x.Suggestion.Id == 3246316298UL).HostedId == alias.Id,
            "suggestion add: a Steam id above 2^31 is hosted under a local alias, made public and shown as Hosted");
        if (alias != null) admin.Delete(alias.Id); // give the alias back: the alias checks that follow expect the first free one

        // The page handler: a request without an admin session is refused before anything starts.
        var before2 = runner.Requests.Count;
        var scFolder = Path.Combine(Path.GetTempPath(), "skynet-sc-denied-" + Guid.NewGuid().ToString("N")[..8]);
        var scLocator = new SteamCmdLocator(null, scFolder, null, () => "", _ => false, null);
        var scProvisioner = new SteamCmdProvisioner(scLocator, new FakeRunner(), new SteamCmdGate());
        var model = new WorkshopModel(state, admin, new AdminAuditService(factory), scLocator, scProvisioner)
        {
            PageContext = new Microsoft.AspNetCore.Mvc.RazorPages.PageContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        var denied = model.OnPostAddSuggestion("4390002");
        check(denied is Microsoft.AspNetCore.Mvc.RedirectToPageResult && runner.Requests.Count == before2 && admin.FetchStatus.State != "running", "suggestion add: the page handler refuses a request without an admin session and starts nothing");
        model.HttpContext.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        check(model.OnPostAddSuggestion("4390002") is Microsoft.AspNetCore.Mvc.JsonResult { StatusCode: 401 } && runner.Requests.Count == before2, "suggestion add: an anonymous ajax call answers 401");
        check(model.OnPostSteamCmdPrepare() is Microsoft.AspNetCore.Mvc.JsonResult { StatusCode: 401 } && model.OnPostSteamCmdPath(@"C:\x\steamcmd.exe") is Microsoft.AspNetCore.Mvc.JsonResult { StatusCode: 401 } && model.OnGetSteamCmdStatus() is Microsoft.AspNetCore.Mvc.JsonResult { StatusCode: 401 }
            && scProvisioner.CurrentJob == null && scLocator.SavedPath.Length == 0 && !Directory.Exists(scFolder), "steamcmd admin handlers: an anonymous caller is refused (401) and nothing starts or is saved");
    }
}
