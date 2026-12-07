using SKYNET_server.Services.HostApi;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Host function <c>beLog</c>: a module log line goes to the backend trace and to the server log.</summary>
internal sealed class BackendLogApi : IBackendHostApi
{
    private const int MaxMessage = 8 * 1024;

    private readonly string _module;
    private readonly BackendTraceService _trace;
    private readonly ILogger _logger;

    public BackendLogApi(string module, BackendTraceService trace, ILogger logger)
    {
        _module = module;
        _trace = trace;
        _logger = logger;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beLog", Log);
    }

    private TsValue Log(TsValue[] args)
    {
        var level = BackendArgs.String(args, 0, "beLog.level");
        var message = BackendArgs.String(args, 1, "beLog.message");
        if (message.Length > MaxMessage)
        {
            message = message[..MaxMessage];
        }

        var logLevel = level switch
        {
            "warn" => LogLevel.Warning,
            "error" => LogLevel.Error,
            "info" => LogLevel.Information,
            _ => throw new InvalidOperationException("beLog.level must be info, warn or error"),
        };
        _logger.Log(logLevel, "Backend {Module}: {Message}", _module, message);
        _trace.Note(_module, "log:" + level, message);
        return TsValue.Void;
    }
}
