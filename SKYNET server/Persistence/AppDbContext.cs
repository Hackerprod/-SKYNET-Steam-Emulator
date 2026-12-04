using System.Collections.Generic;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SKYNET_server.Json;
using SKYNET_server.Persistence.Entities;

namespace SKYNET_server.Persistence;

/// <summary>
/// Durable Steam/server state. This database owns identity, authentication,
/// relationships, generic Steam stats, remote storage, and web/server state.
/// Game Coordinator data belongs in <see cref="DotaDbContext"/>.
/// </summary>
public sealed class SteamDbContext : DbContext
{
    public SteamDbContext(DbContextOptions<SteamDbContext> options) : base(options)
    {
    }

    public DbSet<UserRecord> Users => Set<UserRecord>();
    public DbSet<FriendEdge> Friends => Set<FriendEdge>();
    public DbSet<FriendRequestRecord> FriendRequests => Set<FriendRequestRecord>();
    public DbSet<AvatarRecord> Avatars => Set<AvatarRecord>();
    public DbSet<StatRecord> Stats => Set<StatRecord>();
    public DbSet<AchievementRecord> Achievements => Set<AchievementRecord>();
    public DbSet<InventoryItemRecord> InventoryItems => Set<InventoryItemRecord>();
    public DbSet<LeaderboardRecord> Leaderboards => Set<LeaderboardRecord>();
    public DbSet<LeaderboardScoreRecord> LeaderboardScores => Set<LeaderboardScoreRecord>();
    public DbSet<WorkshopItemRecord> WorkshopItems => Set<WorkshopItemRecord>();
    public DbSet<WorkshopSubscriptionRecord> WorkshopSubscriptions => Set<WorkshopSubscriptionRecord>();
    public DbSet<WebAccountRecord> WebAccounts => Set<WebAccountRecord>();
    public DbSet<WebSessionRecord> WebSessions => Set<WebSessionRecord>();
    public DbSet<RemoteFileRecord> RemoteFiles => Set<RemoteFileRecord>();
    public DbSet<RemoteFileShareRecord> RemoteFileShares => Set<RemoteFileShareRecord>();
    public DbSet<AppStateRecord> AppState => Set<AppStateRecord>();
    public DbSet<GameCoordinatorSettingRecord> GameCoordinatorSettings => Set<GameCoordinatorSettingRecord>();
    public DbSet<AdminAuditRecord> AdminAudit => Set<AdminAuditRecord>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<ulong>().HaveConversion<UlongToLongConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserRecord>().HasKey(x => x.SteamId);
        modelBuilder.Entity<FriendEdge>().HasKey(x => new { x.SteamId, x.FriendSteamId });
        modelBuilder.Entity<FriendRequestRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<AvatarRecord>().HasKey(x => x.SteamId);
        modelBuilder.Entity<StatRecord>().HasKey(x => new { x.SteamId, x.Name });
        modelBuilder.Entity<AchievementRecord>().HasKey(x => new { x.SteamId, x.Name });
        modelBuilder.Entity<InventoryItemRecord>(b =>
        {
            b.HasKey(x => x.ItemId);
            b.Property(x => x.Properties).HasJsonConversion();
            b.HasIndex(x => new { x.SteamId, x.AppId });
            b.HasIndex(x => new { x.SteamId, x.AppId, x.DefId });
        });
        modelBuilder.Entity<LeaderboardRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<LeaderboardRecord>().Property(x => x.Id).ValueGeneratedOnAdd();
        modelBuilder.Entity<LeaderboardRecord>().HasIndex(x => new { x.AppId, x.Name }).IsUnique();
        modelBuilder.Entity<LeaderboardScoreRecord>().HasKey(x => new { x.LeaderboardId, x.SteamId });
        modelBuilder.Entity<LeaderboardScoreRecord>().HasIndex(x => x.SteamId);
        modelBuilder.Entity<LeaderboardScoreRecord>()
            .HasOne<LeaderboardRecord>()
            .WithMany()
            .HasForeignKey(x => x.LeaderboardId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WorkshopItemRecord>().HasKey(x => x.PublishedFileId);
        modelBuilder.Entity<WorkshopItemRecord>().HasIndex(x => x.ConsumerAppId);
        modelBuilder.Entity<WorkshopSubscriptionRecord>()
            .HasKey(x => new { x.SteamId, x.AppId, x.PublishedFileId });
        modelBuilder.Entity<WorkshopSubscriptionRecord>().HasIndex(x => x.PublishedFileId);
        modelBuilder.Entity<WorkshopSubscriptionRecord>()
            .HasOne<WorkshopItemRecord>()
            .WithMany()
            .HasForeignKey(x => x.PublishedFileId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<WebAccountRecord>().HasKey(x => x.Username);
        modelBuilder.Entity<WebSessionRecord>().HasKey(x => x.AccessToken);
        modelBuilder.Entity<RemoteFileRecord>().HasKey(x => new { x.OwnerSteamId, x.AppId, x.NormalizedName });
        modelBuilder.Entity<RemoteFileShareRecord>().HasKey(x => x.Handle);
        modelBuilder.Entity<RemoteFileShareRecord>().Property(x => x.Handle).ValueGeneratedNever();
        modelBuilder.Entity<AppStateRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<GameCoordinatorSettingRecord>(b =>
        {
            b.HasKey(x => x.AppId);
            b.Property(x => x.AppId).ValueGeneratedNever();
        });
        modelBuilder.Entity<AdminAuditRecord>().HasKey(x => x.Id);

        modelBuilder.Entity<WebAccountRecord>().HasIndex(x => x.SteamId);
        modelBuilder.Entity<WebSessionRecord>().HasIndex(x => x.SteamId);
        modelBuilder.Entity<FriendRequestRecord>().HasIndex(x => x.ToSteamId);
        modelBuilder.Entity<FriendRequestRecord>().HasIndex(x => x.FromSteamId);
    }
}

/// <summary>
/// Durable Dota Game Coordinator state. This database owns Dota lobbies, game
/// servers, cosmetics, live-match cache, and GC/user state that is specific to
/// Dota 2. Steam identity and relationships are resolved through steam.db.
/// </summary>
public sealed class DotaDbContext : DbContext
{
    public DotaDbContext(DbContextOptions<DotaDbContext> options) : base(options)
    {
    }

