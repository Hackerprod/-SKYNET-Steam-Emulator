using System.Diagnostics;
using System.Text;
using SKYNET_server.Services.Networking;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// Runs the WebSocket events of the modules: <c>open</c> decides the upgrade, <c>message</c> and <c>close</c> follow. Every call goes through the module lock of the runtime cache;
/// a connection whose runtime was replaced is closed with 1012 and never reaches the new runtime. Trace and counters are recorded here.
/// </summary>
public sealed class BackendWebSocketHost : IBackendWebSocketHost
{
    private const int RestartCode = 1012;
    private const string RestartReason = "service restart";

    private readonly BackendCatalog _catalog;
    private readonly BackendRuntimeCache _runtimes;
    private readonly BackendWebSocketRegistry _registry;
    private readonly BackendTraceService _trace;
    private readonly ILogger<BackendWebSocketHost> _logger;

    public BackendWebSocketHost(BackendCatalog catalog, BackendRuntimeCache runtimes, BackendWebSocketRegistry registry, BackendTraceService trace, WebSocketLimits limits, ILogger<BackendWebSocketHost> logger)
    {
        _catalog = catalog;
        _runtimes = runtimes;
        _registry = registry;
        _trace = trace;
        Limits = limits;
        _logger = logger;
        _runtimes.RuntimeReleased += module => _registry.CloseModule(module, RestartCode);
    }

    public WebSocketLimits Limits { get; }

    public async Task<BackendWsOpenResult> OpenAsync(BackendRequest upgrade, CancellationToken ct)
    {
        var definition = _catalog.FindByHost(upgrade.Host);
        if (definition == null)
        {
            return Result(BackendWsAction.Forward, string.Empty, 0, null, null, 0, null);
        }

        var clock = Stopwatch.StartNew();
        var entry = _registry.Reserve(definition.Id, Limits.MaxConnectionsPerModule);
        if (entry == null)
        {
            var full = new BackendResponse(503, [["Content-Type", "text/plain; charset=utf-8"]], Encoding.UTF8.GetBytes("too many websocket connections"));
            return Respond(definition.Id, upgrade, full, null, clock.ElapsedMilliseconds);
        }

        var ws = new BackendWsExchange("open", entry.Id) { MaxSends = Limits.MaxSendsPerInvocation };
        var committed = false;
        try
        {
            var run = await Task.Run(() => _runtimes.InvokeWs(definition, upgrade, ws, null, generation =>
            {
                _registry.Commit(entry, generation, upgrade);
                committed = true;
            }), ct);
            if (committed)
            {
                _trace.Record(definition.Id, "ws-open", upgrade.Method, upgrade.Host, upgrade.Path, 101, clock.ElapsedMilliseconds, "conn " + entry.Id, upgrade.Session);
                _trace.Count(definition.Id, "emulated");
                _trace.CountWsOpen(definition.Id);
                _trace.CountWsFrames(definition.Id, ws.Sends.Count);
                return Result(BackendWsAction.Accept, definition.Id, entry.Id, null, ws.ToStep(null), clock.ElapsedMilliseconds, null, entry.Release.Task);
            }

            if (run.Response != null)
            {
                return Respond(definition.Id, upgrade, run.Response, null, clock.ElapsedMilliseconds);
            }

            _trace.Record(definition.Id, "forward", upgrade.Method, upgrade.Host, upgrade.Path, 0, clock.ElapsedMilliseconds, string.Empty, upgrade.Session);
            _trace.Count(definition.Id, "forward");
            return Result(BackendWsAction.Forward, definition.Id, 0, null, null, clock.ElapsedMilliseconds, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Backend module {Module} failed on websocket open {Path}: {Error}", definition.Id, upgrade.Path, ex.Message);
            _trace.Record(definition.Id, "error", upgrade.Method, upgrade.Host, upgrade.Path, 500, clock.ElapsedMilliseconds, ex.ToString(), upgrade.Session);
            _trace.Count(definition.Id, "error");
            var body = Encoding.UTF8.GetBytes("{\"error\":\"backend module error\",\"module\":\"" + definition.Id + "\"}");
            var response = new BackendResponse(500, [["Content-Type", "application/json; charset=utf-8"]], body);
            return Result(BackendWsAction.Respond, definition.Id, 0, response, null, clock.ElapsedMilliseconds, ex.Message);
        }
        finally
        {
            if (!committed)
            {
                _registry.Remove(entry.Id);
            }
        }
    }

    public async Task<BackendWsStep> MessageAsync(int connId, bool binary, byte[]? bytes, string? text, CancellationToken ct)
    {
        var entry = _registry.Find(connId);
        var definition = entry == null ? null : _catalog.Find(entry.Module);
        if (entry == null || definition is not { Claims: true })
        {
            return new BackendWsStep([], 1001, "going away", null);
        }

        var ws = new BackendWsExchange("message", connId) { Binary = binary, Bytes = bytes, Text = text, MaxSends = Limits.MaxSendsPerInvocation };
        try
        {
            var run = await Task.Run(() => _runtimes.InvokeWs(definition, entry.Request!, ws, entry.Generation, null), ct);
            if (run.Stale)
            {
                return new BackendWsStep([], RestartCode, RestartReason, null);
            }

            _trace.CountWsFrames(entry.Module, 1 + ws.Sends.Count);
            return ws.ToStep(null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Backend module {Module} failed on a websocket message of connection {Conn}: {Error}", entry.Module, connId, ex.Message);
            _trace.Record(entry.Module, "error", "WS", entry.Request!.Host, entry.Request.Path, 0, 0, "websocket message: " + ex, entry.Request.Session);
            _trace.CountWsFrames(entry.Module, 1 + ws.Sends.Count);
            return ws.ToStep(ex.Message);
        }
    }

    public async Task ClosedAsync(int connId, int code, string reason, bool clean, string note)
    {
        var entry = _registry.Remove(connId);
        if (entry?.Request == null)
        {
            return;
        }

        var request = entry.Request;
        var lived = (long)(DateTime.UtcNow - entry.OpenedUtc).TotalMilliseconds;
        _trace.Record(entry.Module, "ws-close", "WS", request.Host, request.Path, 0, lived, "conn " + connId + ", " + note, request.Session);

        var definition = _catalog.Find(entry.Module);
        if (definition == null || _runtimes.Generation(entry.Module) != entry.Generation)
        {
            return;
        }

        var ws = new BackendWsExchange("close", connId) { Code = code, Reason = reason, Clean = clean, MaxSends = 0 };
        try
        {
            await Task.Run(() => _runtimes.InvokeWs(definition, request, ws, entry.Generation, null));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backend module {Module} failed on the close of websocket connection {Conn}: {Error}", entry.Module, connId, ex.Message);
            _trace.Record(entry.Module, "error", "WS", request.Host, request.Path, 0, 0, "websocket close: " + ex, request.Session);
        }
    }

    private BackendWsOpenResult Respond(string module, BackendRequest upgrade, BackendResponse response, string? error, long ms)
    {
        _trace.Record(module, "respond", upgrade.Method, upgrade.Host, upgrade.Path, response.Status, ms, string.Empty, upgrade.Session);
        _trace.Count(module, "emulated");
        return Result(BackendWsAction.Respond, module, 0, response, null, ms, error);
    }

    private static BackendWsOpenResult Result(BackendWsAction action, string module, int connId, BackendResponse? response, BackendWsStep? initial, long ms, string? error, Task<int>? released = null)
    {
        return new BackendWsOpenResult(action, module, connId, response, initial ?? new BackendWsStep([], null, null, null), error, ms, released ?? Task.FromResult(0));
    }
}
