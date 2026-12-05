using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using SKYNET_server.Models;
using SKYNET_server.Services;

namespace SKYNET_server.Persistence;

/// <summary>
/// Self-check that a representative <see cref="ApiState"/> survives a
/// Save -> Load round-trip through steam.db and dota.db unchanged. Guards against the main
/// risk of the hand-written mapping in <see cref="StatePersistence"/>: a field
/// or aggregate silently dropped when a model class gains/loses a property.
/// Run with `--verify-persistence`.
/// </summary>
public static class PersistenceRoundTripCheck
{
    public static bool Run(Action<string> log)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"skynet-roundtrip-{Guid.NewGuid():N}");
        var steamPath = Path.Combine(dir, "steam.db");
        var dotaPath = Path.Combine(dir, "dota.db");
        try
        {
            Directory.CreateDirectory(dir);
            var steamOptions = new DbContextOptionsBuilder<SteamDbContext>()
                .UseSqlite($"Data Source={steamPath}").Options;
            var dotaOptions = new DbContextOptionsBuilder<DotaDbContext>()
                .UseSqlite($"Data Source={dotaPath}").Options;

            var original = BuildSampleState();
            using (var steam = new SteamDbContext(steamOptions))
            using (var dota = new DotaDbContext(dotaOptions))
            {
                steam.Database.EnsureCreated();
                dota.Database.EnsureCreated();
                DatabaseSchemaMaintenance.EnsureCurrent(steam, dota);
                // Tables that are not part of the state snapshot (coordinator switch, admin audit) must survive a state save untouched.
                steam.Database.ExecuteSqlRaw("INSERT INTO GameCoordinatorSettings (AppId, Enabled, UpdatedAtUtc, UpdatedBy) VALUES (570, 0, '2026-01-01T00:00:00.0000000Z', 'alice');");
                steam.Database.ExecuteSqlRaw("INSERT INTO AdminAudit (AtUtc, ActorSteamId, ActorName, Action, Target, Detail) VALUES ('2026-01-01T00:00:00.0000000Z', 76561197960287930, 'alice', 'gc.disable', 'app 570', 'x');");
                StatePersistence.Save(steam, dota, original, includeCatalog: true);
                WriteLegacyJsonShapes(dota);
            }

            ApiState loaded;
            using (var steam = new SteamDbContext(steamOptions))
            using (var dota = new DotaDbContext(dotaOptions))
            {
                loaded = StatePersistence.Load(steam, dota);
                StatePersistence.Save(steam, dota, loaded, includeCatalog: false);
                var settings = steam.GameCoordinatorSettings.AsNoTracking().ToList();
                var audit = steam.AdminAudit.AsNoTracking().ToList();
                var kept = settings.Count == 1 && settings[0].AppId == 570 && !settings[0].Enabled && settings[0].UpdatedBy == "alice"
                    && audit.Count == 1 && audit[0].ActorSteamId == 76561197960287930UL && audit[0].Action == "gc.disable";
                log(kept ? "Persistence round-trip: GameCoordinatorSettings and AdminAudit rows survive state saves: PASS." : "Persistence round-trip: GameCoordinatorSettings/AdminAudit rows were lost or changed: FAIL.");
                if (!kept)
                {
                    return false;
                }
            }

            return Compare(original, loaded, log) && VerifySchemaMaintenance(log) && VerifyUpgradeToV8(log);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static ApiRemoteStorageFile SampleFile(ulong owner, uint app, string name, byte[] content) => new()
    {
        OwnerSteamId = owner,
        AppId = app,
        FileName = name,
        ContentBase64 = Convert.ToBase64String(content),
        Size = content.Length,
        Timestamp = 1234,
        Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant(),
        SyncPlatforms = 0xFFFFFFFFU,
        Version = 1,
        Persisted = true
    };

    private static ApiState BuildSampleState()
    {
        const ulong a = 76561197960287930UL;
        const ulong b = 76561197960287931UL;
        const ulong lobbyId = 90000000000000123UL;
        const uint sampleAppId = 570;

        var state = new ApiState { ActiveWebSteamId = a };

        state.Users[a] = new ApiUser { SteamId = a, AccountId = 22222, PersonaName = "Alice", AppId = sampleAppId, PlayerLevel = 42 };
        state.Users[b] = new ApiUser { SteamId = b, AccountId = 22223, PersonaName = "Bob", AppId = sampleAppId, PlayerLevel = 7 };

        state.FriendLinks[a] = new HashSet<ulong> { b };
        state.FriendLinks[b] = new HashSet<ulong> { a };
        state.FriendRequests.Add(new ApiFriendRequest { Id = "req1", FromSteamId = a, ToSteamId = b, Status = "pending", CreatedAt = DateTime.UtcNow });

        state.Avatars[a] = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 250 });

        state.Stats[a] = new ApiStatsEnvelope
        {
            SteamId = a,
            Stats = { new ApiStat { Name = "kills", Data = 100 }, new ApiStat { Name = "deaths", Data = 5 } },
            Achievements = { new ApiAchievement { Name = "first_blood", Earned = true, Progress = 1, MaxProgress = 1, Date = DateTime.UtcNow } },
        };

        state.WebAccounts["alice"] = new ApiWebAccount { Username = "alice", PasswordHash = "hash", SteamId = a, IsAdmin = true, CreatedAt = DateTime.UtcNow, LastLoginAt = DateTime.UtcNow };
        state.WebSessions["token-1"] = new ApiSession { AccessToken = "token-1", RefreshToken = "r1", SteamId = a, ProcessRole = "web", WebSession = true, Persistent = true, ExpiresAtUtc = DateTime.UtcNow.AddDays(30) };

        state.GameServers[a] = new ApiGameServer { SteamId = a, AppId = sampleAppId, ServerName = "srv", KeyValues = { ["k"] = "v", ["region"] = "sky" } };

        state.Lobbies[lobbyId] = new ApiLobby
        {
            SteamId = lobbyId,
            AppId = sampleAppId,
            OwnerSteamId = a,
            MaxMembers = 10,
            LobbyData = { ["name"] = "Room", ["mode"] = "ap" },
            Members = { new ApiLobbyMember { SteamId = a, Data = { new ApiLobbyMetaData { Key = "slot", Value = "1" } } } },
            GameServer = new ApiLobbyGameServer { SteamId = a, IP = 0x0A0B0C0D, Port = 27015 },
        };

        var fileContent = new byte[] { 9, 8, 7 };
        var fileSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fileContent)).ToLowerInvariant();
        var normalizedName = "a/save.dat";
        var fileKey = SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, normalizedName);
        state.Files[fileKey] = new ApiRemoteStorageFile
        {
            OwnerSteamId = a,
            AppId = sampleAppId,
            FileName = "a/save.dat",
            ContentBase64 = Convert.ToBase64String(fileContent),
            Size = fileContent.Length,
            Timestamp = 1234,
            Sha256 = fileSha,
            SyncPlatforms = 0xFFFFFFFFU,
            Version = 1,
            Persisted = true,
            DeletedAt = null
        };

        state.FileShares[80000000000000001UL] = new ApiRemoteStorageShareRecord
        {
            Handle = 80000000000000001UL,
            OwnerSteamId = a,
            AppId = sampleAppId,
            NormalizedName = normalizedName
        };

        // Two shared snapshots of the same original name plus a live cloud file of that name: three distinct entries.
        var logoLive = new byte[] { 1, 1, 1 };
        state.Files[SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, "teams/logo.png")] = SampleFile(a, sampleAppId, "teams/logo.png", logoLive);
        foreach (var (handle, bytes) in new[] { (70000000000000001UL, new byte[] { 2, 2 }), (70000000000000002UL, new byte[] { 3, 3, 3, 3 }) })
        {
            var snap = ".ugc/" + handle;
            state.Files[SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, snap)] = SampleFile(a, sampleAppId, "teams/logo.png", bytes);
            state.FileShares[handle] = new ApiRemoteStorageShareRecord { Handle = handle, OwnerSteamId = a, AppId = sampleAppId, NormalizedName = snap };
        }

        state.DotaItems[101] = new ApiDotaItem { DefIndex = 101, Name = "Blade", Slot = "weapon", HeroNames = { "npc_dota_hero_axe" }, HeroIds = { 2 }, StyleCount = 3, UnlockableStylesMask = 6 };
        state.DotaItemStyles[a] = new List<ApiDotaItemStyle> { new() { SteamId = a, DefIndex = 101, Style = 2, UnlockMask = 4 } };
        state.DotaItems[102] = new ApiDotaItem { DefIndex = 102, Name = "Terrain", Slot = "terrain", Prefab = "terrain" };
        state.DotaItems[103] = new ApiDotaItem { DefIndex = 103, Name = "Map", Slot = "map", Prefab = "map" };

        state.DotaEquipment[a] = new List<ApiDotaEquipment>
        {
            new() { SteamId = a, HeroId = 2, SlotId = 1, DefIndex = 101, ItemId = 555, Slot = "weapon", HeroName = "axe", UpdatedAt = DateTime.UtcNow },
            new() { SteamId = a, HeroId = 1000, SlotId = 14, DefIndex = 102, ItemId = 556, Slot = "terrain", HeroName = "hero_1000", UpdatedAt = DateTime.UtcNow },
            new() { SteamId = a, HeroId = 1000, SlotId = 15, DefIndex = 103, ItemId = 557, Slot = "map", HeroName = "hero_1000", UpdatedAt = DateTime.UtcNow },
        };

        state.DotaMatches[lobbyId] = new ApiDotaMatch
        {
            LobbyId = lobbyId,
            MatchId = 7777,
            ServerSteamId = a,
            Connect = "10.0.0.1:27015",
            Players =
            {
                new ApiDotaMatchPlayer
                {
                    SteamId = a, AccountId = 22222, PersonaName = "Alice", Team = 2, HeroId = 2,
                    Equipment = { new ApiDotaEquipment { SteamId = a, HeroId = 2, SlotId = 1, DefIndex = 101, ItemId = 555 } },
                },
            },
        };

        state.DotaHeroIds["npc_dota_hero_axe"] = 2;
        state.DotaHeroSlots["axe"] = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase) { ["weapon"] = 1 };
        state.DotaCosmetics = new ApiDotaCosmeticSettings { DotaPath = "C:/dota", ClientVersion = 6860, LastImportStatus = "OK", HasImportDetails = true, LastImportSource = "C:/dota/pak01_dir.vpk", LastImportSkipped = 7, LastImportError = "boom", EquipmentVersion = 3 };

        return state;
    }

    private static void WriteLegacyJsonShapes(DotaDbContext dota)
    {
        const ulong a = 76561197960287930UL;
        const ulong lobbyId = 90000000000000123UL;
        var updatedAt = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var membersJson = """
            [{"SteamId":"76561197960287930","Data":{"slot":"1"}}]
            """;
        var gameServerJson = """
            {"SteamId":"76561197960287930","IP":"168496141","Port":"27015"}
            """;
        var equipmentJson = $$"""
            [{"SteamId":"{{a}}","HeroId":"2","HeroName":"axe","Slot":"weapon","SlotId":"1","DefIndex":"101","ItemId":"555","Style":null,"UpdatedAt":"{{updatedAt}}","IgnoredByCurrentModel":"legacy"}]
            """;

        dota.Database.ExecuteSqlRaw("UPDATE Lobbies SET Members = {0}, GameServer = {1} WHERE SteamId = {2};", membersJson, gameServerJson, unchecked((long)lobbyId));
        dota.Database.ExecuteSqlRaw("UPDATE DotaMatchPlayers SET Equipment = {0} WHERE LobbyId = {1} AND SteamId = {2};", equipmentJson, unchecked((long)lobbyId), unchecked((long)a));
    }

    private static bool Compare(ApiState original, ApiState loaded, Action<string> log)
    {
        const ulong a = 76561197960287930UL;
        const uint sampleAppId = 570;
        var failures = new List<string>();

        void Check(string name, bool ok)
        {
            if (!ok)
            {
                failures.Add(name);
            }
        }

        Check("ActiveWebSteamId", loaded.ActiveWebSteamId == original.ActiveWebSteamId);
        Check("Users.count", loaded.Users.Count == original.Users.Count);
        Check("User.PersonaName", loaded.Users.TryGetValue(76561197960287930UL, out var u) && u.PersonaName == "Alice" && u.PlayerLevel == 42);
        Check("FriendLinks", loaded.FriendLinks.Sum(p => p.Value.Count) == original.FriendLinks.Sum(p => p.Value.Count));
        Check("FriendRequests", loaded.FriendRequests.Count == 1 && loaded.FriendRequests[0].Id == "req1");
        Check("Avatar.base64", loaded.Avatars.TryGetValue(76561197960287930UL, out var av) && av == original.Avatars[76561197960287930UL]);
        Check("Stats", loaded.Stats.TryGetValue(76561197960287930UL, out var st) && st.Stats.Count == 2 && st.Achievements.Count == 1);
        Check("WebAccounts", loaded.WebAccounts.Count == 1 && loaded.WebAccounts["alice"].IsAdmin);
        Check("WebSessions", loaded.WebSessions.Count == 1 && loaded.WebSessions["token-1"].SteamId == 76561197960287930UL);
        Check("GameServer.KeyValues", loaded.GameServers.TryGetValue(76561197960287930UL, out var gs) && gs.KeyValues.TryGetValue("region", out var rv) && rv == "sky");

        var lobby = loaded.Lobbies.Values.FirstOrDefault();
        Check("Lobby.Data", lobby is not null && lobby.LobbyData.TryGetValue("mode", out var lm) && lm == "ap");
        Check("Lobby.Member.Data", lobby is not null && lobby.Members.Count == 1 && lobby.Members[0].Data.Count == 1 && lobby.Members[0].Data[0].Value == "1");
        Check("Lobby.GameServer", lobby?.GameServer is not null && lobby.GameServer.Port == 27015);

        var expectedKey = SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, "a/save.dat");
        Check("RemoteFiles", loaded.Files.Count == 4 && loaded.Files[expectedKey].ContentBase64 == original.Files[expectedKey].ContentBase64);
        Check("FileShares", loaded.FileShares.Count == 3 && loaded.FileShares[80000000000000001UL].NormalizedName == "a/save.dat");
        // Shared snapshots keep their own identity (key) although they carry the same original name as a live file.
        var liveLogo = loaded.Files.GetValueOrDefault(SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, "teams/logo.png"));
        var snap1 = loaded.Files.GetValueOrDefault(SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, ".ugc/70000000000000001"));
        var snap2 = loaded.Files.GetValueOrDefault(SteamApiStateService.MakeRemoteStorageKey(a, sampleAppId, ".ugc/70000000000000002"));
        Check("SharedSnapshots", liveLogo?.Size == 3 && snap1?.Size == 2 && snap2?.Size == 4 && snap1?.FileName == "teams/logo.png" && snap2?.ContentBase64 == Convert.ToBase64String(new byte[] { 3, 3, 3, 3 }));
        Check("SharedSnapshots.reserved", SteamApiStateService.IsReservedRemotePath(".ugc/1") && SteamApiStateService.IsReservedRemotePath(".ugc") && !SteamApiStateService.IsReservedRemotePath("teams/.ugc/1") && !SteamApiStateService.IsReservedRemotePath("ugc/1"));
        Check("DotaItems", loaded.DotaItems.Count == 3 && loaded.DotaItems[101].HeroNames.Count == 1 && loaded.DotaItems[101].HeroIds.Contains(2u));
        Check("DotaItems.Styles", loaded.DotaItems[101].StyleCount == 3 && loaded.DotaItems[101].UnlockableStylesMask == 6);
        Check("DotaItemStyles", loaded.DotaItemStyles.TryGetValue(76561197960287930UL, out var itemStyles) &&
                                itemStyles.Count == 1 && itemStyles[0].DefIndex == 101 && itemStyles[0].Style == 2 && itemStyles[0].UnlockMask == 4);
        Check("DotaEquipment", loaded.DotaEquipment.TryGetValue(76561197960287930UL, out var eq) &&
                               eq.Count == 3 &&
                               eq.Any(item => item.ItemId == 555 && item.HeroId == 2) &&
                               eq.Any(item => item.DefIndex == 102 && item.HeroId == 1000 && item.SlotId == 14) &&
                               eq.Any(item => item.DefIndex == 103 && item.HeroId == 1000 && item.SlotId == 15));

        var match = loaded.DotaMatches.Values.FirstOrDefault();
        Check("DotaMatch", match is not null && match.MatchId == 7777 && match.Players.Count == 1);
        Check("DotaMatch.Player.Equipment", match is not null && match.Players[0].Equipment.Count == 1 && match.Players[0].Equipment[0].DefIndex == 101);
        Check("DotaHeroIds", loaded.DotaHeroIds.TryGetValue("npc_dota_hero_axe", out var hid) && hid == 2);
        Check("DotaHeroSlots", loaded.DotaHeroSlots.TryGetValue("axe", out var slots) && slots.TryGetValue("weapon", out var sid) && sid == 1);
        Check("Cosmetics", loaded.DotaCosmetics.EquipmentVersion == 3 && loaded.DotaCosmetics.DotaPath == "C:/dota" && loaded.DotaCosmetics.ClientVersion == 6860
            && loaded.DotaCosmetics.HasImportDetails && loaded.DotaCosmetics.LastImportSource == "C:/dota/pak01_dir.vpk"
            && loaded.DotaCosmetics.LastImportSkipped == 7 && loaded.DotaCosmetics.LastImportError == "boom");

        if (failures.Count == 0)
        {
            log($"Persistence round-trip: PASS ({26} checks).");
            return true;
        }

        log($"Persistence round-trip: FAIL. Mismatched: {string.Join(", ", failures)}");
        return false;
    }

    private static bool VerifySchemaMaintenance(Action<string> log)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"skynet-schema-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var steamOptions = new DbContextOptionsBuilder<SteamDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir, "steam.db")}").Options;
            var dotaOptions = new DbContextOptionsBuilder<DotaDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir, "dota.db")}").Options;

            using var steam = new SteamDbContext(steamOptions);
            using var dota = new DotaDbContext(dotaOptions);
            steam.Database.EnsureCreated();
            dota.Database.EnsureCreated();
            RecreateOldDotaEquipmentSchema(dota);
            DatabaseSchemaMaintenance.EnsureCurrent(steam, dota);
            // The migration must be idempotent: run it again from version 0.
            dota.Database.ExecuteSqlRaw("DELETE FROM SchemaVersions;");
            DatabaseSchemaMaintenance.EnsureDotaCurrent(dota);

            var ok = GetPrimaryKeyColumns(dota, "DotaEquipment")
                .SequenceEqual(new[] { "SteamId", "HeroId", "SlotId", "DefIndex" }, StringComparer.OrdinalIgnoreCase);
            // Item styles: the pre-style schema gains the table and catalog columns, and the style of
            // the existing equipment row is seeded exactly once.
            var seeded = dota.DotaItemStyles.AsNoTracking().ToList();
            ok &= seeded.Count == 1 && seeded[0].DefIndex == 102 && seeded[0].Style == 2 && seeded[0].UnlockMask == 0;
            ok &= dota.DotaItems.AsNoTracking().Count() == 0;
            var oldCosmetics = dota.CosmeticSettings.AsNoTracking().Single();
            ok &= oldCosmetics.ClientVersion == 6000 && oldCosmetics.LastImportStatus == "OK: old sentence"
                && !oldCosmetics.HasImportDetails && oldCosmetics.LastImportSource == "" && oldCosmetics.LastImportSkipped == 0 && oldCosmetics.LastImportError == "";
            log(ok ? "Schema maintenance: PASS." : "Schema maintenance: FAIL.");
            return ok;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    // A v7 steam.db (before the coordinator switch and the audit trail), and a v6 one in a single jump, gain both tables when
    // opened, keep their rows, are marked v8, and running the maintenance again changes nothing.
    private static bool VerifyUpgradeToV8(Action<string> log)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"skynet-v8-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var options = new DbContextOptionsBuilder<SteamDbContext>()
                .UseSqlite($"Data Source={Path.Combine(dir, "steam.db")};Pooling=False").Options;
            using var steam = new SteamDbContext(options);
            steam.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(steam);
            steam.Database.ExecuteSqlRaw("INSERT INTO Users (SteamId, AccountId, PersonaName, AppId, PlayerLevel) VALUES (76561197960287930, 22222, 'Old', 570, 3);");

            var ok = true;
            foreach (var from in new[] { 8, 7, 6 })
            {
                steam.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS GameCoordinatorSettings;");
                steam.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS AdminAudit;");
                foreach (var v9 in new[] { "MetaSource", "MetaLocks", "MetaRev", "SteamSubscriptions", "SteamFavorited", "SteamViews", "SteamSnapshotAt", "SteamCreatorId", "SteamFileSize" })
                {
                    steam.Database.ExecuteSqlRaw($"ALTER TABLE WorkshopItems DROP COLUMN {v9};");
                }

                if (from == 6)
                {
                    steam.Database.ExecuteSqlRaw("ALTER TABLE WorkshopItems DROP COLUMN SourceId;");
                }

                steam.Database.ExecuteSqlRaw($"UPDATE SchemaVersions SET Version = {from} WHERE Component = 'steam-core';");
                DatabaseSchemaMaintenance.EnsureSteamCurrent(steam);
                ok &= ScalarLong(steam, "SELECT Version FROM SchemaVersions WHERE Component = 'steam-core'") == 9
                    && ScalarLong(steam, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('GameCoordinatorSettings', 'AdminAudit')") == 2
                    && ScalarLong(steam, "SELECT COUNT(*) FROM pragma_table_info('WorkshopItems') WHERE name = 'SourceId'") == 1
                    && ScalarLong(steam, "SELECT COUNT(*) FROM pragma_table_info('WorkshopItems') WHERE name IN ('MetaSource','MetaLocks','MetaRev','SteamSubscriptions','SteamFavorited','SteamViews','SteamSnapshotAt','SteamCreatorId','SteamFileSize')") == 9
                    && ScalarLong(steam, "SELECT COUNT(*) FROM Users WHERE PersonaName = 'Old'") == 1;
                steam.Database.ExecuteSqlRaw("INSERT INTO GameCoordinatorSettings (AppId, Enabled, UpdatedAtUtc, UpdatedBy) VALUES (570, 0, 'x', 'y');");
                steam.Database.ExecuteSqlRaw($"UPDATE SchemaVersions SET Version = {from} WHERE Component = 'steam-core';");
                DatabaseSchemaMaintenance.EnsureSteamCurrent(steam);
                DatabaseSchemaMaintenance.EnsureSteamCurrent(steam);
                ok &= ScalarLong(steam, "SELECT Version FROM SchemaVersions WHERE Component = 'steam-core'") == 9
                    && ScalarLong(steam, "SELECT COUNT(*) FROM GameCoordinatorSettings") == 1
                    && ScalarLong(steam, "SELECT COUNT(*) FROM Users") == 1;
            }

            log(ok ? "Schema v8 -> v9, v7 -> v9 and v6 -> v9: PASS (tables and metadata columns created, version 9, rows intact, rerun is a no-op)." : "Schema v8/v7/v6 -> v9: FAIL.");
            return ok;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static long ScalarLong(DbContext context, string sql)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    private static void RecreateOldDotaEquipmentSchema(DotaDbContext dota)
    {
        // Pre-style schema: no DotaItemStyles table and no style columns on DotaItems.
        dota.Database.ExecuteSqlRaw("DROP TABLE DotaItemStyles;");
        dota.Database.ExecuteSqlRaw("ALTER TABLE DotaItems DROP COLUMN StyleCount;");
        dota.Database.ExecuteSqlRaw("ALTER TABLE DotaItems DROP COLUMN UnlockableStylesMask;");
        // Pre-details cosmetics settings: a row saved before the structured import facts existed.
        foreach (var column in new[] { "HasImportDetails", "LastImportSource", "LastImportSkipped", "LastImportError" })
        {
            dota.Database.ExecuteSqlRaw($"ALTER TABLE CosmeticSettings DROP COLUMN {column};");
        }
        dota.Database.ExecuteSqlRaw("INSERT INTO CosmeticSettings (Id, DotaPath, ClientVersion, LastImportAt, LastImportStatus, EquipmentVersion) VALUES (1, 'C:/old', 6000, '2026-01-01 00:00:00', 'OK: old sentence', 2);");
        dota.Database.ExecuteSqlRaw("DROP TABLE DotaEquipment;");
        dota.Database.ExecuteSqlRaw("""
            CREATE TABLE DotaEquipment (
                SteamId INTEGER NOT NULL,
                HeroId INTEGER NOT NULL,
                SlotId INTEGER NOT NULL,
                HeroName TEXT NOT NULL,
                Slot TEXT NOT NULL,
                DefIndex INTEGER NOT NULL,
                ItemId INTEGER NOT NULL,
                Style INTEGER NOT NULL,
                UpdatedAt TEXT NOT NULL,
                CONSTRAINT PK_DotaEquipment PRIMARY KEY (SteamId, HeroId, SlotId)
            );
            """);
        dota.Database.ExecuteSqlRaw("""
            INSERT INTO DotaEquipment (SteamId, HeroId, SlotId, HeroName, Slot, DefIndex, ItemId, Style, UpdatedAt)
            VALUES (76561197960287930, 0, 0, 'global', 'terrain', 102, 556, 2, '2026-01-01T00:00:00Z');
            """);
    }

    private static List<string> GetPrimaryKeyColumns(DbContext context, string tableName)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{tableName.Replace("\"", "\"\"")}\");";
            using var reader = command.ExecuteReader();
            var columns = new List<(int Order, string Name)>();
            while (reader.Read())
            {
                var pkOrder = reader.GetInt32(reader.GetOrdinal("pk"));
                if (pkOrder > 0)
                {
                    columns.Add((pkOrder, reader.GetString(reader.GetOrdinal("name"))));
                }
            }

            return columns.OrderBy(column => column.Order).Select(column => column.Name).ToList();
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }
}
