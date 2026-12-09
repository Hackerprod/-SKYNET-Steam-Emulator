using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.AspNetCore;
using SKYNET_server.Json;
using SKYNET_server.Models;
using SKYNET_server.Persistence;
using SKYNET_server.Services;
using SKYNET_server.Services.Backends;
using SKYNET_server.Services.Captures;
using SKYNET_server.Services.Diagnostics;
using SKYNET_server.Services.Localization;
using SKYNET_server.Services.Mcp;
using SKYNET_server.Services.Networking;
using SKYNET_server.Services.Updates;
using SKYNET_server.Services.Workshop;

// Everything outside a web request (background services, self-checks) keeps an English UI culture, whatever the Windows language is.
SkynetLocalization.PinDefaults();

// One-shot split migration: app.db/api-state.json/older feature DBs are copied
// into steam.db and dota.db, then archived so only the split stores remain live.
if (args.Contains("--migrate-db-split"))
{
    var migrationConfiguration = new ConfigurationBuilder()
        .AddJsonFile("appsettings.json", optional: true)
        .AddJsonFile("appsettings.Development.json", optional: true)
        .AddEnvironmentVariables()
        .AddCommandLine(args)
        .Build();
    var dataDir = DatabaseSplitMigrator.ResolveDataRoot(Directory.GetCurrentDirectory(), migrationConfiguration);
    DatabaseSplitMigrator.Migrate(dataDir, args.Contains("--force"), Console.WriteLine);
    Environment.ExitCode = 0;
    return;
}

