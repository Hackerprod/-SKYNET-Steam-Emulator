using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace SKYNET_server.Persistence;

internal static class DatabaseSchemaMaintenance
{
    private const string SteamComponent = "steam-core";
    private const string DotaComponent = "dota-core";
    private const int SteamVersion = 9;
    private const int DotaVersion = 4;
    private const string BackendsComponent = "backends-core";
    private const int BackendsVersion = 1;

    public static void EnsureCurrent(SteamDbContext steam, DotaDbContext dota)
    {
        EnsureSteamCurrent(steam);
        EnsureDotaCurrent(dota);
    }

    public static void EnsureSteamCurrent(SteamDbContext context)
    {
        EnsureSchemaVersionTable(context);
        var current = GetVersion(context, SteamComponent);
        if (current < SteamVersion)
        {
            if (current < 5)
            {
                EnsureSteamLeaderboards(context);
                EnsureSteamWorkshop(context);
                EnsureSteamInventory(context);
                EnsureSteamAppState(context);
            }

            // v6: hosted workshop items; v7: WorkshopItems.SourceId (alias hosting). Always idempotent (columns are only added when missing).
            EnsureSteamWorkshopHosted(context);

            // v8: per-game-coordinator switch and the admin audit trail. Always idempotent (CREATE TABLE IF NOT EXISTS),
            // outside the version-5 branch so a v6 or v7 database receives them too.
            EnsureSteamGameCoordinatorSettings(context);
            EnsureSteamAdminAudit(context);

            // v9: metadata of hosted items (columns, then the one-time protection of text the admin already edited). Idempotent.
            EnsureSteamWorkshopMetadata(context);
            SetVersion(context, SteamComponent, SteamVersion);
        }
    }

    public static void EnsureDotaCurrent(DotaDbContext context)
    {
        EnsureSchemaVersionTable(context);
        if (GetVersion(context, DotaComponent) < DotaVersion)
        {
            EnsureDotaEquipmentKey(context);
            EnsureDotaCosmeticClientVersion(context);
            EnsureDotaCosmeticImportDetails(context);
            EnsureDotaItemStyles(context);
            SetVersion(context, DotaComponent, DotaVersion);
        }
    }

    public static void EnsureBackendsCurrent(BackendsDbContext context)
    {
        EnsureSchemaVersionTable(context);
        if (GetVersion(context, BackendsComponent) < BackendsVersion)
        {
            SetVersion(context, BackendsComponent, BackendsVersion);
        }
    }

