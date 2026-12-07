using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;

namespace SKYNET_server.Services;

public sealed record GcChangeInfo(DateTime AtUtc, string By);

public sealed record GcSwitchResult(bool Success, bool Changed, string Message);

/// <summary>
/// The per-coordinator on/off switch. The state is a lock-free immutable set of DISABLED app ids (no row = enabled, also for
/// coordinators added later), loaded from the Steam database before the first request and rewritten by <see cref="Set"/>.
///
/// LOCK ORDER (global rule for everything around a coordinator toggle):
///   _setLock -> cacheEntry.Sync -> _cacheSync   (the only nested order; Unload/Reload run under _setLock)
///   _sync (SteamApiStateService) -> cacheEntry.Sync -> _cacheSync   (an exchange runs inside _sync)
/// _sync is NEVER taken while _setLock or _cacheSync is held; the queued-event purge runs after _setLock is released.
/// To force-enable every coordinator without the UI: DELETE FROM GameCoordinatorSettings.
/// </summary>
public sealed class GameCoordinatorSwitchService
{
    private readonly IDbContextFactory<SteamDbContext> _factory;
    private readonly ILogger<GameCoordinatorSwitchService> _logger;
    private readonly object _setLock = new();
    private volatile ImmutableHashSet<uint> _disabled = ImmutableHashSet<uint>.Empty;
    private volatile ImmutableDictionary<uint, GcChangeInfo> _changes = ImmutableDictionary<uint, GcChangeInfo>.Empty;
    private IGameCoordinatorDescriptorSource[] _sources = Array.Empty<IGameCoordinatorDescriptorSource>();

    public GameCoordinatorSwitchService(IDbContextFactory<SteamDbContext> factory, ILogger<GameCoordinatorSwitchService> logger)
    {
        _factory = factory;
        _logger = logger;
        LoadFromDatabase();
    }

    /// <summary>Lock-free; called on every exchange, poll, tick and push.</summary>
    public bool IsEnabled(uint appId) => !_disabled.Contains(appId);

    public IReadOnlyCollection<uint> DisabledApps => _disabled;

    public GcChangeInfo? GetChange(uint appId) => _changes.TryGetValue(appId, out var info) ? info : null;

    /// <summary>A plugin that owns runtimes registers itself so a toggle can drop or re-allow them.</summary>
    public void RegisterSource(IGameCoordinatorDescriptorSource source)
    {
        lock (_setLock)
        {
            if (!_sources.Contains(source))
            {
                _sources = _sources.Append(source).ToArray();
            }
        }
    }

