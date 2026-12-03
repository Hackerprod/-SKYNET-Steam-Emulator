using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKYNET_server.Services;

/// <summary>
/// Per-game compatibility hints for the launcher, read from Data/compat/games.json (an object keyed by AppID; each entry: injectAfterModules, injectSettleMs, note).
/// The file is re-read when it changes; a missing or malformed file means no hints. GET api/games/{appId}/compat serves one entry (an empty object when there is none).
/// </summary>
public sealed class GameCompatTable
{
    private readonly string _path;
    private readonly object _lock = new();
    private DateTime _stamp = DateTime.MinValue;
    private Dictionary<string, JsonNode> _entries = new();

    public GameCompatTable(string dataRoot) { _path = Path.Combine(dataRoot, "compat", "games.json"); }

    public static string ResolveDataRoot(string contentRootPath)
    {
        var configured = Environment.GetEnvironmentVariable("SKYNET_DATA_ROOT")?.Trim();
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var root = new DirectoryInfo(Path.GetFullPath(contentRootPath));
        for (var current = root; current != null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "SKYNET server.csproj"))) return Path.Combine(current.FullName, "Data");
            if (File.Exists(Path.Combine(current.FullName, "SKYNET server", "SKYNET server.csproj"))) return Path.Combine(current.FullName, "SKYNET server", "Data");
        }
        return Path.Combine(root.FullName, "Data");
    }

    /// <summary>The hint object of the game, or an empty object.</summary>
    public JsonObject Get(uint appId)
    {
        lock (_lock)
        {
            Reload();
            return _entries.TryGetValue(appId.ToString(), out var node) && node is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject();
        }
    }

    private void Reload()
    {
        try
        {
            var stamp = File.Exists(_path) ? File.GetLastWriteTimeUtc(_path) : DateTime.MinValue;
            if (stamp == _stamp) return;
            _stamp = stamp;
            _entries = new();
            if (stamp == DateTime.MinValue) return;
            if (JsonNode.Parse(File.ReadAllText(_path)) is JsonObject root)
                foreach (var kv in root) if (kv.Value != null) _entries[kv.Key] = kv.Value.DeepClone();
        }
        catch { _entries = new(); }
    }
}

/// <summary>--verify-compat: the compatibility table (known entry, unknown game, missing file, malformed file, file change picked up).</summary>
public static class GameCompatSelfCheck
{
    public static bool Run(Action<string> log)
    {
        var failures = 0;
        void Check(bool ok, string what) { log((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
        var root = Path.Combine(Path.GetTempPath(), "skynet-compat-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var table = new GameCompatTable(root);
            Check(table.Get(3224770).Count == 0, "missing file: empty object");
            Directory.CreateDirectory(Path.Combine(root, "compat"));
            var file = Path.Combine(root, "compat", "games.json");
            File.WriteAllText(file, "{ not json");
            Check(table.Get(3224770).Count == 0, "malformed file: empty object");
            File.WriteAllText(file, """{ "3224770": { "injectAfterModules": ["GameAssembly.dll","clrjit.dll"], "injectSettleMs": 300, "note": "x" } }""");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            var e = table.Get(3224770);
            Check(e["injectSettleMs"]?.GetValue<int>() == 300 && e["injectAfterModules"]?.AsArray().Count == 2, "known game: entry served as written");
            Check(table.Get(1).Count == 0, "unknown game: empty object");
            // the file shipped in the repo parses and holds the Umamusume entry
            var shipped = Path.Combine(GameCompatTable.ResolveDataRoot(AppContext.BaseDirectory), "compat", "games.json");
            if (File.Exists(shipped))
            {
                var real = new GameCompatTable(Path.GetDirectoryName(Path.GetDirectoryName(shipped))!).Get(3224770);
                Check(real["injectAfterModules"]?.AsArray().Any(n => n?.GetValue<string>() == "GameAssembly.dll") == true, "shipped Data/compat/games.json: AppID 3224770 waits for GameAssembly.dll");
            }
            else log("SKIP shipped table not found beside the server");
        }
        catch (Exception ex) { Check(false, "unexpected exception: " + ex); }
        finally { try { Directory.Delete(root, true); } catch { } }
        log(failures == 0 ? "compat self-check: all passed" : $"compat self-check: {failures} failure(s)");
        return failures == 0;
    }
}
