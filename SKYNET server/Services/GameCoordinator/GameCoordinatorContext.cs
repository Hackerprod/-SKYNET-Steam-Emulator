using SKYNET_server.Models;

namespace SKYNET_server.Services;

public sealed class GameCoordinatorContext
{
    public uint AppId { get; init; }
    public ulong SteamId { get; init; }
    public uint AccountId { get; init; }
    public string PersonaName { get; init; } = string.Empty;

    // Source IP of the machine sending this GC exchange. Used so a launched game
    // server advertises the launcher's reachable address (LAN/ZeroTier) instead
    // of 127.0.0.1, letting other players connect to the match.
    public string ClientIp { get; init; } = string.Empty;
}

public interface IGameCoordinatorPlugin
{
    bool CanHandle(uint appId);
    ApiGCExchangeResponse Exchange(GameCoordinatorContext context, ApiGCExchangeRequest request);
    ApiGCExchangeResponse Poll(GameCoordinatorContext context);
}

/// <summary>
/// Optional capability used by the admin GC message inspector to resolve a
/// numeric message type without hardcoding any game's numbering scheme.
/// </summary>
public interface IGameCoordinatorMessageTypeCatalog
{
    bool TryDescribeMessageType(uint appId, uint messageType, out GcMessageTypeDescriptor descriptor);
}

public readonly record struct GcMessageTypeDescriptor(string DisplayName, string ProtoTypeName);

public interface IGameCoordinatorTicker
{
    void Tick();
}

public static class GameCoordinatorPendingMessages
{
    private const int MaxQueuedPerRecipient = 256;
    private static readonly object Sync = new();
    private static readonly Dictionary<(uint AppId, ulong SteamId), Queue<ApiGCMessage>> Queues = new();

    public static void Enqueue(uint appId, ulong steamId, ApiGCMessage message)
    {
        lock (Sync)
        {
            if (!Queues.TryGetValue((appId, steamId), out var queue))
            {
                queue = new Queue<ApiGCMessage>();
                Queues[(appId, steamId)] = queue;
            }

            queue.Enqueue(message);
            while (queue.Count > MaxQueuedPerRecipient)
            {
                queue.Dequeue();
            }
        }
    }

    public static List<ApiGCMessage> Drain(uint appId, ulong steamId)
    {
        lock (Sync)
        {
            if (!Queues.TryGetValue((appId, steamId), out var queue) || queue.Count == 0)
            {
                return new List<ApiGCMessage>();
            }

            var drained = queue.ToList();
            Queues.Remove((appId, steamId));
            return drained;
        }
    }
}

/// <summary>In-memory (since server start) counters of one coordinator. Admin-only; never part of any answer to a client.</summary>
public sealed class GcCounters
{
    public const int MaxSessions = 10_000;
    public static readonly TimeSpan SessionWindow = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private readonly Dictionary<ulong, DateTime> _sessions = new();
    private long _in;
    private long _out;
    private long _unhandled;
    private long _rejected;
    private long _lastActivityTicks;

    public long MessagesIn => Interlocked.Read(ref _in);
    public long MessagesOut => Interlocked.Read(ref _out);
    public long Unhandled => Interlocked.Read(ref _unhandled);
    public long RejectedWhileDisabled => Interlocked.Read(ref _rejected);
    public DateTime? LastActivityUtc => Interlocked.Read(ref _lastActivityTicks) is var ticks and > 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;

    public void NoteIn(ulong steamId)
    {
        Interlocked.Increment(ref _in);
        Touch(steamId);
    }

    public void NoteOut(int count)
    {
        if (count > 0) Interlocked.Add(ref _out, count);
        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
    }

    public void NoteUnhandled() => Interlocked.Increment(ref _unhandled);

    public void NoteRejected(ulong steamId)
    {
        Interlocked.Increment(ref _rejected);
        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>Distinct steam ids seen in the last 5 minutes.</summary>
    public int Sessions
    {
        get
        {
            lock (_sync)
            {
                Sweep(DateTime.UtcNow);
                return _sessions.Count;
            }
        }
    }

    private void Touch(ulong steamId)
    {
        Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
        if (steamId == 0) return;
        lock (_sync)
        {
            var now = DateTime.UtcNow;
            if (!_sessions.ContainsKey(steamId) && _sessions.Count >= MaxSessions)
            {
                Sweep(now);
                if (_sessions.Count >= MaxSessions) return; // still full: new ids are simply not counted
            }

            _sessions[steamId] = now;
        }
    }

    private void Sweep(DateTime now)
    {
        var limit = now - SessionWindow;
        List<ulong>? old = null;
        foreach (var pair in _sessions)
        {
            if (pair.Value < limit) (old ??= new List<ulong>()).Add(pair.Key);
        }

        if (old != null)
        {
            foreach (var id in old) _sessions.Remove(id);
        }
    }
}

public sealed class GameCoordinatorPluginRegistry
{
    // Per-(app, steam) throttle of the "disabled" trace entry, so a client retrying its hello cannot fill the 1000-entry ring.
    private static readonly TimeSpan DisabledTraceInterval = TimeSpan.FromSeconds(60);
    private const int DisabledTraceSoftCap = 1_000;
    private const int DisabledTraceHardCap = 2_000;