    private static void EnsureSchemaVersionTable(DbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS SchemaVersions (
                Component TEXT NOT NULL PRIMARY KEY,
                Version INTEGER NOT NULL,
                AppliedAtUtc TEXT NOT NULL
            );
            """);
    }

    private static int GetVersion(DbContext context, string component)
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
            command.CommandText = "SELECT Version FROM SchemaVersions WHERE Component = $component LIMIT 1;";
            command.Parameters.AddWithValue("$component", component);
            return Convert.ToInt32(command.ExecuteScalar() ?? 0);
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    private static void SetVersion(DbContext context, string component, int version)
    {
        var now = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        context.Database.ExecuteSqlRaw(
            """
            INSERT INTO SchemaVersions (Component, Version, AppliedAtUtc)
            VALUES ({0}, {1}, {2})
            ON CONFLICT(Component) DO UPDATE SET
                Version = excluded.Version,
                AppliedAtUtc = excluded.AppliedAtUtc;
            """,
            component,
            version,
            now);
    }

    private static void EnsureDotaEquipmentKey(DotaDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            if (!TableExists(connection, "DotaEquipment"))
            {
                return;
            }

            var primaryKey = GetPrimaryKeyColumns(connection, "DotaEquipment");
            if (primaryKey.SequenceEqual(new[] { "SteamId", "HeroId", "SlotId", "DefIndex" }, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            // Global loadout items share HeroId/SlotId pairs, so DefIndex is part
            // of the durable identity. Older schemas collapsed those rows.
            Execute(connection, null, "PRAGMA foreign_keys=OFF;");
            using var transaction = connection.BeginTransaction();
            try
            {
                Execute(connection, transaction, """
                    CREATE TABLE DotaEquipment_new (
                        SteamId INTEGER NOT NULL,
                        HeroId INTEGER NOT NULL,
                        SlotId INTEGER NOT NULL,
                        HeroName TEXT NOT NULL,
                        Slot TEXT NOT NULL,
                        DefIndex INTEGER NOT NULL,
                        ItemId INTEGER NOT NULL,
                        Style INTEGER NOT NULL,
                        UpdatedAt TEXT NOT NULL,
                        CONSTRAINT PK_DotaEquipment PRIMARY KEY (SteamId, HeroId, SlotId, DefIndex)
                    );
                    """);
                Execute(connection, transaction, """
                    INSERT OR REPLACE INTO DotaEquipment_new
                        (SteamId, HeroId, SlotId, HeroName, Slot, DefIndex, ItemId, Style, UpdatedAt)
                    SELECT SteamId, HeroId, SlotId, HeroName, Slot, DefIndex, ItemId, Style, UpdatedAt
                    FROM DotaEquipment
                    ORDER BY UpdatedAt;
                    """);
                Execute(connection, transaction, "DROP TABLE DotaEquipment;");
                Execute(connection, transaction, "ALTER TABLE DotaEquipment_new RENAME TO DotaEquipment;");
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
            finally
            {
                Execute(connection, null, "PRAGMA foreign_keys=ON;");
            }
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    private static void EnsureSteamLeaderboards(SteamDbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS Leaderboards (
                Id INTEGER NOT NULL CONSTRAINT PK_Leaderboards PRIMARY KEY AUTOINCREMENT,
                AppId INTEGER NOT NULL,
                Name TEXT NOT NULL,
                SortMethod INTEGER NOT NULL,
                DisplayType INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL
            );
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_Leaderboards_AppId_Name
            ON Leaderboards (AppId, Name);
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS LeaderboardScores (
                LeaderboardId INTEGER NOT NULL,
                SteamId INTEGER NOT NULL,
                Score INTEGER NOT NULL,
                DetailsJson TEXT NOT NULL,
                UgcHandle INTEGER NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                CONSTRAINT PK_LeaderboardScores PRIMARY KEY (LeaderboardId, SteamId),
                CONSTRAINT FK_LeaderboardScores_Leaderboards_LeaderboardId
                    FOREIGN KEY (LeaderboardId) REFERENCES Leaderboards (Id) ON DELETE CASCADE
            );
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS IX_LeaderboardScores_SteamId
            ON LeaderboardScores (SteamId);
            """);
    }

    private static void EnsureSteamWorkshop(SteamDbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS WorkshopItems (
                PublishedFileId INTEGER NOT NULL CONSTRAINT PK_WorkshopItems PRIMARY KEY,
                CreatorAppId INTEGER NOT NULL,
                ConsumerAppId INTEGER NOT NULL,
                OwnerSteamId INTEGER NOT NULL,
                FileType INTEGER NOT NULL,
                Title TEXT NOT NULL,
                Description TEXT NOT NULL,
                Tags TEXT NOT NULL,
                FileName TEXT NOT NULL,
                Metadata TEXT NOT NULL,
                PreviewUrl TEXT NOT NULL,
                Visibility INTEGER NOT NULL,
                Banned INTEGER NOT NULL,
                AcceptedForUse INTEGER NOT NULL,
                TimeCreated INTEGER NOT NULL,
                TimeUpdated INTEGER NOT NULL,
                FileSize INTEGER NOT NULL,
                TotalFilesSize INTEGER NOT NULL,
                VotesUp INTEGER NOT NULL,
                VotesDown INTEGER NOT NULL,
                Score REAL NOT NULL
            );
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS IX_WorkshopItems_ConsumerAppId
            ON WorkshopItems (ConsumerAppId);
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS WorkshopSubscriptions (
                SteamId INTEGER NOT NULL,
                AppId INTEGER NOT NULL,
                PublishedFileId INTEGER NOT NULL,
                SubscribedAtUtc TEXT NOT NULL,
                DisabledLocally INTEGER NOT NULL,
                CONSTRAINT PK_WorkshopSubscriptions
                    PRIMARY KEY (SteamId, AppId, PublishedFileId),
                CONSTRAINT FK_WorkshopSubscriptions_WorkshopItems_PublishedFileId
                    FOREIGN KEY (PublishedFileId) REFERENCES WorkshopItems (PublishedFileId)
                    ON DELETE CASCADE
            );
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS IX_WorkshopSubscriptions_PublishedFileId
            ON WorkshopSubscriptions (PublishedFileId);
            """);
    }

    private static void EnsureSteamWorkshopHosted(SteamDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone) connection.Open();
        try
        {
            if (!TableExists(connection, "WorkshopItems"))
            {
                return;
            }

            (string Name, string Definition)[] columns =
            {
                ("Hosted", "INTEGER NOT NULL DEFAULT 0"),
                ("Kind", "TEXT NOT NULL DEFAULT ''"),
                ("Revision", "INTEGER NOT NULL DEFAULT 0"),
                ("ContentSha256", "TEXT NOT NULL DEFAULT ''"),
                ("FileCount", "INTEGER NOT NULL DEFAULT 0"),
                ("PreviewFile", "TEXT NOT NULL DEFAULT ''"),
                ("License", "TEXT NOT NULL DEFAULT ''"),
                ("SourceNote", "TEXT NOT NULL DEFAULT ''"),
                ("Source", "TEXT NOT NULL DEFAULT ''"),
                ("SourceId", "INTEGER NOT NULL DEFAULT 0"),
            };
            foreach (var (name, definition) in columns)
            {
                if (!ColumnExists(connection, "WorkshopItems", name))
                {
                    Execute(connection, null, $"ALTER TABLE WorkshopItems ADD COLUMN {name} {definition};");
                }
            }
        }
        finally
        {
            if (closeWhenDone) connection.Close();
        }
    }

    private static void EnsureSteamWorkshopMetadata(SteamDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone) connection.Open();
        try
        {
            if (!TableExists(connection, "WorkshopItems"))
            {
                return;
            }

            (string Name, string Definition)[] columns =
            {
                ("MetaSource", "TEXT NOT NULL DEFAULT ''"),
                ("MetaLocks", "INTEGER NOT NULL DEFAULT 0"),
                ("MetaRev", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamSubscriptions", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamFavorited", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamViews", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamSnapshotAt", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamCreatorId", "INTEGER NOT NULL DEFAULT 0"),
                ("SteamFileSize", "INTEGER NOT NULL DEFAULT 0"),
            };
            foreach (var (name, definition) in columns)
            {
                if (!ColumnExists(connection, "WorkshopItems", name))
                {
                    Execute(connection, null, $"ALTER TABLE WorkshopItems ADD COLUMN {name} {definition};");
                }
            }

            // Text typed by the admin before the lock bits existed stays protected: a title that is not the "Workshop item <digits>"
            // placeholder locks bit 1, a non-empty description locks bit 2. Only rows with MetaSource='' are looked at, and the rows
            // touched get 'manual', so running this again changes nothing.
            Execute(connection, null, """
                UPDATE WorkshopItems
                SET MetaLocks = MetaLocks
                        | (CASE WHEN Title <> '' AND NOT (Title GLOB 'Workshop item [0-9]*' AND Title NOT GLOB 'Workshop item *[^0-9]*') THEN 1 ELSE 0 END)
                        | (CASE WHEN Description <> '' THEN 2 ELSE 0 END),
                    MetaSource = 'manual'
                WHERE Hosted = 1 AND MetaSource = ''
                  AND ((Title <> '' AND NOT (Title GLOB 'Workshop item [0-9]*' AND Title NOT GLOB 'Workshop item *[^0-9]*')) OR Description <> '');
                """);
        }
        finally
        {
            if (closeWhenDone) connection.Close();
        }
    }

    private static void EnsureSteamGameCoordinatorSettings(SteamDbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS GameCoordinatorSettings (
                AppId INTEGER NOT NULL CONSTRAINT PK_GameCoordinatorSettings PRIMARY KEY,
                Enabled INTEGER NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                UpdatedBy TEXT NOT NULL
            );
            """);
    }

    private static void EnsureSteamAdminAudit(SteamDbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS AdminAudit (
                Id INTEGER NOT NULL CONSTRAINT PK_AdminAudit PRIMARY KEY AUTOINCREMENT,
                AtUtc TEXT NOT NULL,
                ActorSteamId INTEGER NOT NULL,
                ActorName TEXT NOT NULL,
                Action TEXT NOT NULL,
                Target TEXT NOT NULL,
                Detail TEXT NOT NULL
            );
            """);
    }

    private static void EnsureSteamInventory(SteamDbContext context)
    {
        context.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS InventoryItems (
                ItemId INTEGER NOT NULL CONSTRAINT PK_InventoryItems PRIMARY KEY,
                DefId INTEGER NOT NULL,
                SteamId INTEGER NOT NULL,
                AppId INTEGER NOT NULL,
                Quantity INTEGER NOT NULL,
                Flags INTEGER NOT NULL,
                Properties TEXT NOT NULL
            );
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS IX_InventoryItems_SteamId_AppId
            ON InventoryItems (SteamId, AppId);
            """);
        context.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS IX_InventoryItems_SteamId_AppId_DefId
            ON InventoryItems (SteamId, AppId, DefId);
            """);
    }

    private static void EnsureSteamAppState(SteamDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone) connection.Open();
        try
        {
            if (TableExists(connection, "AppState") && !ColumnExists(connection, "AppState", "InventoryDropCooldownsJson"))
            {
                Execute(connection, null, "ALTER TABLE AppState ADD COLUMN InventoryDropCooldownsJson TEXT NOT NULL DEFAULT '{}';");
            }
        }
        finally
        {
            if (closeWhenDone) connection.Close();
        }
    }

    // Item styles: per user and item selected style / unlock mask (independent of the
    // equipment rows) plus the catalog columns for the declared styles. Idempotent:
    // the table and columns are only added when missing, and the one-time seed copies
    // the style of existing equipment rows without overwriting stored rows.
    private static void EnsureDotaItemStyles(DotaDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            Execute(connection, null, """
                CREATE TABLE IF NOT EXISTS DotaItemStyles (
                    SteamId INTEGER NOT NULL,
                    DefIndex INTEGER NOT NULL,
                    Style INTEGER NOT NULL,
                    UnlockMask INTEGER NOT NULL,
                    CONSTRAINT PK_DotaItemStyles PRIMARY KEY (SteamId, DefIndex)
                );
                """);

            if (TableExists(connection, "DotaItems"))
            {
                if (!ColumnExists(connection, "DotaItems", "StyleCount"))
                {
                    Execute(connection, null, "ALTER TABLE DotaItems ADD COLUMN StyleCount INTEGER NOT NULL DEFAULT 0;");
                }

                if (!ColumnExists(connection, "DotaItems", "UnlockableStylesMask"))
                {
                    Execute(connection, null, "ALTER TABLE DotaItems ADD COLUMN UnlockableStylesMask INTEGER NOT NULL DEFAULT 0;");
                }
            }

            if (TableExists(connection, "DotaEquipment"))
            {
                Execute(connection, null, """
                    INSERT OR IGNORE INTO DotaItemStyles (SteamId, DefIndex, Style, UnlockMask)
                    SELECT SteamId, DefIndex, MAX(Style), 0
                    FROM DotaEquipment
                    WHERE DefIndex <> 0 AND Style <> 0
                    GROUP BY SteamId, DefIndex;
                    """);
            }
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    private static void EnsureDotaCosmeticClientVersion(DotaDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            if (TableExists(connection, "CosmeticSettings") && !ColumnExists(connection, "CosmeticSettings", "ClientVersion"))
            {
                Execute(connection, null, "ALTER TABLE CosmeticSettings ADD COLUMN ClientVersion INTEGER NOT NULL DEFAULT 0;");
            }
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    // v4: structured facts of the last catalog import. Columns are added only when missing; old rows get the defaults.
    private static void EnsureDotaCosmeticImportDetails(DotaDbContext context)
    {
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var closeWhenDone = connection.State == System.Data.ConnectionState.Closed;
        if (closeWhenDone)
        {
            connection.Open();
        }

        try
        {
            if (!TableExists(connection, "CosmeticSettings"))
            {
                return;
            }

            foreach (var (name, definition) in new[]
            {
                ("HasImportDetails", "INTEGER NOT NULL DEFAULT 0"),
                ("LastImportSource", "TEXT NOT NULL DEFAULT ''"),
                ("LastImportSkipped", "INTEGER NOT NULL DEFAULT 0"),
                ("LastImportError", "TEXT NOT NULL DEFAULT ''"),
            })
            {
                if (!ColumnExists(connection, "CosmeticSettings", name))
                {
                    Execute(connection, null, $"ALTER TABLE CosmeticSettings ADD COLUMN {name} {definition};");
                }
            }
        }
        finally
        {
            if (closeWhenDone)
            {
                connection.Close();
            }
        }
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", tableName);
        return command.ExecuteScalar() != null;
    }

    private static List<string> GetPrimaryKeyColumns(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)});";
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

    private static bool ColumnExists(SqliteConnection connection, string tableName, string columnName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(reader.GetOrdinal("name")), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string QuoteIdentifier(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
