using Microsoft.EntityFrameworkCore;

namespace SKYNET_server.Persistence;

/// <summary>One JSON document of a backend module. The module id is part of the key: a module only ever sees its own rows.</summary>
public sealed class BackendDocumentRecord
{
    public string Module { get; set; } = string.Empty;
    public string Collection { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Json { get; set; } = "null";
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>backends.db: the durable documents written by backend modules through the host storage functions.</summary>
public sealed class BackendsDbContext : DbContext
{
    public BackendsDbContext(DbContextOptions<BackendsDbContext> options) : base(options)
    {
    }

    public DbSet<BackendDocumentRecord> Documents => Set<BackendDocumentRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BackendDocumentRecord>().HasKey(x => new { x.Module, x.Collection, x.Id });
    }
}