    private readonly List<IGameCoordinatorPlugin> _plugins;
    private readonly GameCoordinatorTraceService _trace;
    private readonly GameCoordinatorMessageDecoder _decoder;
    private readonly GameCoordinatorSwitchService? _switch;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, GcCounters> _counters = new();
    private readonly object _disabledTraceSync = new();
    private readonly Dictionary<(uint AppId, ulong SteamId), DateTime> _disabledTraceAt = new();
    private long _otherIn;
    private long _otherUnhandled;

    public GameCoordinatorPluginRegistry(
        IEnumerable<IGameCoordinatorPlugin> plugins,
        GameCoordinatorTraceService trace,
        GameCoordinatorMessageDecoder decoder,
        GameCoordinatorSwitchService? gcSwitch = null)
    {
        _plugins = plugins.ToList();
        _trace = trace;
        _decoder = decoder;
        _switch = gcSwitch;
    }

    /// <summary>Messages for apps without any coordinator (one bucket: the app id comes from the client and must not create entries).</summary>
    public long OtherMessagesIn => Interlocked.Read(ref _otherIn);

    public long OtherUnhandled => Interlocked.Read(ref _otherUnhandled);

    /// <summary>Counters of one coordinator, or null when it never saw traffic.</summary>
    public GcCounters? GetCounters(uint appId) => _counters.TryGetValue(appId, out var counters) ? counters : null;

    public ApiGCExchangeResponse Exchange(GameCoordinatorContext context, ApiGCExchangeRequest request)
    {
        if (_switch != null && !_switch.IsEnabled(context.AppId))
        {
            // Disabled: the same empty answer as "no coordinator for this app"; the state is visible to admins only.
            CountersFor(context.AppId).NoteRejected(context.SteamId);
            TraceDisabled(context, request.MessageType);
            return new ApiGCExchangeResponse();
        }

        var plugin = _plugins.FirstOrDefault(candidate => candidate.CanHandle(context.AppId));
        RecordRequest(context, request, plugin);
        var counters = plugin != null ? CountersFor(context.AppId) : null;
        if (counters != null)
        {
            counters.NoteIn(context.SteamId);
        }
        else
        {
            Interlocked.Increment(ref _otherIn);
        }

        if (plugin == null)
        {
            Interlocked.Increment(ref _otherUnhandled);
            RecordUnhandled(context, request);
            return new ApiGCExchangeResponse();
        }

        var response = plugin.Exchange(context, request) ?? new ApiGCExchangeResponse();
        counters!.NoteOut(response.Messages.Count);
        RecordResponses(context, plugin, response, "out");
        if (!response.Handled)
        {
            counters.NoteUnhandled();
            RecordUnhandled(context, request);
        }

        return response;
    }

    public ApiGCExchangeResponse Poll(GameCoordinatorContext context)
    {
        if (_switch != null && !_switch.IsEnabled(context.AppId))
        {
            return new ApiGCExchangeResponse();
        }

        var plugin = _plugins.FirstOrDefault(candidate => candidate.CanHandle(context.AppId));
        if (plugin == null)
        {
            return new ApiGCExchangeResponse();
        }

        var response = plugin.Poll(context) ?? new ApiGCExchangeResponse();
        RecordResponses(context, plugin, response, "push");
        CountersFor(context.AppId).NoteOut(response.Messages.Count);
        return response;
    }

    /// <summary>A server-initiated message was handed to a client (counts only coordinators that already have counters).</summary>
    public void NotePush(uint appId)
    {
        if (_counters.TryGetValue(appId, out var counters))
        {
            counters.NoteOut(1);
        }
    }

