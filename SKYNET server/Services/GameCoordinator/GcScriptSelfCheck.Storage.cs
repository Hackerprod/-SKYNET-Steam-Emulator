using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Backends;
using SKYNET_server.Services.HostApi;
using TypeSharp.VM.Interpreter;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services;

public static partial class GcScriptSelfCheck
{
    private const uint StorageAppA = 4301;
    private const uint StorageAppB = 4302;
    private const uint NoStorageApp = 4303;
    private const uint BadServiceApp = 4304;
    private const uint DotaOnOtherApp = 4305;

    // The script of an app with the "storage" host service: message 1 round-trips every function, 2 writes the app's owner mark, 3 reads it back.
    private static string StorageScript(string owner) => $$"""
        export function handle(): boolean {
            const type = messageType();
            if (type === 1) {
                const flags: number[] = [];
                gcDbPut("c", "a1", { n: 1, s: "x" });
                gcDbPut("c", "a2", { n: 2 });
                gcDbPut("d", "a1", { n: 9 });
                const got = gcDbGet("c", "a1") as { n: number; s: string } | null;
                flags.push(got !== null && got.n === 1 && got.s === "x" ? 1 : 0);
                flags.push(gcDbGet("c", "zz") === null ? 1 : 0);
                const all = gcDbList("c");
                flags.push(all.length === 2 && all[0].id === "a1" && all[1].id === "a2" ? 1 : 0);
                flags.push(gcDbList("c", "a2", 10).length === 1 ? 1 : 0);
                flags.push(gcDbList("c", "", 1).length === 1 ? 1 : 0);
                flags.push(gcDbDelete("c", "a1") ? 1 : 0);
                flags.push(gcDbDelete("c", "a1") ? 0 : 1);
                flags.push(gcDbGet("c", "a1") === null ? 1 : 0);
                flags.push(gcDbGet("d", "a1") !== null ? 1 : 0);
                reply(1, new Uint8Array(flags), false);
                return true;
            }
            if (type === 2) {
                gcDbPut("shared", "key", { owner: "{{owner}}" });
                reply(2, new Uint8Array([1]), false);
                return true;
            }
            if (type === 3) {
                const doc = gcDbGet("shared", "key") as { owner: string } | null;
                reply(3, new Uint8Array([doc === null ? 0 : doc.owner === "{{owner}}" ? 1 : 2]), false);
                return true;
            }
            return false;
        }
        """;

    private const string NoStorageScript = """
        export function handle(): boolean {
            reply(1, new Uint8Array([gcDbGet("c", "a1") === null ? 1 : 0]), false);
            return true;
        }
        """;

    private sealed class StorageFactory(string path) : IDbContextFactory<BackendsDbContext>
    {
        public BackendsDbContext CreateDbContext() => new(new DbContextOptionsBuilder<BackendsDbContext>().UseSqlite("Data Source=" + path).Options);
    }