// Self-check that a representative state survives a Save -> Load round-trip.
if (args.Contains("--verify-persistence"))
{
    Environment.ExitCode = PersistenceRoundTripCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check that TypeScript GC scripts load and answer representative Dota
// messages through the production script plugin and protobuf codec.
if (args.Contains("--verify-gc-ts"))
{
    Environment.ExitCode = GcScriptSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the Valve web API answers (player / team information) on a temporary dota.db, without starting the server.
if (args.Contains("--verify-webapi"))
{
    Environment.ExitCode = DotaWebApiSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check that Dota's item importer keeps equipable hero/global cosmetics
// while dropping tools, bundles, treasures, gems, and other non-loadout entries.
if (args.Contains("--verify-dota-cosmetics"))
{
    Environment.ExitCode = SteamApiStateService.RunDotaCosmeticParserSelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check that launcher-level presence never counts as a live game session
// for the Dota GC, and that the online / in_game levels transition correctly.
if (args.Contains("--verify-presence"))
{
    Environment.ExitCode = SteamApiStateService.RunPresenceSelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check for the ID rules: only the server creates IDs (accounts from 1000, highest + 1,
// per-type counters for game servers), and nothing a client sends creates a user.
if (args.Contains("--verify-identity"))
{
    Environment.ExitCode = SteamApiStateService.RunIdentitySelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check for the sockets relay: a frame addressed to a game server reaches the session that registered it, a session speaks only as its own game servers,
// close/reject frames carry an end reason.
if (args.Contains("--verify-p2p"))
{
    Environment.ExitCode = SteamApiStateService.RunP2PSelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check for the friend lists/events the server hands out: pending requests in both
// directions with an explicit relationship, one event per side, and the delete-user cleanup.
if (args.Contains("--verify-friends"))
{
    Environment.ExitCode = SteamApiStateService.RunFriendsSelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the net relay: CA and leaf certificates, TLS termination, HTTP recording (full bodies, raw flows),
// refusals, and the capture ingest/info logic, against in-process fake upstreams.
if (args.Contains("--verify-netrelay"))
{
    Environment.ExitCode = NetRelaySelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Recorded tooling run (not a check, not in CI): which old TLS versions the relay's handshake path accepts, with and without SNI.
if (args.Contains("--probe-relay-tls"))
{
    Environment.ExitCode = NetRelayTlsProbe.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the backend modules: host patterns, catalog, host functions, a sample module answering through the relay against a fake HTTPS upstream.
if (args.Contains("--verify-backends"))
{
    Environment.ExitCode = BackendSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the per-game compatibility table (Data/compat/games.json).
if (args.Contains("--verify-compat"))
{
    Environment.ExitCode = GameCompatSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the first-run setup wizard: detection, code and limits, rules, atomic apply, lock after completion.
if (args.Contains("--verify-setup"))
{
    Environment.ExitCode = SetupSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the hosted Workshop: schema step, import validator and packager (hostile fixtures, the real item folder when present),
// ownership/visibility rules and the steamcmd acquisition service with a fake runner, on temporary databases and folders.
if (args.Contains("--verify-workshop"))
{
    Environment.ExitCode = SteamApiStateService.RunWorkshopSelfCheck(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the game update feature: acf/steam.inf/app_info parsing, gates and refusals, phases and cancel, the shared steamcmd gate, admin pages.
if (args.Contains("--verify-updates"))
{
    Environment.ExitCode = GameUpdateSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the game content index and its client API: incremental index, exclusions, path rules, ranges, refreshing state, concurrency.
if (args.Contains("--verify-client-updates"))
{
    Environment.ExitCode = ContentSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Self-check of the per-coordinator switch: persistence, silent drop when disabled, lifecycle races, audit, admin gating.
if (args.Contains("--verify-gc-switch"))
{
    Environment.ExitCode = GcSwitchSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Export and import of Game Coordinator and backend module folders as zip: hostile zips, swap, rollback, recovery, races. See Services/Plugins.
if (args.Contains("--verify-plugins"))
{
    Environment.ExitCode = SKYNET_server.Services.Plugins.PluginSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Web UI language (en, es and drop-in packs): request localization, the resource strings and the script dictionary. See Services/Localization.
if (args.Contains("--verify-i18n-web"))
{
    Environment.ExitCode = I18nWebSelfCheck.Run(Console.WriteLine) ? 0 : 1;
    return;
}

// Template for a new web UI language: SKYNET server.exe --export-language-template <file.json> (see languages\README.md).
var exportIndex = Array.FindIndex(args, a => string.Equals(a, "--export-language-template", StringComparison.OrdinalIgnoreCase));
if (exportIndex >= 0)
{
    if (exportIndex + 1 >= args.Length) { Console.Error.WriteLine("Usage: --export-language-template <file.json>"); Environment.ExitCode = 2; return; }
    LanguagePacks.ExportTemplate(args[exportIndex + 1]);
    Console.WriteLine("Language template written to " + args[exportIndex + 1]);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Web UI languages are discovered here: English, the resource assemblies next to the exe and drop-in packs in <exe>\languages or <content root>\languages.
LanguagePacks.Initialize(extraPackDirectories: new[] { Path.Combine(builder.Environment.ContentRootPath, LanguagePacks.FolderName) }, log: Console.WriteLine);
builder.Services.AddSkynetLocalization();
builder.Services.AddRazorPages()
    .AddJsonOptions(options => SkynetJsonSerializerOptions.AddCompatibilityConverters(options.JsonSerializerOptions));
builder.Services.ConfigureHttpJsonOptions(options =>
    SkynetJsonSerializerOptions.AddCompatibilityConverters(options.SerializerOptions));
builder.Services.AddSingleton<GameCoordinatorTraceService>();
builder.Services.AddSingleton<GameCoordinatorProtoCodec>();
builder.Services.AddSingleton<GameCoordinatorMessageDecoder>();
builder.Services.AddSingleton<GameServerSettingsService>();
builder.Services.AddSingleton<GameCatalogService>();
builder.Services.AddSingleton(sp => new GameCompatTable(GameCompatTable.ResolveDataRoot(builder.Environment.ContentRootPath)));
builder.Services.AddSingleton<GameAchievementCatalogService>();
builder.Services.AddSingleton<GameStatCatalogService>();
builder.Services.AddSingleton<GameInventoryCatalogService>();
builder.Services.AddSingleton<EncryptedAppTicketKeyStore>();
builder.Services.AddSingleton(sp =>
{
    var catalog = sp.GetRequiredService<BackendCatalog>();
    return new EncryptedAppTicketService(sp.GetRequiredService<EncryptedAppTicketKeyStore>(), appId => catalog.ForApp(appId).Any(d => d.EncryptedAppTickets));
});
builder.Services.AddSingleton<DotaDedicatedServerSupervisor>();
builder.Services.AddSingleton<DotaDB>();
builder.Services.AddSingleton<DedicatedServerService>();
builder.Services.AddSingleton<GameCoordinatorSwitchService>();
builder.Services.AddSingleton<AdminAuditService>();
builder.Services.AddSingleton<GcCatalogService>();
builder.Services.AddSingleton<GameCoordinatorScriptPlugin>();
builder.Services.AddSingleton<IGameCoordinatorPlugin>(sp => sp.GetRequiredService<GameCoordinatorScriptPlugin>());
builder.Services.AddSingleton<GameCoordinatorPluginRegistry>();
builder.Services.AddSingleton<SdrCertificateService>();
builder.Services.AddSingleton<SKYNET_server.Services.Networking.SdrRelayConfigService>();

// Read-only diagnostic MCP server (discussion #36): thin wrappers over the
// state services above, gated by the same admin token as /api/admin/*.
builder.Services.AddSingleton<InMemoryLogBufferProvider>();
builder.Logging.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(sp => sp.GetRequiredService<InMemoryLogBufferProvider>());
builder.Services.AddMcpServer()
    .WithHttpTransport()
    .WithTools<SkynetDiagnosticsMcpTools>();
var dataRoot = DatabaseSplitMigrator.ResolveDataRoot(builder.Environment.ContentRootPath, builder.Configuration);
builder.Services.AddPooledDbContextFactory<SteamDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataRoot, "steam.db")}"));
builder.Services.AddPooledDbContextFactory<DotaDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataRoot, "dota.db")}"));
builder.Services.AddPooledDbContextFactory<BackendsDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataRoot, "backends.db")}"));
builder.Services.AddSingleton(sp => new BackendCatalog(BackendCatalog.ResolveRoot(builder.Environment.ContentRootPath), sp.GetRequiredService<ILogger<BackendCatalog>>()));
builder.Services.AddSingleton(sp => new SKYNET_server.Services.Plugins.PluginPackager(dataRoot, sp.GetRequiredService<ILogger<SKYNET_server.Services.Plugins.PluginPackager>>())
    .AddKind(new SKYNET_server.Services.Plugins.GcPluginKind(GameCoordinatorAppCatalog.ResolveRoot(builder.Environment.ContentRootPath), sp.GetRequiredService<GameCoordinatorSwitchService>()))
    .AddKind(new SKYNET_server.Services.Plugins.BackendPluginKind(sp.GetRequiredService<BackendCatalog>())));
builder.Services.AddSingleton<BackendTicketKeyProvisioner>();
builder.Services.AddSingleton<BackendTraceService>();
builder.Services.AddSingleton<BackendDocumentStore>();
builder.Services.AddSingleton<BackendRuntimeCache>();
builder.Services.AddSingleton(new WebSocketLimits());
builder.Services.AddSingleton<BackendWebSocketRegistry>();
builder.Services.AddSingleton<IBackendWebSocketHost, BackendWebSocketHost>();
builder.Services.AddSingleton<IBackendRouter, BackendRouter>();
builder.Services.AddSingleton<SteamApiStateService>();
builder.Services.AddSingleton(sp => new SetupGate(dataRoot, sp.GetRequiredService<ILogger<SetupGate>>()));
builder.Services.AddSingleton(new WorkshopStorage(dataRoot));
builder.Services.AddSingleton(sp => new WorkshopImportService(
    sp.GetRequiredService<IDbContextFactory<SteamDbContext>>(),
    sp.GetRequiredService<WorkshopStorage>(),
    () => sp.GetRequiredService<SteamApiStateService>().EnsureWorkshopPseudoOwner(),
    WorkshopLimits.FromConfiguration(builder.Configuration),
    sp.GetRequiredService<ILogger<WorkshopImportService>>()));
static SteamCmdLocator LocatorOf(IServiceProvider sp)
{
    sp.GetRequiredService<SteamCmdProvisioner>(); // creating it attaches it to the locator
    return sp.GetRequiredService<SteamCmdLocator>();
}

builder.Services.AddSingleton<SteamCmdGate>();
builder.Services.AddSingleton(new SteamCmdLocator(builder.Configuration.GetValue<string>("Workshop:SteamCmdPath"), Path.Combine(dataRoot, "steamcmd"), Path.Combine(dataRoot, "steamcmd-path.json")));
builder.Services.AddSingleton(sp => new SteamCmdProvisioner(
    sp.GetRequiredService<SteamCmdLocator>(), new WorkshopProcessRunner(), sp.GetRequiredService<SteamCmdGate>(),
    logger: sp.GetRequiredService<ILogger<SteamCmdProvisioner>>(), stopping: sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
builder.Services.AddSingleton(sp => new SteamCmdService(
    sp.GetRequiredService<WorkshopImportService>(),
    SteamCmdOptions.FromConfiguration(builder.Configuration, LocatorOf(sp)),
    new WorkshopProcessRunner(),
    sp.GetRequiredService<ILogger<SteamCmdService>>(),
    sp.GetRequiredService<SteamCmdGate>()));
builder.Services.AddSingleton<ContentGate>();
builder.Services.AddSingleton(sp => new GameUpdateService(
    GameUpdateOptions.FromConfiguration(builder.Configuration, LocatorOf(sp)),
    new WorkshopProcessRunner(),
    sp.GetRequiredService<SteamCmdGate>(),
    new GameUpdateStore(dataRoot),
    new WindowsGameProcessProbe(),
    () => sp.GetRequiredService<SteamApiStateService>().GetConfiguredDotaPath(),
    () => sp.GetRequiredService<DotaDedicatedServerSupervisor>().CountLive(),
    () => { var r = sp.GetRequiredService<SteamApiStateService>().RefreshDotaClientVersionFromSteamInf(); return r.Success ? r.ClientVersion : (uint?)null; },
    (actor, action, target, detail) => sp.GetRequiredService<AdminAuditService>().Record(actor, action, target, detail),
    logger: sp.GetRequiredService<ILogger<GameUpdateService>>(),
    stopping: sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping,
    refreshCatalog: () => sp.GetRequiredService<SteamApiStateService>().ImportDotaCosmeticsAfterUpdate())
{
    ContentGate = sp.GetRequiredService<ContentGate>()
});
builder.Services.AddSingleton(sp => new ContentService(
    dataRoot,
    new ContentOptions(),
    sp.GetRequiredService<ContentGate>(),
    sp.GetRequiredService<GameUpdateService>(),
    new WindowsGameProcessProbe(),
    () => sp.GetRequiredService<DotaDedicatedServerSupervisor>().CountLive(),
    appId =>
    {
        var snapshot = sp.GetRequiredService<GameUpdateService>().GetSnapshot(appId);
        return (snapshot.InstalledUsed.ToString(System.Globalization.CultureInfo.InvariantCulture), snapshot.SteamInfVersion, snapshot.SteamInfDate);
    },
    (actor, action, target, detail) => sp.GetRequiredService<AdminAuditService>().Record(actor, action, target, detail),
    logger: sp.GetRequiredService<ILogger<ContentService>>(),
    stopping: sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
builder.Services.AddSingleton<WorkshopMetadataClient>();
builder.Services.AddSingleton<WorkshopRateLimiter>();
builder.Services.AddSingleton(sp => new WorkshopAdminService(
    sp.GetRequiredService<IDbContextFactory<SteamDbContext>>(),
    sp.GetRequiredService<WorkshopImportService>(),
    sp.GetRequiredService<SteamCmdService>(),
    sp.GetRequiredService<WorkshopMetadataClient>(),
    sp.GetRequiredService<ILogger<WorkshopAdminService>>(),
    sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping,
    WorkshopSuggestions.FromConfiguration(builder.Configuration)));
builder.Services.AddHostedService<DiscoveryService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DotaDedicatedServerSupervisor>());
builder.Services.AddHostedService<GameCoordinatorTickService>();
builder.Services.AddHostedService<PresenceSweepService>();
builder.Services.AddHostedService<SKYNET_server.Services.Networking.SdrRelayService>();
builder.Services.AddSingleton(new CaptureStore(Path.Combine(dataRoot, "Captures")));
builder.Services.AddSingleton(_ => new NetRelayCa(Path.Combine(dataRoot, "NetRelay")));
builder.Services.AddSingleton<NetRelayRecorder>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.CaptureIndexes>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.GcCaptureDecoder>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.FlowCaptureSource>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.GcCaptureSource>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.NetCaptureSource>();
builder.Services.AddSingleton<SKYNET_server.Services.Captures.CaptureBrowser>();
builder.Services.AddSingleton<NetRelayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NetRelayService>());

var app = builder.Build();

app.MapMcp("/mcp");

// Prepare split SQLite stores before any facade touches them. app.db and older
// per-feature DBs are migration inputs only and are archived on successful copy.
{
    Directory.CreateDirectory(dataRoot);
    DatabaseSplitMigrator.Migrate(dataRoot, force: false, m => app.Logger.LogInformation("{MigrationMessage}", m));
    app.Services.GetRequiredService<SKYNET_server.Services.Networking.SdrRelayConfigService>().Generate();

    using var steam = app.Services.GetRequiredService<IDbContextFactory<SteamDbContext>>().CreateDbContext();
    using var dota = app.Services.GetRequiredService<IDbContextFactory<DotaDbContext>>().CreateDbContext();
    steam.Database.EnsureCreated();
    dota.Database.EnsureCreated();
    DatabaseSchemaMaintenance.EnsureCurrent(steam, dota);
    using var backendsDb = app.Services.GetRequiredService<IDbContextFactory<BackendsDbContext>>().CreateDbContext();
    backendsDb.Database.EnsureCreated();
    DatabaseSchemaMaintenance.EnsureBackendsCurrent(backendsDb);
    backendsDb.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    steam.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    dota.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
}

// Backend modules with encryptedAppTickets get their ticket key now, so the first ticket request already succeeds.
app.Services.GetRequiredService<BackendTicketKeyProvisioner>().EnsureAll();

app.Services.GetRequiredService<WorkshopStorage>().CleanupStaleWorkAreas();
// An import or rollback that was cut short (crash, power loss) is repaired before the first request; abandoned staging is removed.
app.Services.GetRequiredService<SKYNET_server.Services.Plugins.PluginPackager>().Recover();
{
    var contentService = app.Services.GetRequiredService<ContentService>();
    app.Services.GetRequiredService<GameUpdateService>().UpdateFinished = contentService.OnUpdateFinished;
    // A copy updated while the server was off (the Steam client does it) leaves the published index older than the game: regenerate it once, in the background.
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() =>
    {
        try { contentService.ReindexIfOutOfDate(570, new AdminActor(string.Empty, 0)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { app.Logger.LogWarning("start-up index check failed: {Type}", ex.GetType().Name); }
    }));
}
_ = app.Services.GetRequiredService<DotaDB>();
_ = app.Services.GetRequiredService<DedicatedServerService>();

// First-run setup: the gate starts NOT pending and becomes pending only here, once the state is loaded and no administrator exists.
// Any failure while evaluating leaves it not pending, so an existing install is never locked behind the wizard by a fault.
var setupGate = app.Services.GetRequiredService<SetupGate>();
app.Logger.LogInformation("Data root: {DataRoot}", dataRoot);
{
    var stateService = app.Services.GetRequiredService<SteamApiStateService>();
    stateService.AttachSetupGate(setupGate);
    setupGate.Evaluate(stateService.HasAdminAccount);
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
        .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses ?? (ICollection<string>)Array.Empty<string>();
    setupGate.Announce(addresses, GameServerSettingsService.GetHostIPv4Addresses());
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    // Flush any pending in-memory changes, then checkpoint so a later force-kill
    // never leaves a large -wal sidecar behind.
    try { app.Services.GetRequiredService<SteamApiStateService>().FlushStateToDatabase(); }
    catch { /* best effort */ }

    try
    {
        using var steam = app.Services.GetRequiredService<IDbContextFactory<SteamDbContext>>().CreateDbContext();
        using var dota = app.Services.GetRequiredService<IDbContextFactory<DotaDbContext>>().CreateDbContext();
        steam.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
        dota.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
        using var backendsDb = app.Services.GetRequiredService<IDbContextFactory<BackendsDbContext>>().CreateDbContext();
        backendsDb.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
    }
    catch
    {
        // Best effort: a failed checkpoint is recovered automatically on next open.
    }
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        // Assets are referenced with asp-append-version="true", which appends a
        // content hash (?v=...) to every URL. A rebuilt file gets a new URL, so we
        // can cache the current URL aggressively without risking stale assets.
        var headers = ctx.Context.Response.GetTypedHeaders();
        if (ctx.Context.Request.Query.ContainsKey("v"))
        {
            headers.CacheControl = new Microsoft.Net.Http.Headers.CacheControlHeaderValue
            {
                Public = true,
                MaxAge = TimeSpan.FromDays(365),
                Extensions = { new Microsoft.Net.Http.Headers.NameValueHeaderValue("immutable") }
            };
        }
        else
        {
            // Un-versioned requests (e.g. direct hits): cache briefly but revalidate.
            headers.CacheControl = new Microsoft.Net.Http.Headers.CacheControlHeaderValue
            {
                Public = true,
                MaxAge = TimeSpan.FromHours(1),
                MustRevalidate = true
            };
        }
    }
});

// While the first-run setup is pending only the wizard, the API and MCP (both need a session no one has yet) and the error page are
// reachable; everything else goes to /setup. Once an administrator exists the wizard is gone: its page redirects to "/", everything else under /setup is 404.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    var isSetup = IsPathUnder(path, "/setup");
    if (!setupGate.Pending)
    {
        if (isSetup)
        {
            // A navigation to the wizard page itself goes to the home page; the wizard's handlers and everything below it do not exist.
            var isPage = path.TrimEnd('/').Equals("/setup", StringComparison.OrdinalIgnoreCase) && !context.Request.Query.ContainsKey("handler");
            if (isPage && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            {
                context.Response.Redirect("/");
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next();
        return;
    }

    if (isSetup)
    {
        // The wizard's forms are tiny: a larger body is refused with 413 instead of surfacing as an unhandled server error.
        const long MaxSetupBody = 16 * 1024;
        if (context.Request.ContentLength > MaxSetupBody)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        var sizeLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeLimit is { IsReadOnly: false })
        {
            sizeLimit.MaxRequestBodySize = MaxSetupBody;
        }

        try
        {
            await next();
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        }

        return;
    }

    if (isSetup || IsPathUnder(path, "/api") || IsPathUnder(path, "/mcp") || IsPathUnder(path, "/Error") || IsPathUnder(path, SkynetLocalization.LangPath))
    {
        await next();
        return;
    }

    if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.Redirect("/setup");
        return;
    }

    context.Response.StatusCode = StatusCodes.Status404NotFound;
});

static bool IsPathUnder(string path, string prefix) =>
    path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (path.Length == prefix.Length || path[prefix.Length] == '/');

app.UseSkynetLocalization();
app.UseRouting();
app.UseAuthorization();

var api = app.MapGroup("/api");

api.MapGet("/netrelay/info", (NetRelayService relay, NetRelayCa ca) => Results.Json(new Dictionary<string, object?>
{
    ["listening"] = relay.Listening,
    ["port"] = relay.Port,
    ["caThumbprint"] = ca.Thumbprint,
    ["caSubject"] = NetRelayCa.Subject,
}));

api.MapGet("/backends/for-app/{appId}", (uint appId, BackendCatalog catalog) => Results.Json(new Dictionary<string, object?>
{
    ["appId"] = appId,
    ["modules"] = catalog.ForApp(appId).Select(d => new Dictionary<string, object?> { ["id"] = d.Id, ["name"] = d.Name, ["hosts"] = d.Hosts }).ToList(),
}));

// Launcher hints for a game (no login, like backends/for-app): {} when the game has none.
api.MapGet("/games/{appId}/compat", (uint appId, GameCompatTable compat) => Results.Json(compat.Get(appId)));

api.MapBackendAdmin();

api.MapGet("/netrelay/ca", (NetRelayCa ca) => Results.File(ca.CaDer, "application/x-x509-ca-cert", "skynet-net-relay-ca.cer"));

api.MapPost("/captures/{session}/{file}", async (HttpRequest request, string session, string file, CaptureStore captures) =>
{
    if (request.ContentLength > CaptureStore.MaxIngestBytes)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    using var body = new MemoryStream();
    var buffer = new byte[64 * 1024];
    int read;
    while ((read = await request.Body.ReadAsync(buffer)) > 0)
    {
        if (body.Length + read > CaptureStore.MaxIngestBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        body.Write(buffer, 0, read);
    }

    var status = captures.Ingest(session, file, body.GetBuffer().AsSpan(0, (int)body.Length));
    return status == StatusCodes.Status204NoContent ? Results.NoContent() : Results.StatusCode(status);
});

api.MapGet("/captures/{session}/info", (string session, CaptureStore captures) =>
    CaptureStore.IsValidSession(session) ? Results.Json(captures.Info(session)) : Results.BadRequest());

api.MapGet("/captures", (CaptureStore captures) => Results.Json(captures.List()));
api.MapCaptureBrowser();
api.MapFileExplorer();

api.MapPost("/auth/steam/session", (HttpRequest request, ApiSessionRequest payload, SteamApiStateService state) =>
{
    var session = state.StartSession(payload, SteamApiStateService.GetClientIp(request), out var failure);
    if (session != null)
    {
        return Results.Ok(session);
    }

    return failure switch
    {
        SessionFailure.IdentityInUse => Results.Conflict(new { error = "Another client instance is already using this identity." }),
        SessionFailure.UnknownIdentity => Results.Json(new { error = "Unknown user. Register the account on the server first." }, statusCode: StatusCodes.Status401Unauthorized),
        _ => Results.Unauthorized()
    };
});

// plan-A20: thin bearer-token wrappers of the real LoginWeb/RegisterWeb/LogoutWeb (SteamApiStateService.Web.cs), reused as-is and
// unmodified; the Razor Pages (Login.cshtml/Register.cshtml/Logout.cshtml) and their cookie never change and keep working. No
// antiforgery/CORS needed here: no cookie is minted by this path (the token travels in the JSON body, same Bearer convention as
// every other /api/* route) and no CORS is configured anywhere in this app, so a cross-origin POST cannot reach these at all.
api.MapPost("/auth/web/login", (HttpRequest request, ApiWebLoginRequest payload, SteamApiStateService state) =>
{
    var result = state.LoginWeb(payload.Username, payload.Password, payload.RememberMe, SteamApiStateService.GetClientIp(request));
    return result == null
        ? Results.Json(new { reason = "invalid_credentials" }, statusCode: StatusCodes.Status401Unauthorized)
        : Results.Ok(result);
});

api.MapPost("/auth/web/register", (HttpRequest request, ApiWebRegisterRequest payload, SteamApiStateService state) =>
{
    // Mirrors RegisterModel.OnPost's own pre-check, in front of the untouched RegisterWeb.
    if (!string.Equals(payload.Password, payload.ConfirmPassword, StringComparison.Ordinal))
    {
        return Results.Json(new { reason = "passwords_differ" }, statusCode: StatusCodes.Status400BadRequest);
    }

    // RegisterWeb returns a bare null for three distinct internal causes (setup wizard pending, empty username/password,
    // username already taken); collapsed here to one generic code, exactly matching the real page's own non-disclosure
    // behavior (plan-A20 §4, B29-confirmed) - never "username_taken" or any other distinguishing reason.
    var result = state.RegisterWeb(payload.Username, payload.Password, SteamApiStateService.GetClientIp(request));
    return result == null
        ? Results.Json(new { reason = "registration_failed" }, statusCode: StatusCodes.Status400BadRequest)
        : Results.Ok(result);
});

api.MapPost("/auth/web/logout", (HttpRequest request, SteamApiStateService state) =>
{
    state.LogoutWeb(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return Results.Ok();
});

api.MapGet("/users/me", (HttpRequest request, SteamApiStateService state) =>
{
    var user = state.GetSelf(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return user == null ? Results.Unauthorized() : Results.Ok(user);
});

api.MapPost("/presence/offline", (HttpRequest request, SteamApiStateService state) =>
{
    return state.MarkSelfOffline(SteamApiStateService.GetBearerToken(request) ?? string.Empty)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapGet("/users/{steamId}", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    var user = state.GetUser(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId);
    return user == null ? Results.NotFound() : Results.Ok(user);
});

api.MapGet("/friends", (HttpRequest request, SteamApiStateService state) =>
{
    var friends = state.GetFriends(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return friends == null ? Results.Unauthorized() : Results.Ok(friends);
});

api.MapGet("/users", (HttpRequest request, SteamApiStateService state) =>
{
    var users = state.GetWebUsersWithRelationships(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return users.Count == 0 ? Results.Ok(users) : Results.Ok(users);
});

api.MapGet("/friends/requests/incoming", (HttpRequest request, SteamApiStateService state) =>
{
    return Results.Ok(state.GetIncomingFriendRequests(SteamApiStateService.GetBearerToken(request) ?? string.Empty));
});

api.MapGet("/friends/requests/outgoing", (HttpRequest request, SteamApiStateService state) =>
{
    return Results.Ok(state.GetOutgoingFriendRequests(SteamApiStateService.GetBearerToken(request) ?? string.Empty));
});

api.MapPost("/friends/request", (HttpRequest request, ApiFriendActionRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var ok = payload.SteamId != 0
        ? state.SendFriendRequest(token, payload.SteamId)
        : state.SendFriendRequest(token, payload.Identifier);
    return ok ? Results.Ok() : Results.BadRequest();
});

api.MapPost("/friends/{steamId}/accept", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    return state.AcceptFriendRequestFrom(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/friends/requests/{requestId}/accept", (HttpRequest request, string requestId, SteamApiStateService state) =>
{
    return state.AcceptFriendRequest(SteamApiStateService.GetBearerToken(request) ?? string.Empty, requestId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/friends/requests/{requestId}/decline", (HttpRequest request, string requestId, SteamApiStateService state) =>
{
    return state.DeclineFriendRequest(SteamApiStateService.GetBearerToken(request) ?? string.Empty, requestId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/friends/requests/{requestId}/cancel", (HttpRequest request, string requestId, SteamApiStateService state) =>
{
    return state.CancelFriendRequest(SteamApiStateService.GetBearerToken(request) ?? string.Empty, requestId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/friends/{steamId}/remove", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    return state.RemoveFriendOrRequest(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapMethods("/users/me/persona", new[] { "PATCH" }, (HttpRequest request, ApiPersonaUpdate update, SteamApiStateService state) =>
{
    var user = state.UpdatePersona(SteamApiStateService.GetBearerToken(request) ?? string.Empty, update.PersonaName);
    return user == null ? Results.Unauthorized() : Results.Ok(user);
});

api.MapPut("/presence", (HttpRequest request, ApiPresenceUpdate update, SteamApiStateService state) =>
{
    return state.SetPresence(SteamApiStateService.GetBearerToken(request) ?? string.Empty, update.Key, update.Value)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapPut("/presence/game-server", (HttpRequest request, ApiGameServerPresenceUpdate update, SteamApiStateService state) =>
{
    return state.SetAdvertisedGameServer(SteamApiStateService.GetBearerToken(request) ?? string.Empty, update)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapGet("/users/{steamId}/avatar", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    var avatar = state.GetAvatar(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId);
    request.HttpContext.Response.Headers.CacheControl = "no-cache, must-revalidate";
    request.HttpContext.Response.Headers.ETag = $"\"{avatar.ETag}\"";
    request.HttpContext.Response.Headers["X-SKYNET-Avatar-SteamId"] = avatar.SteamId.ToString();
    request.HttpContext.Response.Headers["X-SKYNET-Avatar-Default"] = avatar.IsDefault ? "true" : "false";
    return Results.File(avatar.Content, "image/png");
});

api.MapPut("/users/me/avatar", (HttpRequest request, ApiAvatarUpdate payload, SteamApiStateService state) =>
{
    return state.PutSelfAvatar(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload)
        ? Results.Ok()
        : Results.BadRequest();
});

app.MapGet("/Images/AvatarCache/{accountId}.jpg", (HttpRequest request, uint accountId, SteamApiStateService state) =>
{
    var avatar = state.GetAvatarByAccountId(accountId);
    request.HttpContext.Response.Headers.CacheControl = "no-cache, must-revalidate";
    request.HttpContext.Response.Headers.ETag = $"\"{avatar.ETag}\"";
    request.HttpContext.Response.Headers["X-SKYNET-Avatar-SteamId"] = avatar.SteamId.ToString();
    request.HttpContext.Response.Headers["X-SKYNET-Avatar-Default"] = avatar.IsDefault ? "true" : "false";
    return Results.File(avatar.Content, "image/png");
});

api.MapGet("/stats/me", (HttpRequest request, SteamApiStateService state) =>
{
    var stats = state.GetStats(SteamApiStateService.GetBearerToken(request) ?? string.Empty, 0, true);
    return stats == null ? Results.Unauthorized() : Results.Ok(stats);
});

api.MapGet("/stats/users/{steamId}", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    var stats = state.GetStats(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId, false);
    return stats == null ? Results.NotFound() : Results.Ok(stats);
});

api.MapPut("/stats/me", (HttpRequest request, ApiStoreStatsRequest payload, SteamApiStateService state) =>
{
    return state.StoreStats(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapGet("/inventory/definitions", (HttpRequest request, uint appId, GameInventoryCatalogService catalog, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    return state.IsValidToken(token) ? Results.Ok(catalog.Get(appId)) : Results.Unauthorized();
});
api.MapGet("/inventory/items", (HttpRequest request, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var items = state.GetAllItems(token);
    return state.IsValidToken(token) ? Results.Ok(state.GetInventoryOperationResult(token, items)) : Results.Unauthorized();
});
api.MapPost("/inventory/items/by-id", (HttpRequest request, ApiInventoryItemsRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var items = state.GetItemsByID(token, payload.ItemIds?.ToArray() ?? Array.Empty<ulong>());
    return state.IsValidToken(token) ? Results.Ok(state.GetInventoryOperationResult(token, items)) : Results.Unauthorized();
});
api.MapPost("/inventory/generate", (HttpRequest request, ApiInventoryGenerateRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsWebAdmin(token)) return Results.Unauthorized();
    var items = state.GenerateItems(token, payload.DefIds?.ToArray() ?? Array.Empty<int>(),
        payload.Quantities is { Count: > 0 } ? payload.Quantities.ToArray() : null);
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/purchase", (HttpRequest request, ApiInventoryGenerateRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var items = state.GenerateItems(token, payload.DefIds?.ToArray() ?? Array.Empty<int>(),
        payload.Quantities is { Count: > 0 } ? payload.Quantities.ToArray() : null);
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/drop", (HttpRequest request, int dropListDefinition, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var items = state.TriggerItemDrop(token, dropListDefinition);
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/promo", (HttpRequest request, ApiInventoryPromoRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var items = payload.DefIds != null
        ? state.AddPromoItems(token, payload.DefIds.ToArray())
        : state.AddPromoItem(token, payload.DefId);
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/consume", (HttpRequest request, ApiInventoryConsumeRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var success = state.ConsumeItem(token, payload.ItemId, payload.Quantity);
    var items = success ? state.GetInactiveInventoryItems(token, new[] { payload.ItemId }) : new List<ApiInventoryItem>();
    var result = state.GetInventoryOperationResult(token, items);
    if (result != null) result.Success = success;
    return Results.Ok(result);
});
api.MapPost("/inventory/transfer", (HttpRequest request, ApiInventoryTransferRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var items = state.TransferItem(token, payload.SourceItemId, payload.Quantity, payload.DestinationItemId);
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/exchange", (HttpRequest request, ApiInventoryExchangeRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token)) return Results.Unauthorized();
    var items = state.ExchangeItem(token, payload.ItemsToConsume?.ToArray() ?? Array.Empty<ulong>(), payload.QuantitiesToConsume?.ToArray() ?? Array.Empty<uint>(), payload.DefIdsToGenerate?.ToArray() ?? Array.Empty<int>(), payload.QuantitiesToGenerate?.ToArray() ?? Array.Empty<uint>());
    return items == null ? Results.BadRequest() : Results.Ok(state.GetInventoryOperationResult(token, items));
});
api.MapPost("/inventory/serialize", (HttpRequest request, ApiInventoryItemsRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var result = state.SerializeInventoryResult(token, payload.ItemIds?.ToArray() ?? Array.Empty<ulong>());
    return result == null ? Results.BadRequest() : Results.Ok(result);
});
api.MapPost("/inventory/deserialize", (HttpRequest request, ApiInventoryDeserializeRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var result = state.DeserializeInventoryResult(token, payload.BlobBase64);
    return result == null ? Results.BadRequest() : Results.Ok(result);
});

api.MapGet("/workshop/subscriptions", (HttpRequest request, SteamApiStateService state) =>
{
    var result = state.GetWorkshopSubscriptions(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return result == null ? Results.Unauthorized() : Results.Ok(result);
});

api.MapGet("/workshop/items/{publishedFileId}", (
    HttpRequest request,
    ulong publishedFileId,
    SteamApiStateService state) =>
{
    var result = state.GetWorkshopItemForClient(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        publishedFileId);
    return result == null ? Results.NotFound() : Results.Ok(result);
});

WorkshopClientApi.Map(api, app);
ContentClientApi.Map(api);

api.MapPut("/workshop/items/{publishedFileId}", (
    HttpRequest request,
    ulong publishedFileId,
    ApiWorkshopItem payload,
    SteamApiStateService state) =>
{
    var result = state.PutWorkshopItem(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        publishedFileId,
        payload);
    return result == null ? Results.BadRequest() : Results.Ok(result);
});

api.MapPost("/workshop/items/{publishedFileId}/subscribe", (
    HttpRequest request,
    ulong publishedFileId,
    SteamApiStateService state) =>
{
    var result = state.SubscribeWorkshopItem(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        publishedFileId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

api.MapDelete("/workshop/items/{publishedFileId}/subscription", (
    HttpRequest request,
    ulong publishedFileId,
    SteamApiStateService state) =>
{
    var result = state.UnsubscribeWorkshopItem(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        publishedFileId);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

api.MapPost("/leaderboards", (HttpRequest request, ApiLeaderboardFindRequest payload, SteamApiStateService state) =>
{
    var result = state.FindOrCreateLeaderboard(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        payload);
    return result == null ? Results.BadRequest() : Results.Ok(result);
});

api.MapGet("/leaderboards/{leaderboardId}", (HttpRequest request, ulong leaderboardId, SteamApiStateService state) =>
{
    var result = state.GetLeaderboard(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        leaderboardId);
    return result == null ? Results.NotFound() : Results.Ok(result);
});

api.MapPost("/leaderboards/{leaderboardId}/entries", (
    HttpRequest request,
    ulong leaderboardId,
    ApiLeaderboardEntriesRequest payload,
    SteamApiStateService state) =>
{
    var result = state.QueryLeaderboardEntries(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        leaderboardId,
        payload);
    return result == null ? Results.BadRequest() : Results.Ok(result);
});

api.MapPut("/leaderboards/{leaderboardId}/score", (
    HttpRequest request,
    ulong leaderboardId,
    ApiLeaderboardScoreUploadRequest payload,
    SteamApiStateService state) =>
{
    var result = state.UploadLeaderboardScore(
        SteamApiStateService.GetBearerToken(request) ?? string.Empty,
        leaderboardId,
        payload);
    return result == null ? Results.BadRequest() : Results.Ok(result);
});

api.MapGet("/events", (HttpRequest request, string? since, int? waitMs, SteamApiStateService state) =>
{
    return Results.Ok(state.PollEvents(SteamApiStateService.GetBearerToken(request) ?? string.Empty, since, waitMs ?? 0));
});

api.MapPost("/lobbies/query", (HttpRequest request, ApiLobbyQueryRequest payload, SteamApiStateService state) =>
{
    var result = state.QueryLobbies(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload);
    return result == null ? Results.Unauthorized() : Results.Ok(result);
});

api.MapPost("/lobbies", (HttpRequest request, ApiCreateLobbyRequest payload, SteamApiStateService state) =>
{
    var lobby = state.CreateLobby(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload);
    return lobby == null ? Results.BadRequest() : Results.Ok(lobby);
});

api.MapGet("/lobbies/{lobbyId}", (HttpRequest request, ulong lobbyId, SteamApiStateService state) =>
{
    var lobby = state.GetLobby(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId);
    return lobby == null ? Results.NotFound() : Results.Ok(lobby);
});

api.MapPost("/lobbies/{lobbyId}/join", (HttpRequest request, ulong lobbyId, SteamApiStateService state) =>
{
    var lobby = state.JoinLobby(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId);
    return lobby == null ? Results.BadRequest() : Results.Ok(lobby);
});

api.MapGet("/apps/{appId}", (uint appId, GameCatalogService catalog) =>
    Results.Ok(catalog.Get(appId)));

api.MapPost("/lobbies/{lobbyId}/invites", (HttpRequest request, ulong lobbyId, ApiLobbyInviteRequest payload, SteamApiStateService state) =>
{
    return state.InviteUserToLobby(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload.InviteeSteamId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/game-invites", (HttpRequest request, ApiGameInviteRequest payload, SteamApiStateService state) =>
{
    return state.InviteUserToGame(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload.InviteeSteamId, payload.ConnectString)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/lobbies/{lobbyId}/leave", (HttpRequest request, ulong lobbyId, SteamApiStateService state) =>
{
    return state.LeaveLobby(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPut("/lobbies/{lobbyId}/data", (HttpRequest request, ulong lobbyId, ApiLobbyDataUpdateRequest payload, SteamApiStateService state) =>
{
    return state.UpdateLobbyData(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload.Key, payload.Value)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/lobbies/{lobbyId}/data/delete", (HttpRequest request, ulong lobbyId, ApiLobbyDeleteDataRequest payload, SteamApiStateService state) =>
{
    return state.DeleteLobbyData(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload.Key)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPut("/lobbies/{lobbyId}/settings", (HttpRequest request, ulong lobbyId, ApiLobbySettingsUpdateRequest payload, SteamApiStateService state) =>
{
    return state.UpdateLobbySettings(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPut("/lobbies/{lobbyId}/member-data", (HttpRequest request, ulong lobbyId, ApiLobbyDataUpdateRequest payload, SteamApiStateService state) =>
{
    return state.UpdateLobbyMemberData(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload.Key, payload.Value)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPut("/lobbies/{lobbyId}/gameserver", (HttpRequest request, ulong lobbyId, ApiLobbyGameServerUpdateRequest payload, SteamApiStateService state) =>
{
    return state.UpdateLobbyGameServer(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, payload)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/lobbies/{lobbyId}/chat", (HttpRequest request, ulong lobbyId, ApiLobbyChatRequest payload, SteamApiStateService state) =>
{
    var body = string.IsNullOrEmpty(payload.MessageBase64)
        ? Array.Empty<byte>()
        : Convert.FromBase64String(payload.MessageBase64);
    return state.SendLobbyChatMessage(SteamApiStateService.GetBearerToken(request) ?? string.Empty, lobbyId, body)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPut("/storage/files", (HttpRequest request, ApiRemoteStorageUploadRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    return state.PutFile(token, payload)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapGet("/storage/files", (HttpRequest request, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var files = state.ListFiles(token);
    return files == null ? Results.Unauthorized() : Results.Ok(files);
});

api.MapGet("/storage/files/{*fileName}", (HttpRequest request, string fileName, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token))
    {
        return Results.Unauthorized();
    }
    var file = state.GetFile(token, fileName);
    return file == null ? Results.NotFound() : Results.Ok(file);
});

api.MapPost("/storage/files/delete", (HttpRequest request, ApiRemoteStorageDeleteRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token))
    {
        return Results.Unauthorized();
    }
    return state.DeleteFile(token, payload.FileName)
        ? Results.Ok()
        : Results.NotFound();
});

api.MapPost("/storage/files/share", (HttpRequest request, ApiRemoteStorageShareRequest payload, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token))
    {
        return Results.Unauthorized();
    }
    var result = state.ShareFile(token, payload);
    if (result == null) return Results.Unauthorized();
    return result.Result switch
    {
        1 => Results.Ok(result),
        25 => Results.StatusCode(StatusCodes.Status413PayloadTooLarge),
        _ => Results.BadRequest()
    };
});

api.MapGet("/storage/ugc/{handle}", (HttpRequest request, ulong handle, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token))
    {
        return Results.Unauthorized();
    }
    var ugc = state.GetShared(handle);
    return ugc == null ? Results.NotFound() : Results.Ok(ugc);
});

// Valve web API calls the game client makes through ISteamHTTP (the hook forwards the absolute URL): 404 when the path is not served.
api.MapGet("/webapi", (HttpRequest request, SteamApiStateService state, DotaDB dotaDb) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.IsValidToken(token))
    {
        return Results.Unauthorized();
    }

    var body = DotaWebApi.Handle(request.Query["url"].ToString(), dotaDb);
    return body == null ? Results.NotFound() : Results.Content(body, "application/json; charset=utf-8");
});

api.MapGet("/storage/quota", (HttpRequest request, SteamApiStateService state) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    var quota = state.GetQuota(token);
    return quota == null ? Results.Unauthorized() : Results.Ok(quota);
});

api.MapPost("/auth/tickets/session", (ApiAuthTicketRequest payload, SteamApiStateService state) =>
{
    return Results.Ok(state.CreateTicket(payload));
});

api.MapPost("/auth/tickets/encrypted", (
    HttpRequest request,
    ApiEncryptedAppTicketRequest payload,
    SteamApiStateService state,
    EncryptedAppTicketService tickets,
    BackendTicketKeyProvisioner keyProvisioner) =>
{
    var token = SteamApiStateService.GetBearerToken(request) ?? string.Empty;
    if (!state.TryResolveCurrentSessionIdentity(token, out var steamId, out var appId))
    {
        return Results.Unauthorized();
    }

    if (payload.AppId != appId)
    {
        return Results.BadRequest(new
        {
            Error = "app_id_mismatch",
            RequestedAppId = payload.AppId,
            SessionAppId = appId
        });
    }

    byte[] userData;
    try
    {
        userData = string.IsNullOrEmpty(payload.UserDataBase64)
            ? Array.Empty<byte>()
            : Convert.FromBase64String(payload.UserDataBase64);
    }
    catch (FormatException)
    {
        return Results.BadRequest(new
        {
            Error = "invalid_user_data",
            Message = "UserDataBase64 must contain valid Base64."
        });
    }

    // A module that opted in with encryptedAppTickets gets its key here, so no operator edit of the ini is needed.
    keyProvisioner.EnsureFor(appId);
    return Results.Ok(tickets.Issue(steamId, appId, userData));
});

api.MapPost("/auth/tickets/validate", (ApiAuthValidateRequest payload, SteamApiStateService state) =>
{
    return Results.Ok(state.ValidateTicket(payload));
});

api.MapPost("/gameservers/users/connect", (ApiConnectAuthRequest payload, SteamApiStateService state) =>
{
    return Results.Ok(state.ConnectAndAuthenticate(payload));
});

// Steam Datagram (SDR) networking certificate authority.
api.MapGet("/networking/sdr/ca", (SdrCertificateService sdr) => Results.Ok(new ApiSdrCa
{
    CaPublicKeyBase64 = Convert.ToBase64String(sdr.CaPublicKey),
    CaKeyId = sdr.CaKeyId
}));

// SDR POP list (sdr-relays.ini). Game processes build their GetSDRConfig answer from this,
// so a dedicated server started by the supervisor does not need a hand-copied ini.
api.MapGet("/networking/sdr/relays", (HttpRequest request, SKYNET_server.Services.Networking.SdrRelayConfigService config) =>
    config.ReadIni(request.HttpContext.Connection.LocalIpAddress) is { } ini
        ? Results.Ok(new ApiSdrRelayConfig { Ini = ini })
        : Results.NotFound());

api.MapPost("/networking/sdr/cert", (HttpRequest request, ApiSdrCertRequest payload, SteamApiStateService state, SdrCertificateService sdr) =>
{
    if (!state.TryResolveSessionIdentity(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload.SteamId, payload.AppId, out var steamId, out var appId))
    {
        return Results.Unauthorized();
    }

    var result = sdr.IssueCertificate(steamId, appId);
    return Results.Ok(new ApiSdrCert
    {
        CertBase64 = Convert.ToBase64String(result.Certificate),
        SignatureBase64 = Convert.ToBase64String(result.Signature),
        PrivateKeyBase64 = Convert.ToBase64String(result.PrivateKey),
        PublicKeyBase64 = Convert.ToBase64String(result.PublicKey),
        CaKeyId = result.CaKeyId
    });
});

api.MapPost("/auth/tickets/end-session", (ApiAuthEndSessionRequest payload, SteamApiStateService state) =>
{
    state.EndAuthSession(payload);
    return Results.Ok();
});

api.MapPost("/auth/tickets/cancel", (ApiCancelAuthTicketRequest payload, SteamApiStateService state) =>
{
    state.CancelTicket(payload);
    return Results.Ok();
});

api.MapPost("/gameservers/register", (HttpRequest request, ApiGameServerState payload, SteamApiStateService state) =>
    Results.Ok(state.RegisterGameServer(payload, request.HttpContext.Connection.RemoteIpAddress?.ToString(), SteamApiStateService.GetBearerToken(request))));
api.MapPost("/gameservers/logon", (HttpRequest request, ApiGameServerState payload, SteamApiStateService state) =>
    Results.Ok(state.LogOnGameServer(payload, request.HttpContext.Connection.RemoteIpAddress?.ToString(), SteamApiStateService.GetBearerToken(request))));
api.MapDelete("/gameservers/{steamId}", (ulong steamId, SteamApiStateService state) =>
    state.LogOffGameServer(steamId) ? Results.Ok() : Results.NotFound());
api.MapPut("/gameservers/state", (HttpRequest request, ApiGameServer payload, SteamApiStateService state) =>
    state.UpdateGameServerState(payload, request.HttpContext.Connection.RemoteIpAddress?.ToString(), SteamApiStateService.GetBearerToken(request)) ? Results.Ok() : Results.BadRequest());
api.MapPost("/gameservers/heartbeat", (HttpRequest request, ApiGameServer payload, SteamApiStateService state) =>
    state.HeartbeatGameServer(payload, request.HttpContext.Connection.RemoteIpAddress?.ToString(), SteamApiStateService.GetBearerToken(request)) ? Results.Ok() : Results.BadRequest());
api.MapGet("/gameservers", (uint? appId, SteamApiStateService state) => Results.Ok(state.ListGameServers(appId ?? 0)));
api.MapGet("/gameservers/public-ip", (HttpRequest request, SteamApiStateService state) =>
    Results.Ok(state.GetPublicIp(request.HttpContext.Connection.RemoteIpAddress?.ToString())));
api.MapPost("/gameservers/users/disconnect", (ApiDisconnectGameServerUser payload, SteamApiStateService state) => state.DisconnectGameServerUser(payload.SteamId) ? Results.Ok() : Results.BadRequest());
api.MapPut("/gameservers/users/data", (ApiGameServerUserData payload, SteamApiStateService state) => state.UpdateGameServerUserData(payload) ? Results.Ok() : Results.BadRequest());
api.MapGet("/gameservers/stats/users/{steamId}", (ulong steamId, SteamApiStateService state) => Results.Ok(state.GetGameServerUserStats(steamId)));
api.MapPut("/gameservers/stats/users/{steamId}", (ulong steamId, ApiStoreStatsRequest payload, SteamApiStateService state) => state.StoreGameServerUserStats(steamId, payload) ? Results.Ok() : Results.BadRequest());

api.MapGet("/admin/overview", (HttpRequest request, SteamApiStateService state) =>
{
    var overview = state.GetAdminOverviewForSession(SteamApiStateService.GetBearerToken(request) ?? string.Empty);
    return overview == null ? Results.Unauthorized() : Results.Ok(overview);
});

api.MapGet("/dota/cosmetics", (HttpRequest request, string? search, uint? heroId, int? take, SteamApiStateService state) =>
{
    var overview = state.GetDotaCosmeticsOverview(SteamApiStateService.GetBearerToken(request) ?? string.Empty, search, heroId, take ?? 300);
    return overview == null ? Results.Unauthorized() : Results.Ok(overview);
});

api.MapPost("/dota/cosmetics/import", (HttpRequest request, ApiDotaImportRequest payload, SteamApiStateService state) =>
{
    var result = state.ImportDotaCosmetics(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload);
    return result.Success ? Results.Ok(result) : Results.BadRequest(result);
});

api.MapPost("/dota/equipment", (HttpRequest request, ApiDotaEquipItemRequest payload, SteamApiStateService state) =>
{
    return state.EquipDotaItemFromAdmin(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/dota/equipment/{steamId}/clear", (HttpRequest request, ulong steamId, SteamApiStateService state) =>
{
    return state.ClearDotaEquipmentFromAdmin(SteamApiStateService.GetBearerToken(request) ?? string.Empty, steamId)
        ? Results.Ok()
        : Results.BadRequest();
});

api.MapPost("/network/p2p/send", (HttpRequest request, ApiP2PPacketSend payload, SteamApiStateService state) =>
{
    return state.SendP2P(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload) switch
    {
        ApiP2PSendResult.Success => Results.Ok(),
        ApiP2PSendResult.Unauthorized => Results.Unauthorized(),
        _ => Results.BadRequest()
    };
});

api.MapPost("/network/p2p/send-batch", (HttpRequest request, ApiP2PPacketBatch payload, SteamApiStateService state) =>
{
    return state.SendP2PBatch(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload) switch
    {
        ApiP2PSendResult.Success => Results.Ok(),
        ApiP2PSendResult.Unauthorized => Results.Unauthorized(),
        _ => Results.BadRequest()
    };
});

api.MapPost("/gamecoordinator/messages", (HttpRequest request, ApiGCMessage payload, SteamApiStateService state) =>
{
    return state.SendGCMessage(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload)
        ? Results.Ok()
        : Results.Unauthorized();
});

api.MapPost("/gamecoordinator/exchange", (HttpRequest request, ApiGCExchangeRequest payload, SteamApiStateService state) =>
{
    var response = state.ExchangeGCMessage(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload, SteamApiStateService.GetClientIp(request));
    return response == null ? Results.Unauthorized() : Results.Ok(response);
});

api.MapPost("/gamecoordinator/poll", (HttpRequest request, ApiGCPollRequest payload, SteamApiStateService state) =>
{
    var response = state.PollGCMessages(SteamApiStateService.GetBearerToken(request) ?? string.Empty, payload, SteamApiStateService.GetClientIp(request));
    return response == null ? Results.Unauthorized() : Results.Ok(response);
});

app.MapSkynetLang();
app.MapLegacyRoutes();
app.MapRazorPages();

// Flush state on graceful shutdown so a normal stop never loses recent changes.
app.Lifetime.ApplicationStopping.Register(() =>
{
    try { app.Services.GetRequiredService<SteamApiStateService>().FlushState(); }
    catch { /* best effort on shutdown */ }
});

app.Run();