    /// <summary>A server-initiated message for a disabled coordinator was dropped before it was queued.</summary>
    public void NoteDroppedPush(uint appId, ulong recipientSteamId, uint messageType)
    {
        if (_switch == null || _switch.IsEnabled(appId))
        {
            return;
        }

        CountersFor(appId).NoteRejected(recipientSteamId);
        TraceDisabled(new GameCoordinatorContext { AppId = appId, SteamId = recipientSteamId }, messageType);
    }

    // Only called for apps that have a coordinator (the plugin handled them) or that are in the disabled set, which only
    // contains coordinators toggled by an administrator, so an arbitrary client app id never creates an entry.
    private GcCounters CountersFor(uint appId) => _counters.GetOrAdd(appId, _ => new GcCounters());

    private void TraceDisabled(GameCoordinatorContext context, uint messageType)
    {
        var now = DateTime.UtcNow;
        var key = (context.AppId, context.SteamId);
        lock (_disabledTraceSync)
        {
            if (_disabledTraceAt.TryGetValue(key, out var last) && now - last < DisabledTraceInterval)
            {
                return;
            }

            if (!_disabledTraceAt.ContainsKey(key) && _disabledTraceAt.Count >= DisabledTraceSoftCap)
            {
                var limit = now - DisabledTraceInterval;
                foreach (var stale in _disabledTraceAt.Where(pair => pair.Value < limit).Select(pair => pair.Key).ToList())
                {
                    _disabledTraceAt.Remove(stale);
                }

                if (_disabledTraceAt.Count >= DisabledTraceHardCap)
                {
                    return; // still full: this key is simply not traced
                }
            }

            _disabledTraceAt[key] = now;
        }

        // Same fields as an "unhandled" entry; only the kind label tells an administrator why.
        _trace.Record("disabled", context.AppId, context.SteamId, messageType, 0, context.PersonaName);
    }

    private void RecordRequest(
        GameCoordinatorContext context,
        ApiGCExchangeRequest request,
        IGameCoordinatorPlugin? plugin)
    {
        RecordMessage(
            "in",
            context,
            request.MessageType,
            request.BodyBase64,
            request.SourceJobId,
            null,
            protobuf: false,
            detail: context.PersonaName,
            plugin: plugin);
    }

    private void RecordResponses(
        GameCoordinatorContext context,
        IGameCoordinatorPlugin plugin,
        ApiGCExchangeResponse response,
        string kind)
    {
        foreach (var message in response.Messages)
        {
            var detail = message.TargetJobId is { } targetJobId
                ? $"job {targetJobId}"
                : string.Empty;
            RecordMessage(
                kind,
                context,
                message.MessageType,
                message.PayloadBase64,
                null,
                message.TargetJobId,
                message.Protobuf,
                detail,
                plugin);
        }
    }

    private void RecordUnhandled(GameCoordinatorContext context, ApiGCExchangeRequest request)
    {
        _trace.Record(
            "unhandled",
            context.AppId,
            context.SteamId,
            request.MessageType,
            0,
            context.PersonaName);
    }

    private void RecordMessage(
        string kind,
        GameCoordinatorContext context,
        uint messageType,
        string? payloadBase64,
        ulong? sourceJobId,
        ulong? targetJobId,
        bool protobuf,
        string detail,
        IGameCoordinatorPlugin? plugin)
    {
        var payload = TryDecodePayload(payloadBase64, out var payloadError);
        string? decodedTypeName = null;
        string? decodedJson = null;
        string? decodeError = payloadError;
        if (payload is { Length: > 0 } && plugin != null)
        {
            if (_decoder.TryDecode(plugin, context.AppId, messageType, payload,
                    out var typeName, out var json, out var reason))
            {
                decodedTypeName = typeName;
                decodedJson = json;
            }
            else
            {
                decodedTypeName = string.IsNullOrEmpty(typeName) ? null : typeName;
                decodeError = reason;
            }
        }

        _trace.Record(
            kind,
            context.AppId,
            context.SteamId,
            messageType,
            payload?.Length ?? GameCoordinatorTraceService.EstimatePayloadSize(payloadBase64),
            detail,
            payloadBase64,
            sourceJobId,
            targetJobId,
            protobuf,
            decodedTypeName,
            decodedJson,
            decodeError);
    }

    private static byte[]? TryDecodePayload(string? payloadBase64, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(payloadBase64))
        {
            return Array.Empty<byte>();
        }

        try
        {
            return Convert.FromBase64String(payloadBase64);
        }
        catch (FormatException)
        {
            error = "payload is not valid base64";
            return null;
        }
    }
}
