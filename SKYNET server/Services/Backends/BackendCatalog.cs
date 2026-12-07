using System.Text.Json;
using System.Text.RegularExpressions;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// Discovers <c>&lt;root&gt;\&lt;id&gt;\backend.json</c> and answers which module owns a host. The snapshot is rebuilt when a manifest changed
/// (checked at most once per second), so adding, editing or disabling a module needs no restart. Reads never block on a rescan of another thread.
/// </summary>
public sealed partial class BackendCatalog
{
    private static readonly JsonSerializerOptions ManifestOptions = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };

    [GeneratedRegex("^[a-z0-9-]{1,40}$")]
    private static partial Regex IdGrammar();

    /// <summary>The <c>entryVersion</c> values of backend.json this server understands (absent means 1). A newer module is listed with an error instead of running wrongly.</summary>
    public static readonly IReadOnlyList<int> KnownEntryVersions = [1];

    private sealed class Manifest
    {
        public int? EntryVersion { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public bool? Enabled { get; set; }
        public bool? EncryptedAppTickets { get; set; }
        public List<uint>? AppIds { get; set; }
        public List<string>? Hosts { get; set; }
    }

    private sealed record Snapshot(
        string Signature,
        IReadOnlyList<BackendDefinition> All,
        Dictionary<string, BackendDefinition> Exact,
        List<(string Pattern, BackendDefinition Definition)> Wildcards);

    private readonly string _root;
    private readonly ILogger? _logger;
    private readonly object _sync = new();
    private volatile Snapshot _snapshot;
    private long _checkedAt = Environment.TickCount64;

    public BackendCatalog(string root, ILogger? logger = null)
    {
        _root = root;
        _logger = logger;
        _snapshot = Build(Signature());
    }

    public string RootPath => _root;

    /// <summary>Environment <c>SKYNET_BACKENDS_ROOT</c>, else the nearest <c>Backends</c> folder at or above the content root.</summary>
    public static string ResolveRoot(string contentRootPath)
    {
        var configured = Environment.GetEnvironmentVariable("SKYNET_BACKENDS_ROOT");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return Path.GetFullPath(configured);
        }

        for (var current = new DirectoryInfo(contentRootPath); current != null; current = current.Parent)
        {
            var candidate = Path.Combine(current.FullName, "Backends");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(contentRootPath, "Backends");
    }

    public IReadOnlyList<BackendDefinition> List() => Current().All;

    /// <summary>The module that owns this host, or null when no enabled module claims it.</summary>
    public BackendDefinition? FindByHost(string host)
    {
        var snapshot = Current();
        host = BackendHostPattern.Normalize(host);
        if (snapshot.Exact.TryGetValue(host, out var exact))
        {
            return exact;
        }

        foreach (var (pattern, definition) in snapshot.Wildcards)
        {
            if (BackendHostPattern.Matches(pattern, host))
            {
                return definition;
            }
        }

        return null;
    }

    public BackendDefinition? Find(string id) => Current().All.FirstOrDefault(d => d.Id == id);

    public IReadOnlyList<BackendDefinition> ForApp(uint appId) => Current().All.Where(d => d.Claims && d.AppIds.Contains(appId)).ToList();

    /// <summary>Rescans now instead of waiting for the next periodic check.</summary>
    public void Rescan()
    {
        lock (_sync)
        {
            _snapshot = Build(Signature());
            _checkedAt = Environment.TickCount64;
        }
    }

    private Snapshot Current()
    {
        if (Environment.TickCount64 - _checkedAt >= 1000)
        {
            lock (_sync)
            {
                if (Environment.TickCount64 - _checkedAt >= 1000)
                {
                    var signature = Signature();
                    if (signature != _snapshot.Signature)
                    {
                        _snapshot = Build(signature);
                    }

                    _checkedAt = Environment.TickCount64;
                }
            }
        }

        return _snapshot;
    }

    private IEnumerable<string> ManifestFolders()
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        return Directory.EnumerateDirectories(_root)
            .Where(d => !Path.GetFileName(d).StartsWith('_') && File.Exists(Path.Combine(d, "backend.json")))
            .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal);
    }

    private string Signature()
    {
        return string.Join('|', ManifestFolders().Select(d =>
        {
            var file = new FileInfo(Path.Combine(d, "backend.json"));
            return Path.GetFileName(d) + ":" + file.Length + ":" + file.LastWriteTimeUtc.Ticks + ":" + File.Exists(Path.Combine(d, "main.ts"));
        }));
    }

    private Snapshot Build(string signature)
    {
        var parsed = ManifestFolders().Select(Read).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = new List<BackendDefinition>();
        var exact = new Dictionary<string, BackendDefinition>(StringComparer.Ordinal);
        var wildcards = new List<(string, BackendDefinition)>();
        foreach (var definition in parsed)
        {
            var conflicts = new List<string>();
            var claimed = new List<string>();
            if (definition.Claims)
            {
                foreach (var host in definition.Hosts)
                {
                    if (owners.TryGetValue(host, out var owner))
                    {
                        conflicts.Add(host + " is owned by " + owner);
                        _logger?.LogWarning("Backend module {Module} does not get host {Host}: owned by {Owner}", definition.Id, host, owner);
                    }
                    else
                    {
                        owners[host] = definition.Id;
                        claimed.Add(host);
                    }
                }
            }

            var final = definition with { Conflicts = conflicts };
            all.Add(final);
            foreach (var host in claimed)
            {
                if (host.StartsWith("*.", StringComparison.Ordinal))
                {
                    wildcards.Add((host, final));
                }
                else
                {
                    exact[host] = final;
                }
            }

            if (final.Error != null)
            {
                _logger?.LogWarning("Backend module {Module} is not loaded: {Error}", final.Id, final.Error);
            }
        }

        return new Snapshot(signature, all, exact, wildcards);
    }

    internal static BackendDefinition Read(string folder)
    {
        var folderName = Path.GetFileName(folder);
        Manifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(folder, "backend.json")), ManifestOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return Failed(folderName, folder, "invalid backend.json: " + ex.Message);
        }

        if (manifest == null)
        {
            return Failed(folderName, folder, "invalid backend.json: empty");
        }

        var hosts = (manifest.Hosts ?? []).Select(BackendHostPattern.Normalize).Distinct(StringComparer.Ordinal).ToList();
        string? error = null;
        if (!IdGrammar().IsMatch(folderName) || manifest.Id != folderName)
        {
            error = "id must equal the folder name and match [a-z0-9-]{1,40}";
        }
        else if (!KnownEntryVersions.Contains(manifest.EntryVersion ?? 1))
        {
            error = $"entryVersion {manifest.EntryVersion} is not supported by this server (supported: {string.Join(", ", KnownEntryVersions)})";
        }
        else if (hosts.Count == 0)
        {
            error = "no hosts";
        }
        else if (hosts.FirstOrDefault(h => !BackendHostPattern.IsValid(h)) is { } bad)
        {
            error = "invalid host pattern '" + bad + "'";
        }
        else if (!File.Exists(Path.Combine(folder, "main.ts")))
        {
            error = "main.ts is missing";
        }

        return new BackendDefinition(folderName, manifest.Name ?? folderName, manifest.Enabled ?? true, manifest.AppIds ?? [], hosts, folder, error, [], manifest.EncryptedAppTickets ?? false);
    }

    private static BackendDefinition Failed(string id, string folder, string error)
        => new(id, id, true, [], [], folder, error, []);
}
