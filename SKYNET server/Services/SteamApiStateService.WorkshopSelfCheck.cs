using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;
using SKYNET_server.Persistence;
using SKYNET_server.Persistence.Entities;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services;

public sealed partial class SteamApiStateService
{
    private const string RealItemFolder = @"D:\SteamLibrary\steamapps\workshop\content\570\855965029";
    private const ulong RealItemId = 855965029UL;

    /// <summary>
    /// Self-check of the hosted Workshop foundation (schema v6, import validator and packager, ownership and visibility rules,
    /// steamcmd service with a fake runner). Temporary databases and folders only; nothing listens on a port.
    /// Optional environment: SKYNET_VERIFY_SCRATCH (work area), SKYNET_VERIFY_STEAMDB_COPY (a copy of a live steam.db to migrate).
    /// Run with `--verify-workshop`.
    /// </summary>
    public static bool RunWorkshopSelfCheck(Action<string>? write = null)
    {
        write ??= _ => { };
        var failures = 0;
        void Check(bool condition, string name)
        {
            write($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition)
            {
                failures++;
            }
        }

        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        if (string.IsNullOrWhiteSpace(scratchBase) || !Directory.Exists(scratchBase))
        {
            scratchBase = Path.GetTempPath();
        }

        var work = Path.Combine(scratchBase, "skynet-verify-workshop-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            RunWorkshopSchemaChecks(work, Check);
            RunWorkshopServiceChecks(work, Check);
            RunSteamCmdResolverChecks(work, Check);
        }
        catch (Exception ex)
        {
            Check(false, "self-check crashed: " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        write(failures == 0 ? "Workshop self-check: PASS" : $"Workshop self-check: FAIL ({failures})");
        return failures == 0;
    }

    private sealed class TestSteamDbFactory : IDbContextFactory<SteamDbContext>
    {
        private readonly DbContextOptions<SteamDbContext> _options;
        public TestSteamDbFactory(string path) => _options = new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        public SteamDbContext CreateDbContext() => new(_options);
    }

    private static List<string> TableColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            result.Add(reader.GetString(reader.GetOrdinal("name")));
        }

        return result;
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    // ---- schema v5 -> v6 -------------------------------------------------------------------------
    private static void RunWorkshopSchemaChecks(string work, Action<bool, string> check)
    {
        string[] newColumns = { "Hosted", "Kind", "Revision", "ContentSha256", "FileCount", "PreviewFile", "License", "SourceNote", "Source", "SourceId" };

        // A v5 database: the hosted columns do not exist and the version row says 5.
        var path = Path.Combine(work, "v5.db");
        using (var context = new SteamDbContext(new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options))
        {
            context.Database.EnsureCreated();
            foreach (var column in newColumns)
            {
                context.Database.ExecuteSqlRaw($"ALTER TABLE WorkshopItems DROP COLUMN {column};");
            }

            // A real v5 table has none of the v9 metadata columns either (they are not part of newColumns: the v6 step must not add them).
            foreach (var column in new[] { "MetaSource", "MetaLocks", "MetaRev", "SteamSubscriptions", "SteamFavorited", "SteamViews", "SteamSnapshotAt", "SteamCreatorId", "SteamFileSize" })
            {
                context.Database.ExecuteSqlRaw($"ALTER TABLE WorkshopItems DROP COLUMN {column};");
            }

            context.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS SchemaVersions (Component TEXT NOT NULL PRIMARY KEY, Version INTEGER NOT NULL, AppliedAtUtc TEXT NOT NULL);");
            context.Database.ExecuteSqlRaw("INSERT OR REPLACE INTO SchemaVersions VALUES ('steam-core', 5, '2026-01-01T00:00:00Z');");
            context.Database.ExecuteSqlRaw("""
                INSERT INTO WorkshopItems (PublishedFileId, CreatorAppId, ConsumerAppId, OwnerSteamId, FileType, Title, Description, Tags, FileName, Metadata, PreviewUrl,
                    Visibility, Banned, AcceptedForUse, TimeCreated, TimeUpdated, FileSize, TotalFilesSize, VotesUp, VotesDown, Score)
                VALUES (1234, 570, 570, 76561197960287930, 0, 'Old item', 'd', 't', 'f', 'm', 'u', 0, 0, 1, 10, 11, 5, 5, 3, 1, 0.5);
                """);
            context.Database.ExecuteSqlRaw("INSERT INTO WorkshopSubscriptions VALUES (76561197960287930, 570, 1234, '2026-01-01T00:00:00Z', 0);");

            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            check(!TableColumns(connection, "WorkshopItems").Contains("Hosted"), "schema: the fixture really is a v5 table (no Hosted column)");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            var columns = TableColumns(connection, "WorkshopItems");
            check(newColumns.All(columns.Contains), "schema: v6 adds the hosted columns");
            check(ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'") == 9, "schema: steam-core is now 9");
            var old = context.WorkshopItems.AsNoTracking().Single(i => i.PublishedFileId == 1234);
            check(!old.Hosted && old.Revision == 0 && old.Title == "Old item" && old.VotesUp == 3 && old.Kind.Length == 0, "schema: an old row keeps working (not hosted, data intact)");
            check(ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopSubscriptions") == 1, "schema: subscriptions untouched");
            // Idempotent: again at 6, and again forced through the step from version 5.
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            context.Database.ExecuteSqlRaw("UPDATE SchemaVersions SET Version=5 WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            check(TableColumns(connection, "WorkshopItems").Count(c => c == "Hosted") == 1 && ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'") == 9,
                "schema: the schema step is idempotent");
            // From version 0 (everything runs again) it must not fail either.
            context.Database.ExecuteSqlRaw("DELETE FROM SchemaVersions WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            check(ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'") == 9, "schema: a rerun from version 0 also ends at 9");
        }

        RunWorkshopMigrationV9Checks(work, check);

        var copy = Environment.GetEnvironmentVariable("SKYNET_VERIFY_STEAMDB_COPY");
        if (!string.IsNullOrWhiteSpace(copy) && File.Exists(copy))
        {
            var target = Path.Combine(work, "live-copy.db");
            File.Copy(copy, target, overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                if (File.Exists(copy + suffix))
                {
                    File.Copy(copy + suffix, target + suffix, overwrite: true);
                }
            }

            using var context = new SteamDbContext(new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={target};Pooling=False").Options);
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            var before = (ScalarLong(connection, "SELECT COUNT(*) FROM Users"), ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems"), ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'"));
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            var after = (ScalarLong(connection, "SELECT COUNT(*) FROM Users"), ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems"), ScalarLong(connection, "SELECT Version FROM SchemaVersions WHERE Component='steam-core'"));
            check(after.Item3 == 9 && before.Item1 == after.Item1 && before.Item2 == after.Item2 && TableColumns(connection, "WorkshopItems").Contains("Hosted"),
                $"schema: copy of the live steam.db migrated (version {before.Item3} -> {after.Item3}, users {after.Item1}, items {after.Item2}, nothing lost)");
            _ = context.WorkshopItems.AsNoTracking().Count();
            // The protection step on the real rows: a manual title is locked, a placeholder row stays fetchable; running it again changes nothing.
            var locksNow = ScalarLong(connection, "SELECT IFNULL(SUM(MetaLocks * 1000 + LENGTH(MetaSource)), 0) FROM WorkshopItems");
            context.Database.ExecuteSqlRaw("UPDATE SchemaVersions SET Version = 8 WHERE Component='steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            check(ScalarLong(connection, "SELECT IFNULL(SUM(MetaLocks * 1000 + LENGTH(MetaSource)), 0) FROM WorkshopItems") == locksNow, "schema: the v9 protection step run again on the live copy changes nothing");
            check(ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems WHERE Hosted = 1 AND Title NOT GLOB 'Workshop item [0-9]*' AND (MetaLocks & 1) = 0") == 0 &&
                  ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems WHERE Hosted = 1 AND Description <> '' AND (MetaLocks & 2) = 0") == 0 &&
                  ScalarLong(connection, "SELECT COUNT(*) FROM WorkshopItems WHERE Hosted = 1 AND Title GLOB 'Workshop item [0-9]*' AND Description = '' AND MetaLocks <> 0") == 0,
                "schema: on the live copy every edited title/description is locked and every untouched placeholder row (empty description) stays unlocked");
        }
        else
        {
            check(true, "schema: live-copy migration SKIPPED (SKYNET_VERIFY_STEAMDB_COPY not set)");
        }
    }

    // ---- everything that needs a database and a service ----------------------------------------------
    private static void RunWorkshopServiceChecks(string work, Action<bool, string> check)
    {
        var dbPath = Path.Combine(work, "steam.db");
        var factory = new TestSteamDbFactory(dbPath);
        using (var context = factory.CreateDbContext())
        {
            context.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
        }

        var dataRoot = Path.Combine(work, "data");
        var storage = new WorkshopStorage(dataRoot);

        var service = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
        void Set(string field, object value) =>
            typeof(SteamApiStateService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);
        Set("_sync", new object());
        Set("_sessions", new Dictionary<string, ApiSession>(StringComparer.Ordinal));
        Set("_events", new List<ApiQueuedEvent>());
        Set("_flushSignal", new ManualResetEventSlim(false));
        Set("_presenceTimeout", TimeSpan.FromSeconds(90));
        Set("_sessionTimeout", TimeSpan.FromMinutes(30));
        Set("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
        Set("_gameServerLeases", new Dictionary<ulong, DateTime>());
        Set("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
        Set("_logger", NullLogger<SteamApiStateService>.Instance);
        Set("_state", new ApiState());
        Set("_steamDbFactory", factory);
        var hostEnvironment = new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { ContentRootPath = work };
        var catalogConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Data:Root"] = Path.Combine(work, "catalogs") }).Build();
        Set("_achievementCatalog", new GameAchievementCatalogService(hostEnvironment, catalogConfiguration, NullLogger<GameAchievementCatalogService>.Instance));
        Set("_statCatalog", new GameStatCatalogService(hostEnvironment, catalogConfiguration, NullLogger<GameStatCatalogService>.Instance));

        var import = new WorkshopImportService(factory, storage, service.EnsureWorkshopPseudoOwner);
        var fixtures = Path.Combine(work, "fixtures");
        Directory.CreateDirectory(fixtures);
        var utf8Name = "docs/api/\u5B98\u65B9\u673A\u5668\u4EBA\u811A\u672C_2019.txt";

        // ---- fixture helpers ------------------------------------------------------------------------
        var zipCounter = 0;
        string MakeZip(IEnumerable<(string Name, byte[] Data, int? Attributes)> entries, CompressionLevel level = CompressionLevel.Optimal)
        {
            var path = Path.Combine(fixtures, $"z{++zipCounter}.zip");
            using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
            {
                foreach (var (name, data, attributes) in entries)
                {
                    var entry = zip.CreateEntry(name, level);
                    if (attributes.HasValue)
                    {
                        entry.ExternalAttributes = attributes.Value;
                    }

                    if (!name.EndsWith('/'))
                    {
                        using var stream = entry.Open();
                        stream.Write(data, 0, data.Length);
                    }
                }
            }

            return path;
        }

        static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
        static (string, byte[], int?) E(string name, string content = "x") => (name, Text(content), null);
        var baseEntry = E("hero_selection.lua", "function Think() end");

        static byte[] RandomText(int bytes) { var data = new byte[bytes]; RandomNumberGenerator.Fill(data); return data; }
        ulong nextId = 5_000_000;
        WorkshopImportResult ImportZipFile(string zip, WorkshopImportService? with = null, ulong id = 0, uint app = 570) =>
            (with ?? import).ImportZip(zip, new WorkshopImportRequest { PublishedFileId = id != 0 ? id : ++nextId, AppId = app });

        void Refused(string name, IEnumerable<(string, byte[], int?)> entries, string? contains = null, WorkshopImportService? with = null)
        {
            var result = ImportZipFile(MakeZip(entries), with);
            check(result.Status == WorkshopImportStatus.Invalid && (contains == null || result.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)),
                $"import refuses: {name}" + (result.Status == WorkshopImportStatus.Invalid ? $" ({result.Message})" : $" (got {result.Status})"));
        }

        void Accepted(string name, IEnumerable<(string, byte[], int?)> entries)
        {
            var result = ImportZipFile(MakeZip(entries));
            check(result.Success, $"import accepts: {name}" + (result.Success ? string.Empty : $" ({result.Message})"));
        }

        // ---- valid sources --------------------------------------------------------------------------
        var folder = Path.Combine(fixtures, "good");
        Directory.CreateDirectory(Path.Combine(folder, "docs", "api"));
        Directory.CreateDirectory(Path.Combine(folder, ".hidden"));
        File.WriteAllText(Path.Combine(folder, "hero_selection.lua"), "function Think() end");
        File.WriteAllText(Path.Combine(folder, "ability_item_usage_generic.lua"), "-- noop");
        File.WriteAllText(Path.Combine(folder, "LICENSE"), "GNU GENERAL PUBLIC LICENSE test");
        File.WriteAllText(Path.Combine(folder, ".gitignore"), "*.tmp");
        File.WriteAllText(Path.Combine(folder, ".hidden", "x.lua"), "-- leading dot segment");
        File.WriteAllText(Path.Combine(folder, utf8Name.Replace('/', Path.DirectorySeparatorChar)), "utf8 doc");
        var goodRequest = new WorkshopImportRequest { PublishedFileId = 777, Title = "Fixture", License = "GPL-3.0", Preview = MakePng(32, 32, 40) };
        var first = import.ImportFolder(folder, goodRequest);
        check(first.Success && first.Revision == 1 && first.Package != null && first.Package.FileCount == 6,
            "valid folder imports as revision 1 (dotfile, leading-dot folder, LICENSE, UTF-8 name)" + (first.Success ? string.Empty : " (" + first.Message + ")"));
        var revisionDirectory = storage.RevisionDirectory(570, 777, 1);
        check(File.Exists(Path.Combine(revisionDirectory, "package.zip")) && File.Exists(Path.Combine(revisionDirectory, "manifest.json")) && File.Exists(Path.Combine(revisionDirectory, "preview.png")),
            "storage: Data\\Workshop\\570\\<id>\\r<rev>\\ holds package.zip, manifest.json and the validated preview");
        var row1 = GetRow(factory, 777);
        check(row1.Hosted && row1.Kind == "botscript" && row1.Revision == 1 && row1.ContentSha256 == first.Package!.PackageSha256 && row1.FileCount == 6 &&
              row1.Visibility == WorkshopConstants.VisibilityPrivate && row1.OwnerSteamId == WorkshopConstants.PseudoOwnerSteamId && row1.VotesUp == 0 && row1.License == "GPL-3.0" &&
              row1.Source == "folder" && row1.PreviewFile == "preview.png" && row1.ConsumerAppId == 570,
            "row: hosted, born hidden, owned by the pseudo user, no votes, hash/licence/source stored");

        var names = ZipEntryNames(Path.Combine(revisionDirectory, "package.zip"));
        check(names.SequenceEqual(names.OrderBy(n => n, StringComparer.Ordinal)), "package: entries are sorted");
        check(names.Contains(utf8Name) && names.Contains(".gitignore") && names.Contains("LICENSE") && names.Contains(".hidden/x.lua"), "package: dotfiles, LICENSE and the UTF-8 name are in the zip with their exact names");
        var flags = ZipEntryFlags(Path.Combine(revisionDirectory, "package.zip"));
        check(flags[utf8Name] && !flags["hero_selection.lua"] && !flags[".gitignore"], "package: UTF-8 flag (bit 11) set exactly on the non-ASCII name");

        // Re-import: revision +1, same content gives the same bytes, the old revision folder is gone, subscriptions survive.
        using (var db = factory.CreateDbContext())
        {
            db.WorkshopSubscriptions.Add(new WorkshopSubscriptionRecord { SteamId = 76561197960287930UL, AppId = 570, PublishedFileId = 777, SubscribedAtUtc = DateTime.UtcNow });
            db.SaveChanges();
        }

        var second = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 777 });
        check(second.Success && second.Revision == 2 && second.Package!.PackageSha256 == first.Package.PackageSha256, "re-import: revision 2 and a deterministic package (same bytes)");
        check(!Directory.Exists(revisionDirectory) && Directory.Exists(storage.RevisionDirectory(570, 777, 2)), "re-import: only the latest revision folder is kept");
        using (var db = factory.CreateDbContext())
        {
            var row = db.WorkshopItems.AsNoTracking().Single(i => i.PublishedFileId == 777);
            check(row.Revision == 2 && row.Title == "Fixture" && db.WorkshopSubscriptions.Count(s => s.PublishedFileId == 777) == 1, "re-import: title kept and subscriptions kept");
        }

        // A failing re-import keeps serving the previous revision.
        var failed = ImportZipFile(MakeZip(new[] { E("evil.dll", "MZ") }), id: 777);
        check(failed.Status == WorkshopImportStatus.Invalid && GetRow(factory, 777).Revision == 2 && File.Exists(Path.Combine(storage.RevisionDirectory(570, 777, 2), "package.zip")),
            "a failed re-import leaves revision 2 serving");

        // Valid zip, wrapped in one top-level folder.
        var wrapped = ImportZipFile(MakeZip(new[] { E("pkg/hero_selection.lua"), E("pkg/sub/a.txt"), ("pkg/sub/", Array.Empty<byte>(), (int?)null) }));
        check(wrapped.Success && ZipEntryNames(wrapped.Package!.PackagePath).SequenceEqual(new[] { "hero_selection.lua", "sub/a.txt" }), "valid zip imports, a single wrapping top-level folder is stripped");
        Accepted("two top-level folders plus a root file (nothing stripped)", new[] { E("a/x.lua"), E("b/y.lua"), E("root.lua") });
        var localA = import.ImportZip(MakeZip(new[] { baseEntry }), new WorkshopImportRequest());
        var localB = import.ImportZip(MakeZip(new[] { baseEntry }), new WorkshopImportRequest());
        check(localA.Success && localB.Success && localA.PublishedFileId >= WorkshopConstants.AliasBase && localA.PublishedFileId <= WorkshopConstants.AliasMax && localB.PublishedFileId == localA.PublishedFileId + 1, "ids without a Steam id come from the alias range 2000000001..2147483647 (first free = highest + 1)");

        // ---- path rules ------------------------------------------------------------------------------
        Refused("zip-slip ../x", new[] { baseEntry, E("../x.lua") }, "zip-slip");
        Refused("zip-slip a/../../x", new[] { baseEntry, E("a/../../x.lua") }, "zip-slip");
        Refused("zip-slip with backslashes", new[] { baseEntry, E("..\\x.lua") });
        Refused("absolute path", new[] { baseEntry, E("/abs.lua") });
        Refused("drive letter", new[] { baseEntry, E("C:/x.lua") });
        Refused("NTFS stream", new[] { baseEntry, E("a.lua:stream") });
        Refused("empty segment", new[] { baseEntry, E("a//b.lua") });
        Refused("control character", new[] { baseEntry, E("a\u0001b.lua") });
        Refused("case-insensitive duplicate", new[] { baseEntry, E("A.lua"), E("a.lua") }, "duplicate");
        Refused("NFC duplicate (composed vs decomposed)", new[] { baseEntry, E("\u00E9.lua"), E("e\u0301.lua") }, "duplicate");
        Refused("duplicate that differs only by non-ASCII case", new[] { baseEntry, E("\u00C9.lua"), E("\u00E9.lua") }, "duplicate");
        Refused("file and folder with the same name", new[] { baseEntry, E("a"), E("a/b.lua") }, "both a file and a folder");
        foreach (var reserved in new[] { "CON.lua", "aux", "dir/nul.txt", "COM1.txt", "lpt9.lua", "prn" })
        {
            Refused($"reserved device name '{reserved}'", new[] { baseEntry, E(reserved) }, "reserved");
        }

        Refused("trailing dot", new[] { baseEntry, E("a.lua.") }, "dot or a space");
        Refused("trailing space", new[] { baseEntry, E("a.lua ") }, "dot or a space");
        Refused("folder with a trailing space", new[] { baseEntry, E("dir /x.lua") }, "dot or a space");
        Refused("path longer than 150", new[] { baseEntry, E(new string('d', 80) + "/" + new string('f', 71) + ".lua") }, "150");
        Accepted("path of exactly 150 characters", new[] { baseEntry, E(new string('d', 80) + "/" + new string('f', 65) + ".lua") });
        Accepted("dotfile and leading-dot folder", new[] { baseEntry, E(".gitignore"), E(".github/x.md") });
        Accepted("non-ASCII names", new[] { baseEntry, E("\u5B98\u65B9/\u00E9\u00E8.txt"), E("\u0434\u043E\u043A.md") });
        Accepted("files without extension", new[] { baseEntry, E("LICENSE"), E("README"), E("sub/NOTICE") });
        foreach (var extension in new[] { "dll", "exe", "html", "svg", "css", "js", "bat", "cmd", "ps1", "vbs", "lnk", "scr", "msi", "vpk", "png", "csv", "ini" })
        {
            Refused($"forbidden extension .{extension}", new[] { baseEntry, E("x." + extension) }, "not allowed");
        }

        Refused("dotfile that is really an executable extension (.exe)", new[] { baseEntry, E(".exe") }, "not allowed");
        Refused("double extension x.lua.exe", new[] { baseEntry, E("x.lua.exe") }, "not allowed");
        Refused("empty package", new[] { ("only-dir/", Array.Empty<byte>(), (int?)null) });
        Refused("no .lua in the root for a bot script", new[] { E("README.md"), E("sub/a.lua") }, ".lua");

        // ---- symlinks, reparse points, special entries ------------------------------------------------
        Refused("zip entry that is a unix symlink", new[] { baseEntry, ("link.lua", Text("target"), (int?)(0xA1FF << 16)) }, "symlink");
        Refused("zip entry that is a unix device", new[] { baseEntry, ("dev.lua", Text(""), (int?)(0x21B6 << 16)) }, "symlink");
        var linkFolder = Path.Combine(fixtures, "withlink");
        Directory.CreateDirectory(linkFolder);
        File.WriteAllText(Path.Combine(linkFolder, "hero_selection.lua"), "x");
        var linkTarget = Path.Combine(fixtures, "linktarget");
        Directory.CreateDirectory(linkTarget);
        File.WriteAllText(Path.Combine(linkTarget, "secret.lua"), "secret");
        if (TryCreateLink(Path.Combine(linkFolder, "lnk"), linkTarget))
        {
            var linkResult = import.ImportFolder(linkFolder, new WorkshopImportRequest { PublishedFileId = ++nextId });
            check(linkResult.Status == WorkshopImportStatus.Invalid && linkResult.Message.Contains("link", StringComparison.OrdinalIgnoreCase), "import refuses a folder containing a link (reparse point), not followed: " + linkResult.Message);
            var rootLink = Path.Combine(fixtures, "rootlink");
            TryCreateLink(rootLink, linkFolder);
            var rootResult = import.ImportFolder(rootLink, new WorkshopImportRequest { PublishedFileId = ++nextId });
            check(rootResult.Status == WorkshopImportStatus.Invalid, "import refuses a source folder that itself is a link");
            check(Directory.Exists(linkTarget) && File.Exists(Path.Combine(linkTarget, "secret.lua")), "the link target was not touched");
        }
        else
        {
            check(true, "link fixtures SKIPPED (no junction/symlink could be created here)");
        }

        // ---- limits, counted on inflated bytes ---------------------------------------------------------
        var small = new WorkshopImportService(factory, storage, service.EnsureWorkshopPseudoOwner, new WorkshopLimits { MaxEntries = 10 });
        Refused("too many entries", Enumerable.Range(0, 20).Select(i => E($"f{i}.lua")).Prepend(baseEntry), "too many", small);
        var smallFiles = new WorkshopImportService(factory, storage, service.EnsureWorkshopPseudoOwner, new WorkshopLimits { MaxFileBytes = 1024 * 1024 });
        var random = new byte[2 * 1024 * 1024];
        RandomNumberGenerator.Fill(random);
        Refused("single file above the limit", new[] { baseEntry, ("big.txt", random, (int?)null) }, "too large", smallFiles);
        var smallTotal = new WorkshopImportService(factory, storage, service.EnsureWorkshopPseudoOwner, new WorkshopLimits { MaxTotalBytes = 3 * 1024 * 1024 });
        var chunk = new byte[1024 * 1024];
        RandomNumberGenerator.Fill(chunk);
        Refused("total size above the limit", new[] { baseEntry, ("a.txt", chunk, (int?)null), ("b.txt", chunk, (int?)null), ("c.txt", chunk, (int?)null), ("d.txt", chunk, (int?)null) }, "too large", smallTotal);
        var zeros = new byte[20 * 1024 * 1024];
        Refused("zip bomb (per-entry ratio)", new[] { baseEntry, ("bomb.txt", zeros, (int?)null) }, "ratio");
        var globalBomb = new WorkshopImportService(factory, storage, service.EnsureWorkshopPseudoOwner, new WorkshopLimits { MaxEntryRatio = 100_000 });
        var each = new byte[300 * 1024];
        Refused("zip bomb (global ratio, many mid-sized entries)", new[] { baseEntry }.Concat(Enumerable.Range(0, 20).Select(i => ($"z{i}.txt", each, (int?)null))), "ratio", globalBomb);
        // Lying header: the claimed uncompressed size is smaller than what really inflates.
        var lyingPath = MakeZip(new[] { ("hero_selection.lua", Text(new string('a', 3000)), (int?)null) });
        PatchUncompressedSize(lyingPath, 100);
        var lying = ImportZipFile(lyingPath);
        check(lying.Status == WorkshopImportStatus.Invalid, "lying zip header (declared 100 bytes, really 3000): refused, never imported truncated" + (lying.Success ? " (IMPORTED)" : $" ({lying.Message})"));
        var bigLie = MakeZip(new[] { ("hero_selection.lua", new byte[0], (int?)null), ("big.txt", RandomText(30 * 1024 * 1024 / 8), (int?)null) });
        PatchUncompressedSize(bigLie, 100);
        var bigLying = ImportZipFile(bigLie);
        check(bigLying.Status == WorkshopImportStatus.Invalid, "lying zip header on a large entry is refused" + (bigLying.Success ? " (IMPORTED)" : $" ({bigLying.Message})"));
        var encryptedZip = MakeZip(new[] { baseEntry, E("a.lua", "secret") });
        PatchEncryptedFlag(encryptedZip);
        var encrypted = ImportZipFile(encryptedZip);
        check(encrypted.Status == WorkshopImportStatus.Invalid && encrypted.Message.Contains("encrypted"), "encrypted zip entries (general purpose bit 0) are refused" + (encrypted.Success ? " (IMPORTED)" : $" ({encrypted.Message})"));
        Refused("8.3 alias directory PROGRA~1", new[] { baseEntry, E("PROGRA~1/x.lua") }, "short-name");
        Refused("8.3 alias file LONGNA~1.LUA", new[] { baseEntry, E("LONGNA~1.LUA") }, "short-name");
        Refused("8.3 alias with a higher number a~12.lua", new[] { baseEntry, E("a~12.lua") }, "short-name");
        Accepted("a tilde that is not an 8.3 alias (a~b.lua)", new[] { baseEntry, E("a~b.lua") });
        File.WriteAllBytes(Path.Combine(fixtures, "garbage.zip"), random[..4096]);
        check(ImportZipFile(Path.Combine(fixtures, "garbage.zip")).Status == WorkshopImportStatus.Invalid, "a file that is not a zip is refused");
        check(ImportZipFile(Path.Combine(fixtures, "missing.zip")).Status == WorkshopImportStatus.Invalid, "a missing zip is refused");

        // ---- source folder rules, app rule ------------------------------------------------------------
        check(import.ImportFolder(@"\\server\share\x", new WorkshopImportRequest { PublishedFileId = ++nextId }).Status == WorkshopImportStatus.Invalid, "UNC folder refused");
        check(import.ImportFolder(@"\\?\C:\Windows", new WorkshopImportRequest { PublishedFileId = ++nextId }).Status == WorkshopImportStatus.Invalid, "device path refused");
        check(import.ImportFolder(@"relative\dir", new WorkshopImportRequest { PublishedFileId = ++nextId }).Status == WorkshopImportStatus.Invalid, "relative folder refused");
        check(import.ImportFolder(Path.Combine(fixtures, "does-not-exist"), new WorkshopImportRequest { PublishedFileId = ++nextId }).Status == WorkshopImportStatus.Invalid, "missing folder refused");
        check(ImportZipFile(MakeZip(new[] { baseEntry }), app: 480).Status == WorkshopImportStatus.NotAllowed, "an app other than 570 is refused");
        check(import.ImportZip(MakeZip(new[] { baseEntry }), new WorkshopImportRequest { PublishedFileId = ++nextId, Kind = "map" }).Status == WorkshopImportStatus.Invalid, "a kind other than botscript is refused");
        check(import.ImportZip(MakeZip(new[] { baseEntry }), new WorkshopImportRequest { PublishedFileId = ++nextId, Preview = Encoding.ASCII.GetBytes("<svg onload=alert(1)>") }).Status == WorkshopImportStatus.Invalid, "a preview that is not png/jpeg is refused");
        var stagingLeft = Directory.Exists(storage.StagingRoot) ? Directory.GetDirectories(storage.StagingRoot).Length : 0;
        check(stagingLeft == 0, "no staging folder is left behind after refusals and successes");

        // ---- the real item ------------------------------------------------------------------------------
        RunRealItemCheck(import, check);

        // ---- service rules: pseudo user, visibility, PUT, subscribe ------------------------------------------
        var alice = service.RegisterWeb("alice", "pw", "10.0.0.1")!;
        var bob = service.RegisterWeb("bob", "pw", "10.0.0.2")!;
        var sessionAlice = service.StartSession(new ApiSessionRequest { SteamId = alice.User.SteamId, AppId = 570, ClientInstanceId = "a" }, "10.0.0.1")!;
        var sessionBob480 = service.StartSession(new ApiSessionRequest { SteamId = bob.User.SteamId, AppId = 480, ClientInstanceId = "b" }, "10.0.0.2")!;
        var ownerId = service.EnsureWorkshopPseudoOwner();
        check(ownerId == WorkshopConstants.PseudoOwnerSteamId && service._state.Users.ContainsKey(ownerId), "the pseudo owner exists as a user");
        check(service.StartSession(new ApiSessionRequest { SteamId = ownerId, AppId = 570, ClientInstanceId = "p" }, "10.0.0.9", out var failure) == null && failure == SessionFailure.UnknownIdentity, "the pseudo owner cannot open a session");
        check(service.GetUser(sessionAlice.AccessToken, ownerId)?.PersonaName == WorkshopConstants.PseudoOwnerName, "the pseudo owner still resolves by id");
        lock (service._sync)
        {
            service._state.FriendLinks[alice.User.SteamId].Add(ownerId); // even a stored link never shows it
            service._state.FriendRequests.Add(new ApiFriendRequest { Id = "r1", FromSteamId = ownerId, ToSteamId = alice.User.SteamId });
        }

        check(service.GetWebUsersWithRelationships(sessionAlice.AccessToken).All(u => u.SteamId != ownerId) &&
              service.GetWebUsers(sessionAlice.AccessToken).All(u => u.SteamId != ownerId), "the pseudo owner is absent from the user lists");
        check(service.GetFriends(sessionAlice.AccessToken)!.All(u => u.SteamId != ownerId) && service.GetWebFriends(sessionAlice.AccessToken).All(u => u.SteamId != ownerId), "the pseudo owner is absent from the friends lists (links and pending requests)");
        check(!service.GetWebRelationships(sessionAlice.AccessToken)!.ContainsKey(WorkshopConstants.FormatId(ownerId)), "the pseudo owner is absent from the relationship/presence map");
        lock (service._sync)
        {
            service._state.WebAccounts.Clear();
            var fallbackUser = service.GetDefaultWebUserLocked();
            check(fallbackUser == null || fallbackUser.SteamId != ownerId, "the default web user never falls back to the pseudo owner");
        }

        bool requested;
        lock (service._sync) { requested = service.SendFriendRequestLocked(alice.User.SteamId, ownerId); }
        check(!requested, "nobody can send a friend request to the pseudo owner");

        // Visibility of a hosted row: hidden -> invisible everywhere; public -> visible; banned -> invisible again.
        const ulong hostedId = 888;
        var hosted = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = hostedId, Title = "Hosted" });
        check(hosted.Success, "service fixture: hosted item imported (hidden)");
        var tokenAlice = sessionAlice.AccessToken;
        check(!service.SubscribeWorkshopItem(tokenAlice, hostedId).Success && service.GetWorkshopItem(tokenAlice, hostedId) == null &&
              service.GetWorkshopSubscriptions(tokenAlice)!.Count == 0, "hidden hosted item: invisible to subscribe, get and subscriptions");
        SetHostedRow(factory, hostedId, r => r.Visibility = WorkshopConstants.VisibilityPublic);
        check(service.GetWorkshopItem(tokenAlice, hostedId)?.Title == "Hosted", "public hosted item: visible to get");
        check(!service.SubscribeWorkshopItem(sessionBob480.AccessToken, hostedId).Success && service.GetWorkshopItem(sessionBob480.AccessToken, hostedId) == null, "a session of app 480 cannot see or subscribe a hosted 570 item");
        check(service.SubscribeWorkshopItem(tokenAlice, hostedId).Success && service.GetWorkshopSubscriptions(tokenAlice)!.Count == 1, "public hosted item: subscribe works and the subscription is listed");
        var snapshot = service.StartSession(new ApiSessionRequest { SteamId = alice.User.SteamId, AppId = 570, ClientInstanceId = "a" }, "10.0.0.1")!;
        check(snapshot.WorkshopSubscriptions.Count == 1 && snapshot.WorkshopSubscriptions[0].Item.VotesUp == 0, "public hosted item: in the session snapshot, without votes");
        SetHostedRow(factory, hostedId, r => r.Visibility = WorkshopConstants.VisibilityPrivate);
        var hiddenSnapshot = service.StartSession(new ApiSessionRequest { SteamId = alice.User.SteamId, AppId = 570, ClientInstanceId = "a" }, "10.0.0.1")!;
        check(service.GetWorkshopSubscriptions(tokenAlice)!.Count == 0 && hiddenSnapshot.WorkshopSubscriptions.Count == 0 && service.GetWorkshopItem(tokenAlice, hostedId) == null,
            "an existing subscription to an item that becomes hidden disappears from subscriptions, snapshot and get");
        using (var db = factory.CreateDbContext())
        {
            check(db.WorkshopSubscriptions.Count(s => s.PublishedFileId == hostedId) == 1, "the hidden item's subscription row is kept (it comes back when the item is public again)");
        }

        SetHostedRow(factory, hostedId, r => r.Visibility = WorkshopConstants.VisibilityPublic);
        check(service.GetWorkshopSubscriptions(tokenAlice)!.Count == 1, "visible again after the admin makes it public");
        SetHostedRow(factory, hostedId, r => r.Banned = true);
        check(service.GetWorkshopSubscriptions(tokenAlice)!.Count == 0 && service.GetWorkshopItem(tokenAlice, hostedId) == null && !service.SubscribeWorkshopItem(tokenAlice, hostedId).Success, "a banned hosted item is invisible");
        SetHostedRow(factory, hostedId, r => r.Banned = false);

        // PUT never touches hosted rows; reserved ids are refused; normal user items keep working.
        var before = GetRow(factory, hostedId);
        var put = service.PutWorkshopItem(tokenAlice, hostedId, new ApiWorkshopItem { Title = "pwned", Banned = true, Visibility = 0, VotesUp = 99, Score = 1 });
        var afterRow = GetRow(factory, hostedId);
        check(put == null && afterRow.Title == before.Title && !afterRow.Banned && afterRow.VotesUp == 0 && afterRow.Revision == before.Revision && afterRow.OwnerSteamId == ownerId, "PUT on a hosted id is refused and the row is unchanged");
        check(service.PutWorkshopItem(tokenAlice, WorkshopConstants.LocalIdBase + 77, new ApiWorkshopItem { Title = "local" }) == null, "PUT in the reserved local id range is refused");
        check(WorkshopImportGuard.TryBegin(4_040_404) && service.PutWorkshopItem(tokenAlice, 4_040_404, new ApiWorkshopItem { Title = "race" }) == null, "PUT for an id being imported is refused");
        WorkshopImportGuard.End(4_040_404);
        var created = service.PutWorkshopItem(tokenAlice, 4_040_405, new ApiWorkshopItem { Title = "My item", Visibility = 0, VotesUp = 5 });
        check(created != null && created.Title == "My item" && service.SubscribeWorkshopItem(tokenAlice, 4_040_405).Success && service.GetWorkshopItem(tokenAlice, 4_040_405) != null,
            "a normal client item still works (PUT, get, subscribe)");
        check(service.PutWorkshopItem(sessionBob480.AccessToken, 4_040_405, new ApiWorkshopItem { Title = "steal" }) == null, "another user cannot PUT someone else's item");

        // Conflict with a row a client registered, and its two resolutions.
        var conflict = import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_040_405 });
        check(conflict.Status == WorkshopImportStatus.Conflict && GetRow(factory, 4_040_405).Title == "My item" && !GetRow(factory, 4_040_405).Hosted &&
              !Directory.Exists(storage.ItemDirectory(570, 4_040_405)), "import over a client-registered row stops with a conflict; nothing overwritten, nothing stored");
        check(import.AdoptForeignRow(4_040_405) && GetRow(factory, 4_040_405).Hosted && GetRow(factory, 4_040_405).OwnerSteamId == ownerId && GetRow(factory, 4_040_405).Visibility == WorkshopConstants.VisibilityPrivate, "adopt: the row becomes hosted, hidden, owned by the pseudo user");
        using (var db = factory.CreateDbContext())
        {
            check(db.WorkshopSubscriptions.Any(s => s.PublishedFileId == 4_040_405), "adopt: the old subscriptions are kept");
        }

        SetHostedRow(factory, 4_040_405, r => r.Visibility = WorkshopConstants.VisibilityPublic);
        check(service.GetWorkshopItem(tokenAlice, 4_040_405) == null && !service.SubscribeWorkshopItem(tokenAlice, 4_040_405).Success && service.GetWorkshopSubscriptions(tokenAlice)!.All(x => x.PublishedFileId != 4_040_405),
            "an adopted row without a package (revision 0) is not served even when public");
        check(import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_040_405 }).Revision == 1 && service.GetWorkshopItem(tokenAlice, 4_040_405) != null, "after adopting, the import creates revision 1 and the public item is served");
        service.PutWorkshopItem(tokenAlice, 4_040_406, new ApiWorkshopItem { Title = "Foreign" });
        service.SubscribeWorkshopItem(tokenAlice, 4_040_406);
        check(import.DeleteForeignRow(4_040_406) && import.ImportFolder(folder, new WorkshopImportRequest { PublishedFileId = 4_040_406 }).Success, "delete: the foreign row (and subscriptions) go, then the import works");
        check(!import.DeleteForeignRow(hostedId), "delete refuses hosted rows");

        // ---- steamcmd service with a fake runner, outbound rules, the real process runner ---------------
        RunSteamCmdChecks(factory, storage, service.EnsureWorkshopPseudoOwner, check);
        RunWorkshopAdminChecks(factory, storage, service, work, check);
        RunWorkshopSkipChecks(factory, storage, service.EnsureWorkshopPseudoOwner, work, check);
        RunWorkshopAliasChecks(factory, storage, service, work, check);
        RunWorkshopHttpChecks(factory, storage, service, import, work, check);
        RunOutboundChecks(check);
        RunWorkshopMetadataChecks(factory, storage, service.EnsureWorkshopPseudoOwner, work, check);
        RunProcessRunnerChecks(work, check);
    }

    private static void SetHostedRow(IDbContextFactory<SteamDbContext> factory, ulong id, Action<WorkshopItemRecord> change)
    {
        using var db = factory.CreateDbContext();
        var row = db.WorkshopItems.Single(i => i.PublishedFileId == id);
        change(row);
        db.SaveChanges();
    }

    private static WorkshopItemRecord GetRow(IDbContextFactory<SteamDbContext> factory, ulong id)
    {
        using var db = factory.CreateDbContext();
        return db.WorkshopItems.AsNoTracking().Single(i => i.PublishedFileId == id);
    }

    private static List<string> ZipEntryNames(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries.Select(e => e.FullName).ToList();
    }

    /// <summary>Reads general purpose bit 11 (UTF-8 names) of every central directory record, independently of ZipArchive.</summary>
    private static Dictionary<string, bool> ZipEntryFlags(string zipPath)
    {
        var bytes = File.ReadAllBytes(zipPath);
        var result = new Dictionary<string, bool>();
        for (var i = 0; i + 46 <= bytes.Length; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02)
            {
                var flags = BitConverter.ToUInt16(bytes, i + 8);
                var nameLength = BitConverter.ToUInt16(bytes, i + 28);
                var extra = BitConverter.ToUInt16(bytes, i + 30);
                var comment = BitConverter.ToUInt16(bytes, i + 32);
                var name = Encoding.UTF8.GetString(bytes, i + 46, nameLength);
                result[name] = (flags & 0x0800) != 0;
                i += 45 + nameLength + extra + comment;
            }
        }

        return result;
    }

    private static void PatchUncompressedSize(string zipPath, uint size)
    {
        var bytes = File.ReadAllBytes(zipPath);
        for (var i = 0; i + 46 <= bytes.Length; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04)
            {
                BitConverter.GetBytes(size).CopyTo(bytes, i + 22);
            }
            else if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02)
            {
                BitConverter.GetBytes(size).CopyTo(bytes, i + 24);
            }
        }

        File.WriteAllBytes(zipPath, bytes);
    }

    private static void PatchEncryptedFlag(string zipPath)
    {
        var bytes = File.ReadAllBytes(zipPath);
        for (var i = 0; i + 46 <= bytes.Length; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04)
            {
                bytes[i + 6] |= 1;
            }
            else if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02)
            {
                bytes[i + 8] |= 1;
            }
        }

        File.WriteAllBytes(zipPath, bytes);
    }

    private static bool TryCreateLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // fall through to a junction
        }

        try
        {
            var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit(10000);
            return Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // ---- the real Workshop item on this PC (read-only) ----------------------------------------------------
    private static void RunRealItemCheck(WorkshopImportService import, Action<bool, string> check)
    {
        if (!Directory.Exists(RealItemFolder))
        {
            check(true, $"real item test SKIPPED: {RealItemFolder} not found");
            return;
        }

        var sources = Directory.EnumerateFiles(RealItemFolder, "*", SearchOption.AllDirectories).ToList();
        var result = import.ImportFolder(RealItemFolder, new WorkshopImportRequest { PublishedFileId = RealItemId, Title = "Ranked Matchmaking AI" });
        check(result.Success && result.Package != null && result.Package.FileCount == sources.Count && sources.Count >= 300, $"real item: {sources.Count} files import with the default limits" + (result.Success ? string.Empty : " (" + result.Message + ")"));
        if (!result.Success || result.Package == null)
        {
            return;
        }

        var packageNames = ZipEntryNames(result.Package.PackagePath);
        var nonAscii = sources.Select(f => Path.GetRelativePath(RealItemFolder, f).Replace('\\', '/')).Where(n => n.Any(c => c > 127)).ToList();
        check(nonAscii.Count >= 1 && nonAscii.All(n => packageNames.Contains(n.Normalize(NormalizationForm.FormC))), $"real item: the UTF-8 named file survives with its name ({nonAscii.Count} non-ASCII name(s))");
        check(packageNames.Contains(".gitignore") && packageNames.Contains("LICENSE") && packageNames.Contains("README.md"), "real item: .gitignore, LICENSE and README.md are in the package");
        var flags = ZipEntryFlags(result.Package.PackagePath);
        check(nonAscii.All(n => flags.TryGetValue(n.Normalize(NormalizationForm.FormC), out var f) && f), "real item: the UTF-8 flag is set on the non-ASCII entry");

        // Byte-identical content, checked against the source files and against the zip itself.
        var mismatches = 0;
        using (var zip = ZipFile.OpenRead(result.Package.PackagePath))
        {
            foreach (var file in sources)
            {
                var relative = Path.GetRelativePath(RealItemFolder, file).Replace('\\', '/').Normalize(NormalizationForm.FormC);
                var entry = zip.GetEntry(relative);
                if (entry == null)
                {
                    mismatches++;
                    continue;
                }

                using var stream = entry.Open();
                var packed = SHA256.HashData(stream);
                var original = SHA256.HashData(File.ReadAllBytes(file));
                if (!packed.SequenceEqual(original))
                {
                    mismatches++;
                }
            }
        }

        check(mismatches == 0, $"real item: every file is byte-identical in the package ({sources.Count} files compared)");
        var biggest = sources.OrderByDescending(f => new FileInfo(f).Length).First();
        check(true, $"real item: largest file {Path.GetFileName(biggest)} {new FileInfo(biggest).Length} bytes, package {result.Package.PackageSize} bytes, {result.Package.Warnings.Count} warning(s), license starts '{FirstLine(result.Package.LicenseText)}'");

        // The package itself is a valid zip source: it must pass the zip ratio rules and rebuild to the same bytes.
        var again = import.ImportZip(result.Package.PackagePath, new WorkshopImportRequest { PublishedFileId = RealItemId + 1, Title = "copy" });
        check(again.Success && again.Package!.PackageSha256 == result.Package.PackageSha256, "real item: its package re-imports as a zip (ratio rules pass) and rebuilds to identical bytes" + (again.Success ? string.Empty : " (" + again.Message + ")"));
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 60 ? line[..60] : line;
    }
}
