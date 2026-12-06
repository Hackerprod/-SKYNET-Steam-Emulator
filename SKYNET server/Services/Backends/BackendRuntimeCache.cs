using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using TypeSharp.Hosting;
using TypeSharp.VM.Interpreter;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>What the admin side sees of a module's runtime: loaded (with the time of the last (re)load) or the build error.</summary>
public sealed record BackendRuntimeState(bool Loaded, DateTime? LoadedUtc, string? Error);

/// <summary>
/// One TypeScript runtime per module. A single lock per module covers the source check, a rebuild after an edit (the old runtime is disposed first)
/// and the invocation, so a request never runs in a runtime that another request is replacing. Module-level script state is lost on a rebuild.
/// </summary>
public sealed class BackendRuntimeCache : IDisposable
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private const long MemoryLimitBytes = 256L * 1024 * 1024;
    private const long MaximumInstructions = 100_000_000;
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(10);

    private sealed class Slot
    {
        public readonly object Sync = new();
        public readonly BackendExchangeSlot Exchange = new();
        public TypeSharpRuntime? Runtime;
        public string? Key;
        public DateTime? LoadedUtc;
        public string? Error;

        /// <summary>Set when the runtime was discarded after a failed initialization: the same sources are not rebuilt before this time (null for ordinary build errors, which wait for a source change).</summary>
        public DateTime? RetryAfterUtc;

        public int FailureCount;

        /// <summary>Incremented every time a runtime is disposed; a WebSocket connection belongs to the generation its <c>open</c> ran in.</summary>
        public int Generation;

        /// <summary>The current runtime has no <c>handleWs</c> entry point (reset when the runtime is disposed).</summary>
        public bool WsMissing;
    }

    /// <summary>What a WebSocket event invocation found: the generation it ran in, whether the connection is stale (the runtime was replaced) or the module has no <c>handleWs</c>, and the response an <c>open</c> chose.</summary>
    internal sealed record WsInvocation(int Generation, bool Stale, bool Missing, BackendResponse? Response);

    private const string WsEntryMissing = "Function 'handleWs' not found in module";

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly BackendCatalog _catalog;
    private readonly BackendDocumentStore _store;
    private readonly BackendTraceService _trace;
    private readonly ILogger _logger;
    private readonly EncryptedAppTicketKeyStore? _ticketKeys;
    private readonly SteamApiStateService? _users;
    private readonly Timer _sweeper;

    /// <summary>
    /// Raised with the module id, under the module lock, right before a runtime is disposed (hot reload, failed rebuild, unload). Listeners only signal: they must not take locks or call back into the cache.
    /// </summary>
    public event Action<string>? RuntimeReleased;

    public BackendRuntimeCache(BackendCatalog catalog, BackendDocumentStore store, BackendTraceService trace, ILogger<BackendRuntimeCache> logger, EncryptedAppTicketKeyStore? ticketKeys = null, SteamApiStateService? users = null)
    {
        _ticketKeys = ticketKeys;
        _users = users;
        _catalog = catalog;
        _store = store;
        _trace = trace;
        _logger = logger;
        _sweeper = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    private string? UserName(ulong steamId) => _users?.TryGetDisplayName(steamId);

    public void Dispose()
    {
        _sweeper.Dispose();
    }

    /// <summary>
    /// Disposes the runtime of every module that no longer claims hosts (folder deleted, disabled, manifest invalid); the next request after it is claimed again builds a fresh one.
    /// A module with a request in flight is left for the next sweep, so a request never loses its runtime.
    /// </summary>
    public void Sweep()
    {
        try
        {
            var claiming = _catalog.List().Where(d => d.Claims).Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, slot) in _slots)
            {
                if (claiming.Contains(id) || !Monitor.TryEnter(slot.Sync))
                {
                    continue;
                }

                try
                {
                    if (slot.Runtime != null)
                    {
                        Release(id, slot);
                        slot.Runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        _trace.Note(id, "reload", "unloaded: module no longer claims hosts");
                        _logger.LogInformation("Backend module {Module} unloaded", id);
                    }

                    slot.Runtime = null;
                    slot.Key = null;
                    slot.Error = null;
                    slot.RetryAfterUtc = null;
                    slot.FailureCount = 0;
                    slot.LoadedUtc = null;
                }
                finally
                {
                    Monitor.Exit(slot.Sync);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backend runtime sweep failed");
        }
    }

    private void Release(string id, Slot slot)
    {
        slot.Generation++;
        slot.WsMissing = false;
        RuntimeReleased?.Invoke(id);
    }

    /// <summary>The module's runtime generation (0 until its first runtime is disposed); a lock-free read.</summary>
    internal int Generation(string id) => _slots.TryGetValue(id, out var slot) ? Volatile.Read(ref slot.Generation) : 0;

    /// <summary>True when the module currently holds a runtime (false once it was disposed).</summary>
    public bool Holds(string id) => _slots.TryGetValue(id, out var slot) && slot.Runtime != null;

    /// <summary>Brings the module's runtime up to date with its sources and reports the result; a build error is reported, not thrown.</summary>
    public BackendRuntimeState Ensure(BackendDefinition definition)
    {
        var slot = _slots.GetOrAdd(definition.Id, _ => new Slot());
        lock (slot.Sync)
        {
            try
            {
                Refresh(slot, definition);
            }
            catch (Exception)
            {
            }

            return new BackendRuntimeState(slot.Runtime != null, slot.LoadedUtc, slot.Error);
        }
    }

    /// <summary>Runs the module's <c>handle</c> for the request. Returns the module's response, or null when it did not answer (forward). Throws on build errors and handler failures.</summary>
    public BackendResponse? Invoke(BackendDefinition definition, BackendRequest request)
    {
        var slot = _slots.GetOrAdd(definition.Id, _ => new Slot());
        lock (slot.Sync)
        {
            Refresh(slot, definition);
            var exchange = new BackendExchange(request);
            slot.Exchange.Current = exchange;
            try
            {
                slot.Runtime!.InvokeAsync<bool>(definition.Id, "handle").GetAwaiter().GetResult();
                slot.FailureCount = 0;
                return exchange.Response;
            }
            catch (Exception ex)
            {
                DiscardIfUnusable(definition.Id, slot, ex);
                throw;
            }
            finally
            {
                slot.Exchange.Current = null;
            }
        }
    }

    /// <summary>
    /// Runs the module's <c>handleWs</c> for one WebSocket event under the module lock. The source check (and a rebuild it triggers) comes first, then the stale check:
    /// a connection that belongs to an older generation is not delivered. <paramref name="accepted"/> runs under the lock when an <c>open</c> was accepted, with the generation it ran in,
    /// so the connection is registered before any reload can happen. Throws on build errors and handler failures; what was queued before a failure stays in <paramref name="ws"/>.
    /// </summary>
    internal WsInvocation InvokeWs(BackendDefinition definition, BackendRequest request, BackendWsExchange ws, int? expectedGeneration, Action<int>? accepted)
    {
        var slot = _slots.GetOrAdd(definition.Id, _ => new Slot());
        lock (slot.Sync)
        {
            Refresh(slot, definition);
            if (expectedGeneration != null && expectedGeneration != slot.Generation)
            {
                return new WsInvocation(slot.Generation, true, false, null);
            }

            if (slot.WsMissing)
            {
                return new WsInvocation(slot.Generation, false, true, null);
            }

            var exchange = new BackendExchange(request) { Ws = ws };
            slot.Exchange.Current = exchange;
            try
            {
                try
                {
                    slot.Runtime!.InvokeAsync<bool>(definition.Id, "handleWs").GetAwaiter().GetResult();
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith(WsEntryMissing, StringComparison.Ordinal))
                {
                    slot.WsMissing = true;
                    return new WsInvocation(slot.Generation, false, true, null);
                }
                catch (Exception ex)
                {
                    DiscardIfUnusable(definition.Id, slot, ex);
                    throw;
                }

                slot.FailureCount = 0;

                if (ws.Kind == "open" && ws.Accepted)
                {
                    accepted?.Invoke(slot.Generation);
                }

                return new WsInvocation(slot.Generation, false, false, exchange.Response);
            }
            finally
            {
                slot.Exchange.Current = null;
            }
        }
    }

    /// <summary>
    /// Invalid input data makes a host function return null and nothing else, so the module can answer 400 itself. A failure of the environment (an I/O or database error) is reported
    /// and thrown to the script as the runtime's recoverable error, <c>Error("Host function failed")</c>, which a <c>try/catch</c> can handle; uncaught, it ends the handler in the 500 path.
    /// Every other exception (an argument of the wrong type, a call made in the wrong state) is a bug: it is not marked, so the script cannot catch it and the runtime rethrows it unchanged.
    /// </summary>
    private static Func<TsValue[], TsValue?> Guard(string module, BackendTraceService trace, ILogger logger, Func<TsValue[], TsValue?> function)
    {
        return args =>
        {
            try
            {
                return function(args);
            }
            catch (BackendInputException)
            {
                return TsValue.Null;
            }
            catch (Exception ex) when (ex is IOException or DbException or DbUpdateException)
            {
                logger.LogError(ex, "Backend module {Module}: host function failed", module);
                trace.Note(module, "error", "host function failed: " + ex.Message);
                throw new TsRecoverableHostException();
            }
        };
    }

    /// <summary>
    /// A failed initialization of the module (top-level script error, limit, timeout) makes the runtime unusable. Under the module lock the runtime is released and disposed, the original
    /// failure is logged once, and the same sources are rebuilt on a later call only after a bounded backoff; edited sources rebuild at once.
    /// </summary>
    private void DiscardIfUnusable(string id, Slot slot, Exception failure)
    {
        var runtime = slot.Runtime;
        if (runtime == null || runtime.IsReusable)
        {
            return;
        }

        slot.Runtime = null;
        slot.LoadedUtc = null;
        slot.Error = "module initialization failed: " + (runtime.InitializationFailure?.Message ?? failure.Message);
        slot.FailureCount = Math.Min(slot.FailureCount + 1, 30);
        slot.RetryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(1L << Math.Min(slot.FailureCount - 1, 5), 30));
        _logger.LogError(runtime.InitializationFailure ?? failure, "Backend module {Module}: initialization failed; the runtime is discarded and will be rebuilt", id);
        _trace.Note(id, "error", slot.Error);
        Release(id, slot);
        try
        {
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Releasing the discarded runtime of backend module {Module} failed", id);
        }
    }

    private void Refresh(Slot slot, BackendDefinition definition)
    {
        var key = SourceKey(definition);
        if (slot.Key == key)
        {
            if (slot.Runtime != null)
            {
                return;
            }

            if (slot.RetryAfterUtc == null || DateTime.UtcNow < slot.RetryAfterUtc)
            {
                throw new InvalidOperationException(slot.Error ?? "module is not loaded");
            }

            // The backoff after a failed initialization has expired: build the same sources again.
        }
        else
        {
            slot.FailureCount = 0;
        }

        slot.RetryAfterUtc = null;

        slot.Key = key;
        slot.Error = null;
        if (slot.Runtime != null)
        {
            // The slot never keeps a runtime that failed to dispose: it would match the new key and keep running the old source.
            var old = slot.Runtime;
            slot.Runtime = null;
            Release(definition.Id, slot);
            old.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        try
        {
            var builder = new TypeSharpRuntimeBuilder().ConfigureLimits(options =>
            {
                options.ExecutionTimeout = ExecutionTimeout;
                options.MaximumInstructions = MaximumInstructions;
                options.MaximumMemoryBytes = MemoryLimitBytes;
            });
            foreach (var (name, function) in BackendHostFunctions.Create(definition.Id, definition.FixturesPath, slot.Exchange, _store, _trace, _logger, BackendTicketSettings.For(definition, _ticketKeys), UserName).SelectMany(api => api.Functions()))
            {
                builder.RegisterHostFunction("be", name, Guard(definition.Id, _trace, _logger, function));
            }

            foreach (var file in SourceFiles(definition))
            {
                builder.AddSourceFile(file);
            }

            slot.Runtime = builder.BuildAsync().GetAwaiter().GetResult();
            slot.LoadedUtc = DateTime.UtcNow;
            _trace.Note(definition.Id, "reload", "loaded");
            _logger.LogInformation("Backend module {Module} loaded", definition.Id);
        }
        catch (Exception ex)
        {
            slot.Error = ex.Message;
            _trace.Note(definition.Id, "error", "build failed: " + ex.Message);
            _logger.LogError("Backend module {Module} failed to build: {Error}", definition.Id, ex.Message);
            throw;
        }
    }

    /// <summary>The shared <c>framework</c> folder next to the modules, the module's <c>main.ts</c> and its <c>modules</c> folder; never declaration files.</summary>
    private static IEnumerable<string> SourceFiles(BackendDefinition definition)
    {
        var backendsRoot = Path.GetDirectoryName(definition.RootPath)!;
        var folders = new[] { Path.Combine(backendsRoot, "framework"), Path.Combine(definition.RootPath, "modules") };
        var files = folders.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.ts", SearchOption.AllDirectories))
            .Where(path => !path.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        files.Insert(0, Path.GetFullPath(definition.MainScriptPath));
        return files;
    }

    private static string SourceKey(BackendDefinition definition)
    {
        // The ticket opt-in and the app list are baked into the host functions of the runtime, so a change rebuilds it.
        var manifest = "tickets:" + definition.EncryptedAppTickets + ":" + string.Join(',', definition.AppIds);
        return manifest + "|" + string.Join('|', SourceFiles(definition).Select(path =>
        {
            var file = new FileInfo(path);
            return string.Join(':', Path.GetRelativePath(definition.RootPath, path), file.Exists ? file.Length : -1, file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        }));
    }
}
