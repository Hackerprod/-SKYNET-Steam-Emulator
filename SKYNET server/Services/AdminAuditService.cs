using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;

namespace SKYNET_server.Services;

/// <summary>The administrator behind an action: the web account name and its SteamID.</summary>
public sealed record AdminActor(string Name, ulong SteamId)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(Name) && SteamId != 0;
}

public sealed record AdminAuditEntry(long Id, DateTime AtUtc, ulong ActorSteamId, string ActorName, string Action, string Target, string Detail);

/// <summary>
/// Minimal audit trail of admin actions in the Steam database (table AdminAudit, newest first, capped).
/// Callers that change state in the same database write the row inside their own transaction through
/// <see cref="Append"/>, so the change and its audit row succeed or fail together.
/// </summary>
public sealed class AdminAuditService
{
    public const int MaxRows = 5000;
    public const int MaxActorNameLength = 64;
    public const int MaxTargetLength = 100;
    public const int MaxDetailLength = 200;
    private const string Table = "AdminAudit";

    private readonly IDbContextFactory<SteamDbContext> _factory;

    public AdminAuditService(IDbContextFactory<SteamDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>Inserts one audit row and trims the table to <see cref="MaxRows"/> inside the caller's transaction.</summary>
    public static void Append(SqliteConnection connection, SqliteTransaction transaction, AdminActor actor, string action, string target, string detail)
    {
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"INSERT INTO {Table} (AtUtc, ActorSteamId, ActorName, Action, Target, Detail) VALUES ($at, $steam, $name, $action, $target, $detail);";
            insert.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$steam", unchecked((long)actor.SteamId));
            insert.Parameters.AddWithValue("$name", Truncate(actor.Name, MaxActorNameLength));
            insert.Parameters.AddWithValue("$action", Truncate(action, MaxTargetLength));
            insert.Parameters.AddWithValue("$target", Truncate(target, MaxTargetLength));
            insert.Parameters.AddWithValue("$detail", Truncate(detail, MaxDetailLength));
            insert.ExecuteNonQuery();
        }

        using var trim = connection.CreateCommand();
        trim.Transaction = transaction;
        trim.CommandText = $"DELETE FROM {Table} WHERE Id <= (SELECT MAX(Id) - {MaxRows} FROM {Table});";
        trim.ExecuteNonQuery();
    }

    /// <summary>Writes one audit row in its own transaction (for actions that change nothing else in the database).</summary>
    public void Record(AdminActor actor, string action, string target, string detail)
    {
        using var context = _factory.CreateDbContext();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var close = connection.State == System.Data.ConnectionState.Closed;
        if (close) connection.Open();
        try
        {
            using var transaction = connection.BeginTransaction();
            Append(connection, transaction, actor, action, target, detail);
            transaction.Commit();
        }
        finally
        {
            if (close) connection.Close();
        }
    }

    /// <summary>The newest rows, newest first. An unreadable table yields an empty list.</summary>
    public IReadOnlyList<AdminAuditEntry> Recent(int count)
    {
        var rows = new List<AdminAuditEntry>();
        try
        {
            using var context = _factory.CreateDbContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            var close = connection.State == System.Data.ConnectionState.Closed;
            if (close) connection.Open();
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT Id, AtUtc, ActorSteamId, ActorName, Action, Target, Detail FROM {Table} ORDER BY Id DESC LIMIT $limit;";
                command.Parameters.AddWithValue("$limit", Math.Clamp(count, 1, 500));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at);
                    rows.Add(new AdminAuditEntry(reader.GetInt64(0), at, unchecked((ulong)reader.GetInt64(2)), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
                }
            }
            finally
            {
                if (close) connection.Close();
            }
        }
        catch (Exception)
        {
            // The audit trail is a read-only view here; a locked or missing table must not break the page.
        }

        return rows;
    }

    private static string Truncate(string? value, int max)
    {
        value ??= string.Empty;
        return value.Length <= max ? value : value[..max];
    }
}
