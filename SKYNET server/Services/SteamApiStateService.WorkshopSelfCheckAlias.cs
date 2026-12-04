using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

// Part of `--verify-workshop`: Steam ids at or above 2^31 are hosted under a local alias (the game only resolves ids below 2^31).
public sealed partial class SteamApiStateService
{
    private static void RunWorkshopAliasChecks(IDbContextFactory<SteamDbContext> factory, WorkshopStorage storage, SteamApiStateService state, string work, Action<bool, string> check)
    {
        var import = new WorkshopImportService(factory, storage, state.EnsureWorkshopPseudoOwner);
        var runner = new FakeRunner();
        var options = new SteamCmdOptions { ExePath = Environment.ProcessPath ?? "C:\\Windows\\System32\\cmd.exe", Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 };
        var steamCmd = new SteamCmdService(import, options, runner);
        var admin = new WorkshopAdminService(factory, import, steamCmd, null);

        var source = Path.Combine(work, "alias-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "hero_selection.lua"), "function Think() end");

        const ulong Big1 = 3_246_316_298UL, Big2 = 3_246_316_299UL, Edge = 2_147_483_648UL, Below = 2_147_483_647UL;
        ulong aliasBase = WorkshopConstants.AliasBase;
        // The state of the shared test database decides the first alias: max(existing in range) + 1.
        ulong firstAlias;
        using (var db = factory.CreateDbContext())
        {
            var inRange = db.WorkshopItems.AsNoTracking().Where(r => r.PublishedFileId >= aliasBase && r.PublishedFileId <= WorkshopConstants.AliasMax).Select(r => r.PublishedFileId).ToList();
            firstAlias = inRange.Count == 0 ? aliasBase : inRange.Max() + 1;
        }

        // Below the threshold: unchanged, no source id.
        var small = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = 855_965_029, Title = "small" });
        check(small.Success && small.PublishedFileId == 855_965_029 && small.SourceId == 0 && GetRow(factory, 855_965_029).SourceId == 0, "alias: an id below 2^31 is stored unchanged");

