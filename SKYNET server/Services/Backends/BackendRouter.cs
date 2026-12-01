using System.Diagnostics;
using System.Text;

namespace SKYNET_server.Services.Backends;

/// <summary>
/// Maps a claimed host to its module and runs it. The module either answers or does not (forward). A build error, an exception or a limit hit
/// is answered with a 500 and the host stays claimed: the request is never silently sent to the real server.
/// </summary>
public sealed class BackendRouter : IBackendRouter
{
    private readonly BackendCatalog _catalog;
    private readonly BackendRuntimeCache _runtimes;
    private readonly BackendTraceService _trace;
    private readonly ILogger<BackendRouter> _logger;

    public BackendRouter(BackendCatalog catalog, BackendRuntimeCache runtimes, BackendTraceService trace, IBackendWebSocketHost webSockets, ILogger<BackendRouter> logger)
    {
        WebSockets = webSockets;
        _catalog = catalog;
        _runtimes = runtimes;
        _trace = trace;
        _logger = logger;
    }

    public IBackendWebSocketHost WebSockets { get; }

    public bool Claims(string host) => _catalog.FindByHost(host) != null;

    public string? ModuleOf(string host) => _catalog.FindByHost(host)?.Id;

    public async Task<BackendDecision> HandleAsync(BackendRequest request, CancellationToken ct)
    {
        var definition = _catalog.FindByHost(request.Host);
        if (definition == null)
        {
            return new BackendDecision(BackendAction.Forward, string.Empty, null, null, 0);
        }

        var clock = Stopwatch.StartNew();
        try
        {
            var response = await Task.Run(() => _runtimes.Invoke(definition, request), ct);
            var decision = new BackendDecision(response == null ? BackendAction.Forward : BackendAction.Respond, definition.Id, response, null, clock.ElapsedMilliseconds);
            _trace.Record(definition.Id, response == null ? "forward" : "respond", request.Method, request.Host, request.Path, response?.Status ?? 0, decision.Ms, string.Empty, request.Session);
            _trace.Count(definition.Id, response == null ? "forward" : "emulated");
            return decision;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = ex.Message;
            _logger.LogError(ex, "Backend module {Module} failed on {Method} {Path}", definition.Id, request.Method, request.Path);
            _trace.Record(definition.Id, "error", request.Method, request.Host, request.Path, 500, clock.ElapsedMilliseconds, ex.ToString(), request.Session);
            _trace.Count(definition.Id, "error");
            var body = Encoding.UTF8.GetBytes("{\"error\":\"backend module error\",\"module\":\"" + definition.Id + "\"}");
            var response = new BackendResponse(500, [["Content-Type", "application/json; charset=utf-8"]], body);
            return new BackendDecision(BackendAction.Respond, definition.Id, response, error, clock.ElapsedMilliseconds);
        }
    }
}