    /// <summary>
    /// Switches one coordinator. Fully serialized: the whole sequence (compare, one database transaction with the setting row and
    /// the audit row, snapshot swap, runtime unload/reload) is one unit, so two administrators or a double click cannot leave the
    /// database and the memory state apart. Any database failure rolls back and changes nothing.
    /// </summary>
    public GcSwitchResult Set(uint appId, bool enabled, AdminActor? actor, string targetLabel)
    {
        if (actor is null || !actor.IsValid)
        {
            return new GcSwitchResult(false, false, "No administrator identified for this change.");
        }

        IGameCoordinatorDescriptorSource[] sources;
        lock (_setLock)
        {
            if (_disabled.Contains(appId) != enabled)
            {
                return new GcSwitchResult(true, false, enabled ? "Already enabled." : "Already disabled.");
            }

            try
            {
                Persist(appId, enabled, actor, targetLabel);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not save the switch of game coordinator {AppId}", appId);
                return new GcSwitchResult(false, false, "Could not save the change; nothing was changed.");
            }

            _disabled = enabled ? _disabled.Remove(appId) : _disabled.Add(appId);
            _changes = _changes.SetItem(appId, new GcChangeInfo(DateTime.UtcNow, actor.Name));
            sources = _sources;

            foreach (var source in sources)
            {
                try
                {
                    if (enabled) source.Reload(appId); else source.Unload(appId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Game coordinator {AppId}: {Action} failed after the switch was saved", appId, enabled ? "reload" : "unload");
                }
            }
        }

        return new GcSwitchResult(true, true, enabled ? "Coordinator enabled." : "Coordinator disabled.");
    }

    /// <summary>
    /// Runs <paramref name="replace"/> (a change of the files of one coordinator) while its runtime is dropped, under the same lock as
    /// <see cref="Set"/> (so a toggle and a file swap never interleave, same lock order). An enabled coordinator is unloaded first (this
    /// waits for the message in flight) and allowed to rebuild afterwards, even when the replacement failed; a disabled one stays
    /// disabled: nothing is unloaded or reloaded and its switch row is never touched.
    /// </summary>
    public T RunWithAppUnloaded<T>(uint appId, Func<T> replace)
    {
        lock (_setLock)
        {
            var enabled = !_disabled.Contains(appId);
            if (enabled)
            {
                foreach (var source in _sources)
                {
                    source.Unload(appId);
                }
            }

            try
            {
                return replace();
            }
            finally
            {
                if (enabled)
                {
                    foreach (var source in _sources)
                    {
                        try
                        {
                            source.Reload(appId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Game coordinator {AppId}: reload failed after the files were replaced", appId);
                        }
                    }
                }
            }
        }
    }

    private void Persist(uint appId, bool enabled, AdminActor actor, string targetLabel)
    {
        using var context = _factory.CreateDbContext();
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        var close = connection.State == System.Data.ConnectionState.Closed;
        if (close) connection.Open();
        try
        {
            using var transaction = connection.BeginTransaction();
            using (var upsert = connection.CreateCommand())
            {
                upsert.Transaction = transaction;
                upsert.CommandText = """
                    INSERT INTO GameCoordinatorSettings (AppId, Enabled, UpdatedAtUtc, UpdatedBy)
                    VALUES ($app, $enabled, $at, $by)
                    ON CONFLICT(AppId) DO UPDATE SET Enabled = excluded.Enabled, UpdatedAtUtc = excluded.UpdatedAtUtc, UpdatedBy = excluded.UpdatedBy;
                    """;
                upsert.Parameters.AddWithValue("$app", (long)appId);
                upsert.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
                upsert.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                upsert.Parameters.AddWithValue("$by", actor.Name.Length <= AdminAuditService.MaxActorNameLength ? actor.Name : actor.Name[..AdminAuditService.MaxActorNameLength]);
                upsert.ExecuteNonQuery();
            }

            AdminAuditService.Append(
                connection, transaction, actor,
                enabled ? "gc.enable" : "gc.disable",
                targetLabel,
                enabled ? "was disabled, now enabled" : "was enabled, now disabled");
            transaction.Commit();
        }
        finally
        {
            if (close) connection.Close();
        }
    }

    // A database without the table, locked or corrupt must never block startup: everything starts enabled.
    private void LoadFromDatabase()
    {
        try
        {
            using var context = _factory.CreateDbContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            var close = connection.State == System.Data.ConnectionState.Closed;
            if (close) connection.Open();
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT AppId, Enabled, UpdatedAtUtc, UpdatedBy FROM GameCoordinatorSettings;";
                using var reader = command.ExecuteReader();
                var disabled = ImmutableHashSet.CreateBuilder<uint>();
                var changes = ImmutableDictionary.CreateBuilder<uint, GcChangeInfo>();
                while (reader.Read())
                {
                    var appId = (uint)reader.GetInt64(0);
                    DateTime.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at);
                    changes[appId] = new GcChangeInfo(at, reader.GetString(3));
                    if (reader.GetInt64(1) == 0)
                    {
                        disabled.Add(appId);
                    }
                }

                _disabled = disabled.ToImmutable();
                _changes = changes.ToImmutable();
            }
            finally
            {
                if (close) connection.Close();
            }

            if (_disabled.Count > 0)
            {
                _logger.LogWarning("Game coordinators disabled by the administrator: {Apps}", string.Join(", ", _disabled.OrderBy(a => a)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the game coordinator switches; every coordinator starts enabled");
        }
    }
}
