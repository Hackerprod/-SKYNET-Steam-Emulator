using System.Collections.Concurrent;
using TypeSharp.Hosting;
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
    }

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly BackendCatalog _catalog;
    private readonly BackendDocumentStore _store;
    private readonly BackendTraceService _trace;
    private readonly ILogger _logger;
    private readonly Timer _sweeper;

    public BackendRuntimeCache(BackendCatalog catalog, BackendDocumentStore store, BackendTraceService trace, ILogger<BackendRuntimeCache> logger)
    {
        _catalog = catalog;
        _store = store;
        _trace = trace;
        _logger = logger;
        _sweeper = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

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
                        slot.Runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        _trace.Note(id, "reload", "unloaded: module no longer claims hosts");
                        _logger.LogInformation("Backend module {Module} unloaded", id);
                    }

                    slot.Runtime = null;
                    slot.Key = null;
                    slot.Error = null;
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
            slot.Exchange.Failure = null;
            try
            {
                slot.Runtime!.InvokeAsync<bool>(definition.Id, "handle").GetAwaiter().GetResult();
                if (slot.Exchange.Failure != null)
                {
                    throw new InvalidOperationException("host function failed: " + slot.Exchange.Failure.Message, slot.Exchange.Failure);
                }

                return exchange.Response;
            }
            finally
            {
                slot.Exchange.Current = null;
            }
        }
    }

    /// <summary>
    /// A host function must not throw into the script (TypeScript cannot catch it). Invalid input data makes it return null and nothing else, so the module can answer 400 itself;
    /// any other failure (a bug, an I/O error, an argument of the wrong type) is kept, the function returns null and the request ends in the 500 path after the handler returns.
    /// </summary>
    private static Func<TsValue[], TsValue?> Guard(BackendExchangeSlot exchange, Func<TsValue[], TsValue?> function)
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
            catch (Exception ex)
            {
                exchange.Failure ??= ex;
                return TsValue.Null;
            }
        };
    }

    private void Refresh(Slot slot, BackendDefinition definition)
    {
        var key = SourceKey(definition);
        if (slot.Key == key)
        {
            if (slot.Runtime == null)
            {
                throw new InvalidOperationException(slot.Error ?? "module is not loaded");
            }

            return;
        }

        slot.Key = key;
        slot.Error = null;
        if (slot.Runtime != null)
        {
            slot.Runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            slot.Runtime = null;
        }

        try
        {
            var builder = new TypeSharpRuntimeBuilder().ConfigureLimits(options =>
            {
                options.ExecutionTimeout = ExecutionTimeout;
                options.MaximumInstructions = MaximumInstructions;
                options.MaximumMemoryBytes = MemoryLimitBytes;
            });
            foreach (var (name, function) in BackendHostFunctions.Create(definition.Id, definition.FixturesPath, slot.Exchange, _store, _trace, _logger).SelectMany(api => api.Functions()))
            {
                builder.RegisterHostFunction("be", name, Guard(slot.Exchange, function));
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
        return string.Join('|', SourceFiles(definition).Select(path =>
        {
            var file = new FileInfo(path);
            return string.Join(':', Path.GetRelativePath(definition.RootPath, path), file.Exists ? file.Length : -1, file.Exists ? file.LastWriteTimeUtc.Ticks : 0);
        }));
    }
}
