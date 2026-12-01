using Microsoft.EntityFrameworkCore;
using SKYNET_server.Persistence;

namespace SKYNET_server.Services.Backends;

/// <summary>Durable JSON documents of the backend modules (<c>backends.db</c>). Every call carries the module id, so a module cannot see another's rows.</summary>
public sealed class BackendDocumentStore
{
    private readonly IDbContextFactory<BackendsDbContext> _factory;

    public BackendDocumentStore(IDbContextFactory<BackendsDbContext> factory)
    {
        _factory = factory;
    }

    public string? Get(string module, string collection, string id)
    {
        using var db = _factory.CreateDbContext();
        return db.Documents.AsNoTracking().Where(d => d.Module == module && d.Collection == collection && d.Id == id).Select(d => d.Json).FirstOrDefault();
    }

    public void Put(string module, string collection, string id, string json)
    {
        using var db = _factory.CreateDbContext();
        var row = db.Documents.Find(module, collection, id);
        if (row == null)
        {
            db.Documents.Add(new BackendDocumentRecord { Module = module, Collection = collection, Id = id, Json = json, UpdatedUtc = DateTime.UtcNow });
        }
        else
        {
            row.Json = json;
            row.UpdatedUtc = DateTime.UtcNow;
        }

        db.SaveChanges();
    }

    public bool Delete(string module, string collection, string id)
    {
        using var db = _factory.CreateDbContext();
        return db.Documents.Where(d => d.Module == module && d.Collection == collection && d.Id == id).ExecuteDelete() > 0;
    }

    /// <summary>Documents of a collection ordered by id, optionally only those whose id starts with <paramref name="prefix"/>.</summary>
    public List<(string Id, string Json)> List(string module, string collection, string prefix, int limit)
    {
        using var db = _factory.CreateDbContext();
        var query = db.Documents.AsNoTracking().Where(d => d.Module == module && d.Collection == collection);
        if (prefix.Length > 0)
        {
            query = query.Where(d => d.Id.StartsWith(prefix));
        }

        return query.OrderBy(d => d.Id).Take(limit).Select(d => new { d.Id, d.Json }).AsEnumerable().Select(d => (d.Id, d.Json)).ToList();
    }

    public int Count(string module)
    {
        using var db = _factory.CreateDbContext();
        return db.Documents.Count(d => d.Module == module);
    }

    /// <summary>Number of documents and the total size of their JSON text in characters.</summary>
    public (int Documents, long Chars) Usage(string module)
    {
        using var db = _factory.CreateDbContext();
        var rows = db.Documents.AsNoTracking().Where(d => d.Module == module);
        return (rows.Count(), rows.Sum(d => (long?)d.Json.Length) ?? 0);
    }

    /// <summary>Removes every document of a module; returns how many were deleted.</summary>
    public int DeleteModule(string module)
    {
        using var db = _factory.CreateDbContext();
        return db.Documents.Where(d => d.Module == module).ExecuteDelete();
    }
}