    private static void WriteStorageApp(string gcRoot, uint appId, string manifestServices, string script)
    {
        var folder = Path.Combine(gcRoot, appId.ToString());
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "gc.json"), $"{{ \"appId\": {appId}, \"name\": \"Storage check {appId}\", \"hostServices\": [{manifestServices}] }}");
        File.WriteAllText(Path.Combine(folder, "main.ts"), script);
    }

    private static byte[] StorageReply(GameCoordinatorScriptPlugin plugin, uint appId, uint messageType)
    {
        var context = new GameCoordinatorContext { AppId = appId, SteamId = TestSteamId, AccountId = 15892202, PersonaName = "StorageCheck", ClientIp = "127.0.0.1" };
        var response = plugin.Exchange(context, new ApiGCExchangeRequest { AppId = appId, MessageType = messageType, BodyBase64 = string.Empty, SteamId = TestSteamId });
        return response.Handled && response.Messages.Count == 1 ? Convert.FromBase64String(response.Messages[0].PayloadBase64) : Array.Empty<byte>();
    }

    // Host service "storage": gcDb* round trip, per-app scoping, absence without the service, unknown service names, and the shared error contract.
    private static bool ExpectStorageService(Action<string> write)
    {
        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, "skynet-gcstorage-" + Guid.NewGuid().ToString("N"));
        var gcRoot = Path.Combine(work, "content", "GC");
        Directory.CreateDirectory(gcRoot);
        var ok = true;
        void Check(bool passed, string name)
        {
            write($"storage: {name} -> ok={passed}");
            ok &= passed;
        }

        try
        {
            WriteStorageApp(gcRoot, StorageAppA, "\"storage\"", StorageScript("A"));
            WriteStorageApp(gcRoot, StorageAppB, "\"Storage\"", StorageScript("B"));
            WriteStorageApp(gcRoot, NoStorageApp, string.Empty, NoStorageScript);
            WriteStorageApp(gcRoot, BadServiceApp, "\"storage\", \"nope\"", StorageScript("X"));
            WriteStorageApp(gcRoot, DotaOnOtherApp, "\"dota\"", StorageScript("X"));

            var factory = new StorageFactory(Path.Combine(work, "backends.db"));
            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                DatabaseSchemaMaintenance.EnsureBackendsCurrent(db);
            }

            var store = new BackendDocumentStore(factory);
            var plugin = new GameCoordinatorScriptPlugin(
                new SelfCheckEnvironment(Path.Combine(work, "content")), NullLogger<GameCoordinatorScriptPlugin>.Instance, new GameCoordinatorTraceService(), null, null, store);

            var roundTrip = StorageReply(plugin, StorageAppA, 1);
            Check(roundTrip.Length == 9 && roundTrip.All(flag => flag == 1), "put/get/list(prefix, limit)/delete round trip [" + string.Join(",", roundTrip) + "]");
            Check(store.Get("gc:" + StorageAppA, "c", "a2") != null && store.Get("gc:" + StorageAppA, "c", "a1") == null, "documents are stored under the key gc:<appId>");

            Check(StorageReply(plugin, StorageAppA, 2).SequenceEqual(new byte[] { 1 }) && StorageReply(plugin, StorageAppB, 2).SequenceEqual(new byte[] { 1 }), "two apps write the same collection and id");
            Check(StorageReply(plugin, StorageAppA, 3).SequenceEqual(new byte[] { 1 }) && StorageReply(plugin, StorageAppB, 3).SequenceEqual(new byte[] { 1 }), "each app reads only its own document");
            Check(store.Get("gc:" + StorageAppA, "shared", "key")!.Contains("\"A\"") && store.Get("gc:" + StorageAppB, "shared", "key")!.Contains("\"B\""), "the store holds one document per app key");
            Check(store.List("gc:" + StorageAppA, "c", string.Empty, 10).Count == 1 && store.List("gc:" + StorageAppB, "c", string.Empty, 10).Count == 0, "app B has no documents of app A's collections");
            Check(store.Count(StorageAppA.ToString()) == 0 && store.Count("gc:" + NoStorageApp) == 0, "nothing is written under a bare app id or by an app without the service");

            var absent = StorageReply(plugin, NoStorageApp, 1);
            Check(absent.Length == 0 && plugin.GetRuntimeInfo(NoStorageApp)?.LastError?.Contains("Undefined symbol: 'gcDbGet'", StringComparison.Ordinal) == true,
                "an app without \"storage\" has no gcDb* functions (a script using one does not compile)");

            var bad = StorageReply(plugin, BadServiceApp, 1);
            Check(bad.Length == 0 && plugin.GetRuntimeInfo(BadServiceApp)?.LastError?.Contains("nope", StringComparison.Ordinal) == true, "an unknown host service still fails the load");
            var dotaElsewhere = StorageReply(plugin, DotaOnOtherApp, 1);
            Check(dotaElsewhere.Length == 0 && plugin.GetRuntimeInfo(DotaOnOtherApp)?.LastError?.Contains("not authorized", StringComparison.Ordinal) == true, "\"dota\" is still refused for an app other than 570");

            var guard = HostFunctionGuard.Wrap(args => args.Length switch
            {
                0 => throw new BackendInputException("bad input"),
                1 => throw new IOException("disk"),
                _ => throw new InvalidOperationException("bug"),
            }, _ => { });
            Check(guard([]) is TsNull, "guard: bad input gives null");
            var recoverable = false;
            try { guard([TsValue.Null]); }
            catch (TsRecoverableHostException) { recoverable = true; }
            Check(recoverable, "guard: an I/O error is the recoverable error");
            var bug = false;
            try { guard([TsValue.Null, TsValue.Null]); }
            catch (InvalidOperationException) { bug = true; }
            Check(bug, "guard: any other exception is not marked");
        }
        catch (Exception ex)
        {
            write($"storage: unexpected exception {ex}");
            ok = false;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        return ok;
    }
}
