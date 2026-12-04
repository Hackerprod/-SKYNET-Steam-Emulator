namespace SKYNET_server.Services;

/// <summary>One row of the coordinators page (also the MCP listing). Counters are since server start.</summary>
public sealed record GcRow(
    uint AppId,
    string Name,
    string Kind,
    string Source,
    bool Enabled,
    string State,
    string Version,
    IReadOnlyList<string> HostServices,
    bool Loaded,
    int Sessions,
    long MessagesIn,
    long MessagesOut,
    long RejectedWhileDisabled,
    DateTime? LastActivityUtc,
    string? LastError,
    DateTime? ChangedAtUtc,
    string? ChangedBy);

/// <summary>
/// The only thing the coordinators page and the MCP tool talk to: the union of what the descriptor sources report,
/// joined with the switch, the registry counters and the runtime facts. No game-specific code.
/// </summary>
public sealed class GcCatalogService
{
    public const string StateDisabled = "disabled";
    public const string StateError = "error";
    public const string StateActive = "active";
    public const string StateIdle = "idle";
    public const string StateNotLoaded = "notloaded";
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromMinutes(5);

    private readonly IReadOnlyList<IGameCoordinatorDescriptorSource> _sources;
    private readonly GameCoordinatorPluginRegistry _registry;
    private readonly GameCoordinatorSwitchService _switch;
    private readonly GameCoordinatorTraceService _trace;
    private readonly SteamApiStateService _state;
    private readonly ILogger<GcCatalogService> _logger;

    public GcCatalogService(
        IEnumerable<IGameCoordinatorPlugin> plugins,
        GameCoordinatorPluginRegistry registry,
        GameCoordinatorSwitchService gcSwitch,
        GameCoordinatorTraceService trace,
        SteamApiStateService state,
        ILogger<GcCatalogService> logger)
    {
        _sources = plugins.OfType<IGameCoordinatorDescriptorSource>().ToList();
        _registry = registry;
        _switch = gcSwitch;
        _trace = trace;
        _state = state;
        _logger = logger;
    }

    /// <summary>Test seam: a catalog over explicit sources (the state may be null in self-checks that do not purge events).</summary>
    internal GcCatalogService(
        IReadOnlyList<IGameCoordinatorDescriptorSource> sources,
        GameCoordinatorPluginRegistry registry,
        GameCoordinatorSwitchService gcSwitch,
        GameCoordinatorTraceService trace,
        SteamApiStateService? state,
        ILogger<GcCatalogService> logger)
    {
        _sources = sources;
        _registry = registry;
        _switch = gcSwitch;
        _trace = trace;
        _state = state!;
        _logger = logger;
    }

    /// <summary>Lock-free snapshot: reads descriptors, counters and switch state; never takes the state lock.</summary>
    public IReadOnlyList<GcRow> List()
    {
        var rows = new List<GcRow>();
        foreach (var source in _sources)
        {
            foreach (var descriptor in source.Describe())
            {
                rows.Add(BuildRow(source, descriptor));
            }
        }

        return rows.OrderBy(row => row.AppId).ToList();
    }

    public GcRow? Get(uint appId) => List().FirstOrDefault(row => row.AppId == appId);

    /// <summary>Switches one coordinator on behalf of an administrator. Only coordinators that exist can be switched.</summary>
    public GcSwitchResult SetEnabled(uint appId, bool enabled, AdminActor? actor)
    {
        var descriptor = _sources.SelectMany(source => source.Describe()).FirstOrDefault(d => d.AppId == appId);
        if (descriptor == null)
        {
            return new GcSwitchResult(false, false, "No such coordinator.");
        }

        var label = $"app {appId} ({descriptor.DisplayName})";
        var result = _switch.Set(appId, enabled, actor, label);
        if (!result.Changed)
        {
            return result;
        }

        // After the switch lock is released: purge what was already queued for the app (takes the state lock), then log.
        if (!enabled)
        {
            var purged = _state?.PurgeGcEvents(appId) ?? 0;
            _logger.LogWarning("Admin {Actor} disabled game coordinator {AppId}; {Purged} queued message(s) dropped", actor!.Name, appId, purged);
        }
        else
        {
            _logger.LogWarning("Admin {Actor} enabled game coordinator {AppId}", actor!.Name, appId);
        }

        _trace.Record("log", appId, 0, 0, 0, $"coordinator {(enabled ? "enabled" : "disabled")} by {actor!.Name}");
        return result;
    }

    private GcRow BuildRow(IGameCoordinatorDescriptorSource source, GcDescriptor descriptor)
    {
        var appId = descriptor.AppId;
        var enabled = _switch.IsEnabled(appId);
        var runtime = source.GetRuntimeInfo(appId);
        var counters = _registry.GetCounters(appId);
        var change = _switch.GetChange(appId);
        var lastActivity = counters?.LastActivityUtc;
        var lastError = descriptor.Error ?? runtime?.LastError;

        string state;
        if (!enabled)
        {
            state = StateDisabled;
        }
        else if (descriptor.Error != null || (runtime?.LastErrorAtUtc != null && (runtime.LastOkAtUtc == null || runtime.LastErrorAtUtc > runtime.LastOkAtUtc)))
        {
            state = StateError;
        }
        else if (runtime is { Loaded: false })
        {
            state = StateNotLoaded;
        }
        else if (lastActivity != null && DateTime.UtcNow - lastActivity.Value <= ActiveWindow)
        {
            state = StateActive;
        }
        else
        {
            state = StateIdle;
        }

        return new GcRow(
            appId,
            descriptor.DisplayName,
            descriptor.Kind,
            descriptor.Source,
            enabled,
            state,
            descriptor.Fingerprint,
            descriptor.HostServices,
            runtime?.Loaded ?? false,
            counters?.Sessions ?? 0,
            counters?.MessagesIn ?? 0,
            counters?.MessagesOut ?? 0,
            counters?.RejectedWhileDisabled ?? 0,
            lastActivity,
            lastError,
            change?.AtUtc,
            change?.By);
    }
}
