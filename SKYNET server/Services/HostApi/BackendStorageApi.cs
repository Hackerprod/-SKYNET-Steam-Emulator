using SKYNET_server.Services.Backends;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.HostApi;

/// <summary>Host functions for the module's durable documents. The module id is added here, never taken from the script.</summary>
internal sealed class BackendStorageApi : IBackendHostApi
{
    private const int MaxDocumentBytes = 4 * 1024 * 1024;
    private const int DefaultListLimit = 100;
    private const int MaxListLimit = 1000;

    private readonly string _module;
    private readonly BackendDocumentStore _store;

    public BackendStorageApi(string module, BackendDocumentStore store)
    {
        _module = module;
        _store = store;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beDbGet", Get);
        yield return ("beDbPut", Put);
        yield return ("beDbDelete", a => TsValue.FromBool(_store.Delete(_module, BackendArgs.String(a, 0, "beDbDelete.collection"), BackendArgs.String(a, 1, "beDbDelete.id"))));
        yield return ("beDbList", List);
    }

    private TsValue Get(TsValue[] args)
    {
        var json = _store.Get(_module, BackendArgs.String(args, 0, "beDbGet.collection"), BackendArgs.String(args, 1, "beDbGet.id"));
        return json == null ? TsValue.Null : TsJson.FromText(json);
    }

    private TsValue Put(TsValue[] args)
    {
        var collection = BackendArgs.String(args, 0, "beDbPut.collection");
        var id = BackendArgs.String(args, 1, "beDbPut.id");
        var json = TsJson.ToText(args.Length > 2 ? args[2] : TsValue.Null);
        if (json.Length > MaxDocumentBytes)
        {
            throw new InvalidOperationException("beDbPut.value is larger than 4 MiB");
        }

        _store.Put(_module, collection, id, json);
        return TsValue.Void;
    }

    private TsValue List(TsValue[] args)
    {
        var prefix = BackendArgs.Absent(args, 1) ? string.Empty : BackendArgs.String(args, 1, "beDbList.prefix");
        var limit = BackendArgs.Absent(args, 2) ? DefaultListLimit : BackendArgs.Int(args, 2, "beDbList.limit");
        var rows = new TsArray();
        foreach (var (id, json) in _store.List(_module, BackendArgs.String(args, 0, "beDbList.collection"), prefix, limit < 1 ? DefaultListLimit : Math.Min(limit, MaxListLimit)))
        {
            var row = new TsObject("Object");
            row.SetField("id", TsValue.FromString(id));
            row.SetField("value", TsJson.FromText(json));
            rows.Add(new TsObjectValue(row));
        }

        return new TsArrayValue(rows);
    }
}
