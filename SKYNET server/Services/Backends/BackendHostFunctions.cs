using SKYNET_server.Services.HostApi;
namespace SKYNET_server.Services.Backends;

/// <summary>The host function groups of one module runtime. <see cref="Names"/> is the registered list the declaration file must match.</summary>
internal static class BackendHostFunctions
{
    public static IBackendHostApi[] Create(string module, string fixturesFolder, BackendExchangeSlot exchange, BackendDocumentStore store, BackendTraceService trace, ILogger logger, BackendTicketSettings? tickets = null, Func<ulong, string?>? userNameOf = null)
    {
        return
        [
            new BackendExchangeApi(exchange),
            new BackendWebSocketApi(exchange),
            new BackendDataApi(),
            new BackendCryptoApi(),
            new BackendStorageApi(module, store),
            new BackendFixtureApi(fixturesFolder),
            new BackendLogApi(module, trace, logger),
            new BackendSteamTicketApi(tickets),
            new BackendSteamUserApi(userNameOf, tickets != null),
        ];
    }

    /// <summary>Every registered function name, in registration order.</summary>
    public static IReadOnlyList<string> Names { get; } = Create(string.Empty, string.Empty, new BackendExchangeSlot(), null!, null!, null!)
        .SelectMany(api => api.Functions()).Select(f => f.Name).ToList();
}