        // At or above: alias.
        var big = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big1, Title = "OpenHyperAI" });
        check(big.Success && big.PublishedFileId == firstAlias && big.SourceId == Big1 && firstAlias >= aliasBase && firstAlias <= WorkshopConstants.AliasMax, $"alias: {Big1} gets the first free alias {firstAlias}");
        var bigRow = GetRow(factory, firstAlias);
        check(bigRow.Hosted && bigRow.SourceId == Big1 && bigRow.Title == "OpenHyperAI" && bigRow.Revision == 1, "alias: the row is stored under the alias with the source id recorded");
        check(File.Exists(Path.Combine(storage.RevisionDirectory(570, firstAlias, 1), "package.zip")) && !Directory.Exists(storage.ItemDirectory(570, Big1)), "alias: the package lives in Data\\Workshop\\570\\<alias>\\r1, nothing under the source id");
        using (var db = factory.CreateDbContext())
        {
            check(!db.WorkshopItems.Any(r => r.PublishedFileId == Big1), "alias: no row exists under the source id");
        }

        var edge = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Edge });
        check(edge.Success && edge.SourceId == Edge && edge.PublishedFileId == firstAlias + 1, "alias: 2147483648 (the threshold itself) is aliased, monotonic (+1)");

        // The same source again updates the same item.
        var again = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big1 });
        check(again.Success && again.PublishedFileId == firstAlias && again.Revision == 2 && GetRow(factory, firstAlias).Title == "OpenHyperAI", "alias: importing the same source id again updates the same alias (revision 2, title kept)");
        using (var db = factory.CreateDbContext())
        {
            check(db.WorkshopItems.Count(r => r.SourceId == Big1) == 1, "alias: still exactly one row for the source id");
        }

        // A second source gets another alias.
        var other = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big2 });
        check(other.Success && other.PublishedFileId == firstAlias + 2 && other.PublishedFileId != big.PublishedFileId, "alias: a different source id gets a different alias");

        // Served: only the alias is known to the client endpoints.
        SetHostedRow(factory, firstAlias, r => { r.Visibility = WorkshopConstants.VisibilityPublic; r.License = "GPL-3.0"; });
        check(state.GetServableHostedRow(firstAlias) != null && state.GetServableHostedRow(Big1) == null, "alias: the client endpoints serve the alias and know nothing of the source id");

        // Admin: shown with both ids, all handlers take the alias.
        var listed = admin.ListHosted().Single(i => i.Id == firstAlias);
        check(listed.SourceId == Big1 && admin.ListHosted().Single(i => i.Id == 855_965_029).SourceId == 0, "alias: the admin list carries the source id (0 for a plain item)");
        check(big.Success && WorkshopAdminService.DescribeId(firstAlias, Big1) == $"Steam id {Big1}, hosted as {firstAlias}" && WorkshopAdminService.DescribeId(77, 0) == "77", "alias: the admin text names both ids");
        var folderResult = admin.ImportFolder(source, Big1.ToString(), "", "", "");
        check(folderResult.Success && folderResult.PublishedFileId == firstAlias && folderResult.Message.Contains($"Steam id {Big1}, hosted as {firstAlias}"), "alias: the admin import message shows 'Steam id X, hosted as Y'");
        var zipPath = Path.Combine(work, "alias-upload.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(source, zipPath);
        var zipResult = admin.ImportZip(zipPath, Big2.ToString(), "", "", "");
        check(zipResult.Success && zipResult.PublishedFileId == firstAlias + 2, "alias: a zip import with a large id uses the alias too");
        check(admin.Update(firstAlias, "Renamed", "", "GPL-3.0", "").Success && admin.SetVisibility(firstAlias, false).Success && admin.SetVisibility(firstAlias, true).Success, "alias: update, hide and show take the alias");

        // steamcmd: downloads the SOURCE id, stores under the alias.
        const ulong Fetched = 3_300_000_001UL;
        runner.Behavior = request =>
        {
            WriteTree(request.WorkingDirectory, Fetched, ("hero_selection.lua", "x"));
            return new WorkshopProcessResult(0, false, false, string.Empty);
        };
        var fetched = steamCmd.Fetch(true, 570, Fetched.ToString(), new WorkshopImportRequest { Title = "Fetched big" });
        check(fetched.Success && runner.Requests[^1].Arguments.Contains(Fetched.ToString()) && fetched.Import!.SourceId == Fetched &&
              fetched.Import.PublishedFileId >= aliasBase && GetRow(factory, fetched.Import.PublishedFileId).SourceId == Fetched && GetRow(factory, fetched.Import.PublishedFileId).Source == "steamcmd",
            "alias: steamcmd downloads the source id and stores the item under an alias");
        var fetchedAgain = steamCmd.Fetch(true, 570, Fetched.ToString(), new WorkshopImportRequest());
        check(fetchedAgain.Success && fetchedAgain.Import!.PublishedFileId == fetched.Import.PublishedFileId && fetchedAgain.Import.Revision == 2, "alias: a second fetch of the same source updates the same alias");

        // Delete, then re-import.
        var highest = fetched.Import.PublishedFileId;
        check(admin.Delete(highest).Success && !admin.ListHosted().Any(i => i.Id == highest) && !Directory.Exists(storage.ItemDirectory(570, highest)), "alias: delete by the alias removes the row and its files");
        var reimport = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Fetched });
        check(reimport.Success && reimport.PublishedFileId == highest && reimport.Revision == 1, "alias: deleting the highest alias and importing again reuses it (documented), as a fresh revision 1");
        var lowerDelete = admin.Delete(firstAlias + 1).Success; // Edge
        var lowerAgain = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Edge });
        check(lowerDelete && lowerAgain.Success && lowerAgain.PublishedFileId > highest && lowerAgain.PublishedFileId != firstAlias && lowerAgain.PublishedFileId != firstAlias + 2, "alias: re-importing a deleted lower alias gets a new one above the highest, never a live one");

        // Hostile ids stay refused (no alias, nothing stored).
        foreach (var bad in new[] { "18446744073709551615", "9223372036854775808", "0", "-1", "abc", "12 34", "99999999999999999999999" })
        {
            check(!WorkshopAdminService.TryParseOptionalId(bad, out _) && !admin.ImportFolder(source, bad, "", "", "").Success, $"alias: hostile id '{bad}' is refused");
        }

        check(!SteamCmdService.TryParseItemId("18446744073709551615", out _) && !SteamCmdService.TryParseItemId("9223372036854775808", out _) && SteamCmdService.TryParseItemId("9223372036854775807", out _),
            "alias: ids above the signed 64-bit range are refused, the largest valid one still parses");
        var overflow = import.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = ulong.MaxValue });
        check(overflow.Status == WorkshopImportStatus.Invalid && overflow.Message.Contains("range"), "alias: the import service itself refuses ulong.MaxValue");
        check(!admin.ImportFolder(source, "18446744073709551615", "", "", "").Success && !admin.ImportFolder(source, "-1", "", "", "").Success && !admin.ImportFolder(source, "abc", "", "", "").Success, "alias: the admin import refuses the overflow, negative and non-numeric ids");
        var countBefore = admin.ListHosted().Count;
        var localEmpty = admin.ImportFolder(source, "", "", "", "");
        check(localEmpty.Success && localEmpty.PublishedFileId >= aliasBase && localEmpty.PublishedFileId <= WorkshopConstants.AliasMax && admin.ListHosted().Count == countBefore + 1, "alias: an empty id gets the next free id of the alias range (below 2^31)");

        // Exhaustion and start-above-existing in their own database.
        var path = Path.Combine(work, "alias-range.db");
        var rangeFactory = new TestSteamDbFactory(path);
        using (var context = rangeFactory.CreateDbContext())
        {
            context.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            context.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 2_000_000_001UL, CreatorAppId = 570, ConsumerAppId = 570, Title = "control", Hosted = true, Kind = "botscript", Revision = 1 });
            context.SaveChanges();
        }

        var rangeStorage = new WorkshopStorage(Path.Combine(work, "range-data"));
        var rangeImport = new WorkshopImportService(rangeFactory, rangeStorage, () => WorkshopConstants.PseudoOwnerSteamId);
        var next = rangeImport.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big1 });
        check(next.Success && next.PublishedFileId == 2_000_000_002UL, "alias: aliases start above the highest existing id of the range (the control item 2000000001 is left alone)");
        var controlRow = GetRow(rangeFactory, 2_000_000_001UL);
        check(controlRow.Title == "control" && controlRow.SourceId == 0, "alias: the existing item is untouched");
        var below = rangeImport.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Below });
        check(below.Success && below.PublishedFileId == Below && below.SourceId == 0, "alias: 2147483647 (the last id below the threshold) is stored unchanged (and fills the alias range)");

        // Legacy local ids (>= 90_000_000_000, from older databases) are left alone and keep being listed.
        using (var context = rangeFactory.CreateDbContext())
        {
            context.WorkshopItems.Add(new WorkshopItemRecord { PublishedFileId = 90_000_000_005UL, CreatorAppId = 570, ConsumerAppId = 570, Title = "legacy local", Hosted = true, Kind = "botscript", Revision = 1 });
            context.SaveChanges();
        }

        var rangeAdmin = new WorkshopAdminService(rangeFactory, rangeImport, steamCmd, null);
        check(rangeAdmin.ListHosted().Any(i => i.Id == 90_000_000_005UL && i.Title == "legacy local") && GetRow(rangeFactory, 90_000_000_005UL).SourceId == 0, "alias: a legacy local id (90_000_000_005) from an older database is untouched and still listed");
        var emptyFull = rangeImport.ImportFolder(source, new WorkshopImportRequest());
        check(emptyFull.Status == WorkshopImportStatus.Invalid && emptyFull.Message.Contains("exhausted"), "alias: an empty id with the range full is refused with the same range message");
        var full = rangeImport.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big2 });
        check(full.Status == WorkshopImportStatus.Invalid && full.Message.Contains("exhausted"), "alias: an exhausted range is refused with a clear message" + (full.Success ? string.Empty : " (" + full.Message + ")"));
        var knownStill = rangeImport.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = Big1 });
        check(knownStill.Success && knownStill.PublishedFileId == 2_000_000_002UL, "alias: with the range full, an already aliased source still updates");
        check(rangeImport.ImportFolder(source, new WorkshopImportRequest { PublishedFileId = 123_456 }).Success, "alias: with the range full, ids below the threshold still import");
        SqliteClear();
    }

    private static void SqliteClear() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
}