    public DbSet<GameServerRecord> GameServers => Set<GameServerRecord>();
    public DbSet<LobbyRecord> Lobbies => Set<LobbyRecord>();
    public DbSet<DotaItemRecord> DotaItems => Set<DotaItemRecord>();
    public DbSet<DotaEquipmentRecord> DotaEquipment => Set<DotaEquipmentRecord>();
    public DbSet<DotaItemStyleRecord> DotaItemStyles => Set<DotaItemStyleRecord>();
    public DbSet<DotaMatchRecord> DotaMatches => Set<DotaMatchRecord>();
    public DbSet<DotaMatchPlayerRecord> DotaMatchPlayers => Set<DotaMatchPlayerRecord>();
    public DbSet<CosmeticSettingsRecord> CosmeticSettings => Set<CosmeticSettingsRecord>();
    public DbSet<DotaHeroIdRecord> DotaHeroIds => Set<DotaHeroIdRecord>();
    public DbSet<DotaHeroSlotRecord> DotaHeroSlots => Set<DotaHeroSlotRecord>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<ulong>().HaveConversion<UlongToLongConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DotaItemRecord>().HasKey(x => x.DefIndex);
        modelBuilder.Entity<DotaEquipmentRecord>().HasKey(x => new { x.SteamId, x.HeroId, x.SlotId, x.DefIndex });
        modelBuilder.Entity<DotaItemStyleRecord>().HasKey(x => new { x.SteamId, x.DefIndex });
        modelBuilder.Entity<CosmeticSettingsRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<DotaHeroIdRecord>().HasKey(x => x.Name);
        modelBuilder.Entity<DotaHeroSlotRecord>().HasKey(x => new { x.HeroName, x.SlotName });
        modelBuilder.Entity<DotaMatchPlayerRecord>().HasIndex(x => x.SteamId);

        modelBuilder.Entity<GameServerRecord>(b =>
        {
            b.HasKey(x => x.SteamId);
            b.Property(x => x.KeyValues).HasJsonConversion();
        });

        modelBuilder.Entity<LobbyRecord>(b =>
        {
            b.HasKey(x => x.SteamId);
            b.Property(x => x.LobbyData).HasJsonConversion();
            b.Property(x => x.Members).HasJsonConversion();
            b.Property(x => x.GameServer).HasJsonConversion();
        });

        modelBuilder.Entity<DotaItemRecord>(b =>
        {
            b.Property(x => x.HeroNames).HasJsonConversion();
            b.Property(x => x.HeroIds).HasJsonConversion();
        });

        modelBuilder.Entity<DotaMatchRecord>(b =>
        {
            b.HasKey(x => x.LobbyId);
            b.HasMany(x => x.Players)
                .WithOne(x => x.Match!)
                .HasForeignKey(x => x.LobbyId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DotaMatchPlayerRecord>(b =>
        {
            b.HasKey(x => new { x.LobbyId, x.SteamId });
            b.Property(x => x.Equipment).HasJsonConversion();
        });
    }
}

internal sealed class UlongToLongConverter : ValueConverter<ulong, long>
{
    public UlongToLongConverter()
        : base(v => unchecked((long)v), v => unchecked((ulong)v))
    {
    }
}

internal static class DbContextJsonConversion
{
    private static readonly JsonSerializerOptions JsonOpts = SkynetJsonSerializerOptions.CreateCompatible();

    internal static ValueConverter<T, string> JsonConverter<T>() => new(
        v => JsonSerializer.Serialize(v, JsonOpts),
        v => JsonSerializer.Deserialize<T>(v, JsonOpts)!);

    internal static ValueComparer<T> JsonComparer<T>() => new(
        (a, b) => JsonSerializer.Serialize(a, JsonOpts) == JsonSerializer.Serialize(b, JsonOpts),
        v => v == null ? 0 : JsonSerializer.Serialize(v, JsonOpts).GetHashCode(),
        v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, JsonOpts), JsonOpts)!);
}

internal static class PropertyBuilderJsonExtensions
{
    /// <summary>Stores a value object/collection as a JSON text column.</summary>
    public static Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<T> HasJsonConversion<T>(
        this Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<T> builder)
    {
        builder.HasConversion(DbContextJsonConversion.JsonConverter<T>(), DbContextJsonConversion.JsonComparer<T>());
        return builder;
    }
}
