using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Models;
using SKYNET_server.Persistence;

namespace SKYNET_server.Services;

/// <summary>
/// `--verify-gc-switch`: the per-coordinator on/off switch end to end, on temporary databases and folders (no network, no live server):
/// default, persistence across a simulated restart, the silent drop while disabled (exchange, poll, push, tick, queued events,
/// the answer is identical to "no coordinator"), the other coordinators untouched, re-enable, the registry of descriptors, the audit
/// trail, and the races of a toggle against messages in flight (forced with events, not timing).
/// To force-enable every coordinator without the UI: DELETE FROM GameCoordinatorSettings.
/// </summary>
public static partial class GcSwitchSelfCheck
{
    private const uint Dota = 570;
    private const uint Sample = 4242;
    private const ulong PlayerSteamId = 76561197960287930UL;
    private const ulong OtherSteamId = 76561197960287931UL;

    public static bool Run(Action<string> write)
    {
        var failures = 0;
        void Check(bool ok, string name)
        {
            write($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, $"skynet-gcswitch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var fixture = new Fixture(work);
            RunCore(fixture, Check, write);
            RunInitFailure(fixture, Check, write);
            RunHttp(fixture, Check, write);
        }
        catch (Exception ex)
        {
            write($"FAIL unexpected exception: {ex}");
            failures++;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        write(failures == 0 ? "GC switch self-check: PASS" : $"GC switch self-check: FAIL ({failures})");
        return failures == 0;
    }

    private static void RunCore(Fixture f, Action<bool, string> check, Action<string> write)
    {
        var alice = new AdminActor("alice", 76561197960287930UL);
        var bob = new AdminActor("bob", 76561197960287931UL);
        long AuditCount() => f.ScalarLong("SELECT COUNT(*) FROM AdminAudit");

        // ---- 1. default: no row = enabled, for known and unknown apps; the coordinators answer ---------------------------------
        check(f.Switch.IsEnabled(Dota) && f.Switch.IsEnabled(Sample) && f.Switch.IsEnabled(9999), "default: with no row every coordinator is enabled (also apps added later)");
        var hello = f.Registry.Exchange(f.Context(Dota, PlayerSteamId), f.Request(Dota, 4006, PlayerSteamId));
        check(hello.Handled && hello.Messages.Count > 0, $"default: the Dota hello is answered ({hello.Messages.Count} message(s))");
        var sampleReply = f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
        check(sampleReply.Handled && sampleReply.Messages.Count == 1, "default: the sample coordinator (a folder with no code change) answers");
        var sampleCounters = f.Registry.GetCounters(Sample);
        check(sampleCounters is { MessagesIn: 1, MessagesOut: 1, Sessions: 1 }, "counters: in/out/sessions of the sample coordinator");

        // ---- 6. registry of descriptors ----------------------------------------------------------------------------------------
        var descriptors = f.Plugin.Describe();
        check(descriptors.Any(d => d.AppId == Dota && d.DisplayName == "Dota 2" && d.Error == null && d.HostServices.Contains("dota") && d.Fingerprint.Length == 8)
              && descriptors.Any(d => d.AppId == Sample && d.DisplayName == "Sample coordinator" && d.Kind == "script"), "registry: the folders are listed with the name of their gc.json and a fingerprint");
        var brokenFolder = Path.Combine(f.GcRoot, "4243");
        Directory.CreateDirectory(brokenFolder);
        File.WriteAllText(Path.Combine(brokenFolder, "gc.json"), "{ this is not json");
        File.WriteAllText(Path.Combine(brokenFolder, "main.ts"), "export async function handle(): Promise<boolean> { return true; }");
        var broken = f.Plugin.Describe().FirstOrDefault(d => d.AppId == 4243);
        check(broken is { Error: { Length: > 0 } }, "registry: a folder with a broken manifest is listed with its error instead of vanishing");
        var brokenRow = f.Catalog.Get(4243);
        check(brokenRow is { State: GcCatalogService.StateError, Enabled: true }, "registry: the broken coordinator shows the Error state");
        var added = Path.Combine(f.GcRoot, "4244");
        Directory.CreateDirectory(added);
        File.WriteAllText(Path.Combine(added, "gc.json"), "{ \"appId\": 4244, \"name\": \"Added later\" }");
        File.WriteAllText(Path.Combine(added, "main.ts"), "export async function handle(): Promise<boolean> { return true; }");
        check(f.Plugin.Describe().Any(d => d.AppId == 4244 && d.DisplayName == "Added later") && f.Catalog.Get(4244)?.State == GcCatalogService.StateNotLoaded, "registry: a new folder shows up on the next call with no code change (not loaded until its first message)");
        var fingerprint = f.Plugin.Describe().First(d => d.AppId == 4244).Fingerprint;
        File.AppendAllText(Path.Combine(added, "main.ts"), "\n// edited\n");
        check(f.Plugin.Describe().First(d => d.AppId == 4244).Fingerprint != fingerprint, "registry: an edit of a script changes its fingerprint");
        Directory.Delete(brokenFolder, recursive: true);
        Directory.Delete(added, recursive: true);

        // ---- 7. audit + no-actor / unknown app rejected ------------------------------------------------------------------------
        var rowsBefore = AuditCount();
        check(!f.Catalog.SetEnabled(Dota, false, null).Success && !f.Catalog.SetEnabled(Dota, false, new AdminActor("", 5)).Success && !f.Catalog.SetEnabled(Dota, false, new AdminActor("x", 0)).Success
              && f.Switch.IsEnabled(Dota) && AuditCount() == rowsBefore, "audit: a toggle with no (or an incomplete) administrator is rejected and changes nothing");
        check(!f.Catalog.SetEnabled(9999, false, alice).Success && f.Switch.IsEnabled(9999) && AuditCount() == rowsBefore, "unknown coordinator: only apps with a descriptor can be toggled");

        // Counters of a few of the fixture steps are known now: capture them before disabling.
        f.StatsStore.EnsureProfile(PlayerSteamId, 15892202, "Alice");
        var profileBefore = f.StatsStore.GetProfile(15892202);

        // ---- 2/3. disable 570 ---------------------------------------------------------------------------------------------------
        var disabled = f.Catalog.SetEnabled(Dota, false, alice);
        check(disabled is { Success: true, Changed: true } && !f.Switch.IsEnabled(Dota), "toggle: disabling takes effect at once");
        check(f.Plugin.GetRuntimeInfo(Dota)!.Loaded == false, "toggle: the runtime of a disabled coordinator is unloaded (memory released)");
        var again = f.Catalog.SetEnabled(Dota, false, alice);
        check(again is { Success: true, Changed: false } && again.Message.StartsWith("Already", StringComparison.Ordinal) && AuditCount() == rowsBefore + 1, "audit: one row per effective toggle, none for an idempotent one");
        var audit = f.Audit.Recent(5);
        check(audit.Count > 0 && audit[0].Action == "gc.disable" && audit[0].ActorName == "alice" && audit[0].ActorSteamId == alice.SteamId && audit[0].Target.Contains("570") && audit[0].Target.Contains("Dota 2") && audit[0].Detail == "was enabled, now disabled", "audit: actor (name + steam id), action, target and detail are recorded");

        var unhandled9999 = f.Registry.Exchange(f.Context(9999, PlayerSteamId), f.Request(9999, 77, PlayerSteamId));
        var dropped = f.Registry.Exchange(f.Context(Dota, PlayerSteamId), f.Request(Dota, 4006, PlayerSteamId));
        check(!dropped.Handled && dropped.Messages.Count == 0, "disabled: an exchange gets no answer");
        check(System.Text.Json.JsonSerializer.Serialize(dropped) == System.Text.Json.JsonSerializer.Serialize(unhandled9999), "disabled: the answer is byte-identical to the one of an app without a coordinator (nothing leaks to clients)");
        var poll = f.Registry.Poll(f.Context(Dota, PlayerSteamId));
        check(!poll.Handled && poll.Messages.Count == 0, "disabled: poll is empty");
        check(f.Registry.GetCounters(Dota)!.RejectedWhileDisabled >= 1, "disabled: the rejected counter (admin only) grows");

        f.EnqueuePush(Dota, PlayerSteamId, 9001);
        check(f.GcEventCount(Dota) == 0, "disabled: a push for the disabled app is not queued");
        f.Plugin.Tick();
        check(f.Plugin.GetRuntimeInfo(Dota)!.Loaded == false, "disabled: a tick does not rebuild the runtime");

        var traceStart = f.Trace.GetSince(0).Count;
        var burstSteam = 76561197960299999UL;
        for (var i = 0; i < 50; i++)
        {
            f.Registry.Exchange(f.Context(Dota, burstSteam), f.Request(Dota, 4006, burstSteam));
        }

        var disabledEntries = f.Trace.GetSince(0).Where(e => e.Kind == "disabled" && e.SteamId == burstSteam).ToList();
        var unhandledShape = f.Trace.GetSince(0).First(e => e.Kind == "unhandled");
        check(disabledEntries.Count == 1 && disabledEntries[0].AppId == Dota && disabledEntries[0].Size == unhandledShape.Size && disabledEntries[0].PayloadBase64 == unhandledShape.PayloadBase64 && disabledEntries[0].Detail == unhandledShape.Detail, "disabled: 50 rapid calls from one player leave ONE throttled trace entry with the same fields as 'unhandled'");
        _ = traceStart;

        // ---- 4. other apps unaffected ------------------------------------------------------------------------------------------
        var sampleDuring = f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
        var otherBefore = f.Registry.OtherMessagesIn;
        for (uint i = 0; i < 100; i++)
        {
            f.Registry.Exchange(f.Context(50_000 + i, PlayerSteamId), f.Request(50_000 + i, 5, PlayerSteamId));
        }

        check(sampleDuring.Handled && f.Registry.GetCounters(Sample)!.MessagesIn >= 2 && f.Registry.GetCounters(9999) == null && f.Registry.GetCounters(50_000) == null
              && f.Registry.OtherMessagesIn == otherBefore + 100 && f.Trace.GetSince(0).Any(e => e.Kind == "unhandled" && e.AppId == 50_000), "other apps: the sample coordinator keeps answering; apps without a coordinator stay 'unhandled' and create no counter entries (one 'other' bucket)");

        // ---- 2. persistence over a simulated restart, DB failure leaves nothing changed -----------------------------------------
        var restarted = new GameCoordinatorSwitchService(f.Factory, NullLogger<GameCoordinatorSwitchService>.Instance);
        check(!restarted.IsEnabled(Dota) && restarted.IsEnabled(Sample) && restarted.GetChange(Dota)?.By == "alice", "persistence: a new switch over the same database (restart) reads 570 disabled, the rest enabled");
        var reenabledByRestart = restarted.Set(Dota, true, bob, "app 570 (Dota 2)");
        var third = new GameCoordinatorSwitchService(f.Factory, NullLogger<GameCoordinatorSwitchService>.Instance);
        check(reenabledByRestart.Changed && third.IsEnabled(Dota) && f.ScalarLong("SELECT Enabled FROM GameCoordinatorSettings WHERE AppId = 570") == 1, "persistence: re-enabling is persisted too");
        restarted.Set(Dota, false, alice, "app 570 (Dota 2)");

        f.Execute("DROP TABLE AdminAudit;");
        var auditBroken = f.Catalog.SetEnabled(Sample, false, alice);
        check(!auditBroken.Success && f.Switch.IsEnabled(Sample) && f.ScalarLong("SELECT COUNT(*) FROM GameCoordinatorSettings WHERE AppId = 4242") == 0, "audit: a failing audit write fails the toggle; the setting row is rolled back and the memory state unchanged");
        f.RecreateTables();
        f.Execute("DROP TABLE GameCoordinatorSettings;");
        var settingsBroken = f.Catalog.SetEnabled(Sample, false, alice);
        check(!settingsBroken.Success && f.Switch.IsEnabled(Sample), "persistence: a failing settings write answers success=false and changes nothing");
        var noTable = new GameCoordinatorSwitchService(f.Factory, NullLogger<GameCoordinatorSwitchService>.Instance);
        check(noTable.IsEnabled(Dota) && noTable.IsEnabled(Sample), "persistence: a database without the table starts with everything enabled (never blocks startup)");
        f.RecreateTables();

        // ---- 7. audit truncation and cap -----------------------------------------------------------------------------------------
        f.Audit.Record(new AdminActor(new string('n', 200), 5), "gc.test", new string('t', 500), new string('d', 500));
        var longRow = f.Audit.Recent(1)[0];
        check(longRow.ActorName.Length == 64 && longRow.Target.Length == 100 && longRow.Detail.Length == 200, "audit: actor name, target and detail are truncated (64/100/200)");
        f.Execute("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5200) INSERT INTO AdminAudit (AtUtc, ActorSteamId, ActorName, Action, Target, Detail) SELECT '2026-01-01T00:00:00.0000000Z', 1, 'bulk', 'bulk', 'bulk', 'bulk' FROM n;");
        var rowsBeforeCap = AuditCount();
        f.Switch.Set(Sample, false, alice, "app 4242 (Sample coordinator)");
        f.Switch.Set(Sample, true, alice, "app 4242 (Sample coordinator)");
        check(rowsBeforeCap > AdminAuditService.MaxRows && AuditCount() == AdminAuditService.MaxRows, $"audit: the table is capped at {AdminAuditService.MaxRows} rows inside the toggle's transaction");

        // ---- 8-ish: the actor of a web session ------------------------------------------------------------------------------------
        check(f.State.TryGetWebAdmin("tok-admin", out var adminName, out var adminSteam) && adminName == "alice" && adminSteam == PlayerSteamId
              && !f.State.TryGetWebAdmin("tok-user", out _, out _) && !f.State.TryGetWebAdmin("nope", out _, out _) && !f.State.TryGetWebAdmin(null, out _, out _), "actor: TryGetWebAdmin returns the administrator's name and steam id, and nobody else");

        // ---- 0. races -----------------------------------------------------------------------------------------------------------
        RunRaces(f, check, alice, bob);

        // ---- 5. re-enable ---------------------------------------------------------------------------------------------------------
        var enabledAgain = f.Catalog.SetEnabled(Dota, true, alice);
        var helloAfter = f.Registry.Exchange(f.Context(Dota, PlayerSteamId), f.Request(Dota, 4006, PlayerSteamId));
        var profileAfter = f.StatsStore.GetProfile(15892202);
        check(enabledAgain is { Success: true, Changed: true } && helloAfter.Handled && helloAfter.Messages.Count > 0 && f.Plugin.GetRuntimeInfo(Dota)!.Loaded, "re-enable: the next hello is answered again and the runtime is rebuilt lazily");
        check(profileBefore.AccountId == profileAfter.AccountId && profileAfter.AccountId == 15892202, "re-enable: durable state written before the disable is still there");
        check(f.Catalog.Get(Dota) is { Enabled: true, State: GcCatalogService.StateActive or GcCatalogService.StateIdle, ChangedBy: "alice" }, "catalog: the row of a re-enabled coordinator shows its state and who changed it");
        write("core checks done");
    }

    // A module whose top-level code throws makes the runtime generation unusable (IsReusable false): the host logs the original failure once, discards the entry,
    // does not retry the failed exchange, and rebuilds when the sources change (or after the backoff) without a restart.
    private static void RunInitFailure(Fixture f, Action<bool, string> check, Action<string> write)
    {
        const uint App = 4243;
        var logger = new CountingLogger<GameCoordinatorScriptPlugin>();
        var plugin = new GameCoordinatorScriptPlugin(new CheckEnvironment(Path.Combine(f.Work, "content")), logger, f.Trace);
        var folder = Path.Combine(f.GcRoot, App.ToString());
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "gc.json"), "{ \"appId\": 4243, \"name\": \"Init failure\" }");
        var main = Path.Combine(folder, "main.ts");
        File.WriteAllText(main, "const config: any = null;\nconfig.name;\nexport function handle(): boolean {\n    reply(1, new Uint8Array([1]), false);\n    return true;\n}\n");
        File.SetLastWriteTimeUtc(main, new DateTime(2026, 1, 1, 0, 0, 1, DateTimeKind.Utc));

        var first = plugin.Exchange(f.Context(App, PlayerSteamId), f.Request(App, 1, PlayerSteamId));
        var info = plugin.GetRuntimeInfo(App);
        var state = plugin.TestCacheState(App);
        check(!first.Handled && info is { ErrorCount: 1 } && info.LastError != null && !info.LastError.Contains("initializ", StringComparison.OrdinalIgnoreCase),
            $"init failure: the first call fails with the original script error ({info?.LastError})");
        check(!state.Cached && state.FailureRecorded && logger.Errors == 2, $"init failure: the entry is discarded and the failure is logged once more by the host ({logger.Errors} error log(s))");

        var again = plugin.Exchange(f.Context(App, PlayerSteamId), f.Request(App, 1, PlayerSteamId));
        check(!again.Handled && plugin.GetRuntimeInfo(App)!.ErrorCount == 1 && logger.Errors == 2, "init failure: the same sources are not rebuilt or retried inside the backoff and nothing is logged again");

        plugin.Tick();
        check(plugin.GetRuntimeInfo(App)!.ErrorCount == 1 && logger.Errors == 2, "init failure: the tick keeps the app id but does not rebuild inside the backoff");

        File.WriteAllText(main, "export function handle(): boolean {\n    reply(1, new Uint8Array([2, 3]), false);\n    return true;\n}\n\nexport function tick(): void {\n}\n");
        File.SetLastWriteTimeUtc(main, new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc));
        var fixedReply = plugin.Exchange(f.Context(App, PlayerSteamId), f.Request(App, 1, PlayerSteamId));
        check(fixedReply.Handled && fixedReply.Messages.Count == 1 && plugin.TestCacheState(App) is { Cached: true, FailureRecorded: false },
            "init failure: with changed sources the next call works without restarting the server");

        File.WriteAllText(main, "const config: any = null;\nconfig.other;\nexport function handle(): boolean {\n    return true;\n}\n\nexport function tick(): void {\n}\n");
        File.SetLastWriteTimeUtc(main, new DateTime(2026, 1, 1, 0, 0, 3, DateTimeKind.Utc));
        plugin.Tick();
        var tickState = plugin.TestCacheState(App);
        check(!tickState.Cached && tickState.FailureRecorded, "init failure: a failing tick discards the entry too and the app id stays in the tick set");
        File.WriteAllText(main, "export function handle(): boolean {\n    return true;\n}\n");
        File.SetLastWriteTimeUtc(main, new DateTime(2026, 1, 1, 0, 0, 4, DateTimeKind.Utc));
        plugin.Tick();
        check(plugin.TestCacheState(App) is { Cached: true, FailureRecorded: false }, "init failure: the next tick rebuilds the repaired sources");

        // No failure: the healthy Dota and sample coordinators keep their runtime and report no error.
        const uint Healthy = 4244;
        var healthy = Path.Combine(f.GcRoot, Healthy.ToString());
        Directory.CreateDirectory(healthy);
        File.WriteAllText(Path.Combine(healthy, "gc.json"), "{ \"appId\": 4244, \"name\": \"Healthy\" }");
        File.WriteAllText(Path.Combine(healthy, "main.ts"), "export function handle(): boolean {\n    reply(1, new Uint8Array([1]), false);\n    return true;\n}\n");
        var errorsBefore = logger.Errors;
        var okReply = plugin.Exchange(f.Context(Healthy, PlayerSteamId), f.Request(Healthy, 1, PlayerSteamId));
        var okSecond = plugin.Exchange(f.Context(Healthy, PlayerSteamId), f.Request(Healthy, 1, PlayerSteamId));
        check(okReply.Handled && okSecond.Handled && plugin.TestCacheState(Healthy) is { Cached: true, FailureRecorded: false } && logger.Errors == errorsBefore && plugin.GetRuntimeInfo(Healthy)!.ErrorCount == 0,
            "init failure: without a failure nothing changes (runtime kept, nothing recorded, nothing logged)");
        try { Directory.Delete(healthy, recursive: true); } catch { /* best effort */ }

        // Unload and a vanished catalog entry forget the pending rebuild of a discarded runtime.
        File.WriteAllText(main, "const config: any = null;\nconfig.third;\nexport function handle(): boolean {\n    return true;\n}\n");
        File.SetLastWriteTimeUtc(main, new DateTime(2026, 1, 1, 0, 0, 5, DateTimeKind.Utc));
        plugin.Exchange(f.Context(App, PlayerSteamId), f.Request(App, 1, PlayerSteamId));
        var recorded = plugin.TestCacheState(App).FailureRecorded;
        plugin.Unload(App);
        check(recorded && !plugin.TestCacheState(App).FailureRecorded, "init failure: Unload clears the pending rebuild");
        plugin.Reload(App);
        plugin.Exchange(f.Context(App, PlayerSteamId), f.Request(App, 1, PlayerSteamId));
        var recordedAgain = plugin.TestCacheState(App).FailureRecorded;
        try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        plugin.Tick();
        check(recordedAgain && !plugin.TestCacheState(App).FailureRecorded, "init failure: an app that left the catalog is forgotten by the tick");

        // A module whose first run (a tick) fails, hit by concurrent exchanges and ticks: one eviction, one host log, no exception escapes, and the repaired sources run afterwards.
        const uint Racing = 4245;
        var racingFolder = Path.Combine(f.GcRoot, Racing.ToString());
        Directory.CreateDirectory(racingFolder);
        File.WriteAllText(Path.Combine(racingFolder, "gc.json"), "{ \"appId\": 4245, \"name\": \"Racing\" }");
        var racingMain = Path.Combine(racingFolder, "main.ts");
        File.WriteAllText(racingMain, "const config: any = null;\nconfig.name;\nexport function handle(): boolean {\n    return true;\n}\n\nexport function tick(): void {\n}\n");
        File.SetLastWriteTimeUtc(racingMain, new DateTime(2026, 1, 1, 0, 0, 6, DateTimeKind.Utc));
        plugin.Exchange(f.Context(Racing, PlayerSteamId), f.Request(Racing, 1, PlayerSteamId)); // brings the app into the tick set (fails, discarded)
        var evictionsBefore = logger.Evictions;
        File.WriteAllText(racingMain, "const config: any = null;\nconfig.other;\nexport function handle(): boolean {\n    return true;\n}\n\nexport function tick(): void {\n}\n");
        File.SetLastWriteTimeUtc(racingMain, new DateTime(2026, 1, 1, 0, 0, 7, DateTimeKind.Utc));
        var escaped = 0;
        using (var gate = new Barrier(8))
        {
            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                try
                {
                    gate.SignalAndWait();
                    for (var n = 0; n < 5; n++)
                    {
                        if (i % 2 == 0) plugin.Tick();
                        else plugin.Exchange(f.Context(Racing, PlayerSteamId), f.Request(Racing, 1, PlayerSteamId));
                    }
                }
                catch { Interlocked.Increment(ref escaped); }
            })).ToList();
            threads.ForEach(t => t.Start());
            check(threads.All(t => t.Join(TimeSpan.FromSeconds(60))), "init failure: concurrent exchanges and ticks on a failing module finish");
        }

        var racingState = plugin.TestCacheState(Racing);
        check(escaped == 0 && logger.Evictions - evictionsBefore == 1 && !racingState.Cached && racingState.FailureRecorded,
            $"init failure: concurrent callers cause one eviction and one host log, nothing escapes ({logger.Evictions - evictionsBefore} eviction log(s), {escaped} escaped)");
        File.WriteAllText(racingMain, "export function handle(): boolean {\n    return true;\n}\n\nexport function tick(): void {\n}\n");
        File.SetLastWriteTimeUtc(racingMain, new DateTime(2026, 1, 1, 0, 0, 8, DateTimeKind.Utc));
        plugin.Tick();
        check(plugin.TestCacheState(Racing) is { Cached: true, FailureRecorded: false }, "init failure: the repaired module runs again after the race");
        try { Directory.Delete(racingFolder, recursive: true); } catch { /* best effort */ }
        write("init failure checks done");
    }

    private sealed class CountingLogger<T> : ILogger<T>
    {
        public int Errors;
        public int Evictions;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Interlocked.Increment(ref Errors);
            if (logLevel >= LogLevel.Error && formatter(state, exception).Contains("initialization failed", StringComparison.Ordinal)) Interlocked.Increment(ref Evictions);
        }
    }

    // The HTTP gating of the admin page (anonymous, non-admin, CSRF, body cap) lives in GcSwitchSelfCheck.Http.cs.
    static partial void RunHttp(Fixture f, Action<bool, string> check, Action<string> write);

    private static void RunRaces(Fixture f, Action<bool, string> check, AdminActor alice, AdminActor bob)
    {
        // Races are driven on the sample coordinator while 570 is disabled (no real Dota script runs in the tick).
        f.Catalog.SetEnabled(Sample, true, alice);

        // (a) toggle with an exchange in flight: Set waits for THAT message only, the runtime is then gone, new messages get nothing.
        f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 1;
        f.Plugin.TestHook = (name, app) =>
        {
            if (name == "in-flight" && app == Sample && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(20));
            }
        };
        ApiGCExchangeResponse? inFlightReply = null;
        var worker = new Thread(() => inFlightReply = f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId))) { IsBackground = true };
        worker.Start();
        check(entered.Wait(TimeSpan.FromSeconds(20)), "race a: a message is in flight inside the script");
        GcSwitchResult? toggleResult = null;
        var toggler = new Thread(() => toggleResult = f.Catalog.SetEnabled(Sample, false, alice)) { IsBackground = true };
        toggler.Start();
        SpinWait.SpinUntil(() => !f.Switch.IsEnabled(Sample), TimeSpan.FromSeconds(15));
        Thread.Sleep(300);
        check(toggler.IsAlive && !f.Switch.IsEnabled(Sample), "race a: the switch is already off but Set waits for the message in flight");
        var duringWait = f.Registry.Exchange(f.Context(Sample, OtherSteamId), f.Request(Sample, 1, OtherSteamId));
        check(!duringWait.Handled && duringWait.Messages.Count == 0, "race a: a second message while Set waits gets no answer");
        release.Set();
        check(worker.Join(TimeSpan.FromSeconds(20)) && toggler.Join(TimeSpan.FromSeconds(20)) && inFlightReply is { Handled: true } && toggleResult is { Success: true, Changed: true }, "race a: the message in flight finishes normally, then the toggle completes");
        check(f.Plugin.GetRuntimeInfo(Sample)!.Loaded == false && !f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId)).Handled, "race a: the runtime is disposed and later messages get Handled=false");

        // (b) gate passed -> Unload completes -> lazy build: nothing is built, no script runs.
        f.Catalog.SetEnabled(Sample, true, alice);
        var okBefore = f.Plugin.GetRuntimeInfo(Sample)!.LastOkAtUtc;
        using var gatePassed = new ManualResetEventSlim(false);
        using var releaseBuild = new ManualResetEventSlim(false);
        var armedB = 1;
        f.Plugin.TestHook = (name, app) =>
        {
            if (name == "before-runtime" && app == Sample && Interlocked.CompareExchange(ref armedB, 0, 1) == 1)
            {
                gatePassed.Set();
                releaseBuild.Wait(TimeSpan.FromSeconds(20));
            }
        };
        ApiGCExchangeResponse? lateReply = null;
        var late = new Thread(() => lateReply = f.Plugin.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId))) { IsBackground = true };
        late.Start();
        check(gatePassed.Wait(TimeSpan.FromSeconds(20)), "race b: an exchange passed the gate and waits before the lazy build");
        var disableDuring = f.Catalog.SetEnabled(Sample, false, alice);
        releaseBuild.Set();
        check(late.Join(TimeSpan.FromSeconds(20)) && disableDuring.Changed && lateReply is { Handled: false } && f.Plugin.GetRuntimeInfo(Sample) is { Loaded: false } && f.Plugin.GetRuntimeInfo(Sample)!.LastOkAtUtc == okBefore,
            "race b: after the unload the late exchange builds no runtime and runs no script");

        // (b2) the same for a tick that already took its key snapshot.
        f.Catalog.SetEnabled(Sample, true, alice);
        f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
        using var tickSnapshot = new ManualResetEventSlim(false);
        using var releaseTick = new ManualResetEventSlim(false);
        var armedT = 1;
        f.Plugin.TestHook = (name, app) =>
        {
            if (name == "tick-snapshot" && app == Sample && Interlocked.CompareExchange(ref armedT, 0, 1) == 1)
            {
                tickSnapshot.Set();
                releaseTick.Wait(TimeSpan.FromSeconds(20));
            }
        };
        var ticker = new Thread(() => f.Plugin.Tick()) { IsBackground = true };
        ticker.Start();
        check(tickSnapshot.Wait(TimeSpan.FromSeconds(20)) && f.Plugin.GetRuntimeInfo(Sample)!.Loaded, "race b: a tick took its snapshot while the runtime was loaded");
        f.Catalog.SetEnabled(Sample, false, alice);
        releaseTick.Set();
        check(ticker.Join(TimeSpan.FromSeconds(20)) && f.Plugin.GetRuntimeInfo(Sample)!.Loaded == false, "race b: the tick that already had the key does not rebuild a disabled coordinator");
        f.Plugin.TestHook = null;

        // (c) 20 parallel toggles (two administrators, double clicks): the database, the memory and the last audit row agree.
        f.Catalog.SetEnabled(Sample, true, alice);
        var auditBefore = f.ScalarLong("SELECT COALESCE(MAX(Id), 0) FROM AdminAudit");
        var changed = 0;
        var errors = new List<Exception>();
        var threads = Enumerable.Range(0, 20).Select(i => new Thread(() =>
        {
            try
            {
                var result = f.Catalog.SetEnabled(Sample, i % 2 == 0, i % 3 == 0 ? bob : alice);
                if (result.Changed) Interlocked.Increment(ref changed);
            }
            catch (Exception ex)
            {
                lock (errors) errors.Add(ex);
            }
        }) { IsBackground = true }).ToList();
        threads.ForEach(t => t.Start());
        var allJoined = threads.All(t => t.Join(TimeSpan.FromSeconds(60)));
        var settingRow = f.ScalarLong("SELECT Enabled FROM GameCoordinatorSettings WHERE AppId = 4242");
        var newAuditRows = f.ScalarLong($"SELECT COUNT(*) FROM AdminAudit WHERE Id > {auditBefore} AND Action IN ('gc.enable', 'gc.disable')");
        var lastAction = f.Audit.Recent(1)[0].Action;
        check(allJoined && errors.Count == 0 && (settingRow == 1) == f.Switch.IsEnabled(Sample) && newAuditRows == changed && lastAction == (f.Switch.IsEnabled(Sample) ? "gc.enable" : "gc.disable"),
            $"race c: 20 parallel toggles end consistent (database {settingRow} == memory {f.Switch.IsEnabled(Sample)}, {changed} effective change(s) == {newAuditRows} audit row(s), last row '{lastAction}')");
        check(f.Plugin.GetRuntimeInfo(Sample)!.Loaded == false, "race c: no runtime was left behind by the parallel toggles");

        // (d) queued events of a disabled app are purged; later pushes are not queued; delivery filters a stray one.
        f.Catalog.SetEnabled(Dota, true, alice);
        f.Catalog.SetEnabled(Sample, true, alice);
        f.ClearEvents();
        f.EnqueuePush(Dota, PlayerSteamId, 9101);
        f.EnqueuePush(Dota, PlayerSteamId, 9102);
        f.EnqueuePush(Sample, PlayerSteamId, 9103);
        check(f.GcEventCount(Dota) == 2 && f.GcEventCount(Sample) == 1, "race d: three events are queued while both coordinators are enabled");
        f.Catalog.SetEnabled(Dota, false, alice);
        check(f.GcEventCount(Dota) == 0 && f.GcEventCount(Sample) == 1, "race d: disabling 570 purges its queued events and leaves the other app's");
        f.EnqueuePush(Dota, PlayerSteamId, 9104);
        check(f.GcEventCount(Dota) == 0, "race d: a push enqueued after the disable is not added");
        f.InjectRawGcEvent(Dota, PlayerSteamId, 9105);
        var delivered = f.State.PollEvents("tok-player", "0").Events.Where(e => e.Type == "gc_message").Select(e => (e.AppId, e.MessageType)).ToList();
        check(delivered.Contains((Sample, 9103u)) && !delivered.Any(e => e.AppId == Dota), "race d: delivery skips a stray event of a disabled app and delivers the others");
        f.ClearEvents();

        // (e) lock order: an exchange runs inside the state lock while Set runs: no deadlock, both finish.
        f.Catalog.SetEnabled(Sample, true, alice);
        f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
        using var insideState = new ManualResetEventSlim(false);
        using var releaseState = new ManualResetEventSlim(false);
        var armedE = 1;
        f.Plugin.TestHook = (name, app) =>
        {
            if (name == "in-flight" && app == Sample && Interlocked.CompareExchange(ref armedE, 0, 1) == 1)
            {
                insideState.Set();
                releaseState.Wait(TimeSpan.FromSeconds(20));
            }
        };
        var holder = new Thread(() =>
        {
            lock (f.StateSync)
            {
                f.Registry.Exchange(f.Context(Sample, PlayerSteamId), f.Request(Sample, 1, PlayerSteamId));
            }
        }) { IsBackground = true };
        holder.Start();
        check(insideState.Wait(TimeSpan.FromSeconds(20)), "race e: an exchange is running inside the state lock");
        GcSwitchResult? underLock = null;
        var setter = new Thread(() => underLock = f.Catalog.SetEnabled(Sample, false, bob)) { IsBackground = true };
        setter.Start();
        SpinWait.SpinUntil(() => !f.Switch.IsEnabled(Sample), TimeSpan.FromSeconds(15));
        var guard = Task.Run(() => { releaseState.Set(); return holder.Join(TimeSpan.FromSeconds(20)) && setter.Join(TimeSpan.FromSeconds(20)); });
        check(guard.Wait(TimeSpan.FromSeconds(50)) && guard.Result && underLock is { Success: true, Changed: true }, "race e: Set while an exchange holds the state lock completes after its release (no deadlock, guard 20 s)");
        f.Plugin.TestHook = null;
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    internal sealed class Fixture
    {
        public string Work { get; }
        public string GcRoot { get; }
        public TestSteamDbFactory Factory { get; }
        public GameCoordinatorTraceService Trace { get; } = new();
        public GameCoordinatorSwitchService Switch { get; }
        public AdminAuditService Audit { get; }
        public GameCoordinatorScriptPlugin Plugin { get; }
        public GameCoordinatorPluginRegistry Registry { get; }
        public SteamApiStateService State { get; }
        public GcCatalogService Catalog { get; }
        public DotaStatsStore StatsStore { get; }
        public object StateSync { get; } = new();

        public Fixture(string work)
        {
            Work = work;
            GcRoot = Path.Combine(work, "content", "GC");
            Directory.CreateDirectory(GcRoot);
            var source = Path.Combine(ResolveSourceRoot(), "GC", "570");
            CopyDirectory(source, Path.Combine(GcRoot, "570"));
            var sample = Path.Combine(GcRoot, "4242");
            Directory.CreateDirectory(sample);
            File.WriteAllText(Path.Combine(sample, "gc.json"), "{ \"appId\": 4242, \"name\": \"Sample coordinator\" }");
            File.WriteAllText(Path.Combine(sample, "main.ts"), "export async function handle(): Promise<boolean> {\n    reply(1, new Uint8Array([1, 2, 3]), false);\n    return true;\n}\n\nexport function tick(): void {\n}\n");

            Factory = new TestSteamDbFactory(Path.Combine(work, "steam.db"));
            using (var context = Factory.CreateDbContext())
            {
                context.Database.EnsureCreated();
                DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
            }

            Switch = new GameCoordinatorSwitchService(Factory, NullLogger<GameCoordinatorSwitchService>.Instance);
            Audit = new AdminAuditService(Factory);
            Plugin = new GameCoordinatorScriptPlugin(new CheckEnvironment(Path.Combine(work, "content")), NullLogger<GameCoordinatorScriptPlugin>.Instance, Trace, null, Switch);
            Registry = new GameCoordinatorPluginRegistry(new IGameCoordinatorPlugin[] { Plugin }, Trace, new GameCoordinatorMessageDecoder(new GameCoordinatorProtoCodec()), Switch);

            var dotaDb = Path.Combine(work, "dota.db");
            StatsStore = new DotaStatsStore(dotaDb, _ => null);
            DotaGcRuntimeServices.StatsStore = StatsStore;
            DotaGcRuntimeServices.GuildStore = new DotaGuildStore(dotaDb, _ => null);
            DotaGcRuntimeServices.InventoryProvider = steamId => new ApiDotaRuntimeInventory { SteamId = steamId };
            DotaGcRuntimeServices.ClientVersionProvider = () => 6860;
            DotaGcRuntimeServices.PendingMessageQueued = (_, _) => { };

            State = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
            SetField("_sync", StateSync);
            SetField("_sessions", new Dictionary<string, ApiSession>(StringComparer.Ordinal));
            SetField("_events", new List<ApiQueuedEvent>());
            SetField("_flushSignal", new ManualResetEventSlim(false));
            SetField("_presenceTimeout", TimeSpan.FromSeconds(90));
            SetField("_sessionTimeout", TimeSpan.FromMinutes(30));
            SetField("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
            SetField("_gameServerLeases", new Dictionary<ulong, DateTime>());
            SetField("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
            SetField("_logger", NullLogger<SteamApiStateService>.Instance);
            SetField("_state", new ApiState());
            SetField("_nextEventSequence", 1000L);
            SetField("_gcSwitch", Switch);
            SetField("_gameCoordinatorPlugins", Registry);
            SetField("_gameCoordinatorTrace", Trace);
            Catalog = new GcCatalogService(new IGameCoordinatorDescriptorSource[] { Plugin }, Registry, Switch, Trace, State, NullLogger<GcCatalogService>.Instance);
            AddWebSession("tok-player", "player", PlayerSteamId, admin: false, webSession: false);
            AddWebSession("tok-admin", "alice", PlayerSteamId, admin: true);
            AddWebSession("tok-user", "carol", OtherSteamId, admin: false);
        }

        private void SetField(string name, object value) =>
            typeof(SteamApiStateService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(State, value);

        private T GetField<T>(string name) =>
            (T)typeof(SteamApiStateService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(State)!;

        public GameCoordinatorContext Context(uint appId, ulong steamId) => new()
        {
            AppId = appId,
            SteamId = steamId,
            AccountId = (uint)(steamId & 0xFFFFFFFF),
            PersonaName = "check",
            ClientIp = "127.0.0.1"
        };

        public ApiGCExchangeRequest Request(uint appId, uint messageType, ulong steamId) => new()
        {
            AppId = appId,
            MessageType = messageType,
            BodyBase64 = string.Empty,
            SteamId = steamId
        };

        public void AddWebSession(string token, string username, ulong steamId, bool admin, bool webSession = true)
        {
            lock (StateSync)
            {
                var state = GetField<ApiState>("_state");
                if (webSession)
                {
                    state.WebAccounts[username] = new ApiWebAccount { Username = username, SteamId = steamId, IsAdmin = admin };
                }

                GetField<Dictionary<string, ApiSession>>("_sessions")[token] = new ApiSession
                {
                    AccessToken = token,
                    SteamId = steamId,
                    WebSession = webSession,
                    ProcessRole = "client",
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                    LastSeenUtc = DateTime.UtcNow
                };
            }
        }

        public void EnqueuePush(uint appId, ulong recipient, uint messageType)
        {
            typeof(SteamApiStateService).GetMethod("EnqueueGcMessageEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(State, new object[] { recipient, new ApiGCMessage { AppId = appId, MessageType = messageType, PayloadBase64 = "AQID", Protobuf = true } });
        }

        public void InjectRawGcEvent(uint appId, ulong recipient, uint messageType)
        {
            lock (StateSync)
            {
                GetField<List<ApiQueuedEvent>>("_events").Add(new ApiQueuedEvent
                {
                    Sequence = DateTime.UtcNow.Ticks,
                    RecipientSteamId = recipient,
                    Event = new ApiEvent { Type = "gc_message", AppId = appId, MessageType = messageType, PayloadBase64 = "AQID", Protobuf = true }
                });
            }
        }

        public int GcEventCount(uint appId)
        {
            lock (StateSync)
            {
                return GetField<List<ApiQueuedEvent>>("_events").Count(e => e.Event.Type == "gc_message" && e.Event.AppId == appId);
            }
        }

        public void ClearEvents()
        {
            lock (StateSync)
            {
                GetField<List<ApiQueuedEvent>>("_events").Clear();
            }
        }

        public long ScalarLong(string sql)
        {
            using var context = Factory.CreateDbContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
        }

        public void Execute(string sql)
        {
            using var context = Factory.CreateDbContext();
            var connection = (SqliteConnection)context.Database.GetDbConnection();
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        /// <summary>Re-creates the two tables after a check dropped one (the schema version is already 8, so the step is forced).</summary>
        public void RecreateTables()
        {
            using var context = Factory.CreateDbContext();
            context.Database.ExecuteSqlRaw("UPDATE SchemaVersions SET Version = 6 WHERE Component = 'steam-core';");
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
        }

        private static string ResolveSourceRoot()
        {
            var current = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (current != null)
            {
                if (Directory.Exists(Path.Combine(current.FullName, "GC", "570"))) return current.FullName;
                var nested = Path.Combine(current.FullName, "SKYNET server");
                if (Directory.Exists(Path.Combine(nested, "GC", "570"))) return nested;
                current = current.Parent;
            }

            throw new DirectoryNotFoundException("GC/570 was not found next to the server");
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }

            foreach (var directory in Directory.EnumerateDirectories(source))
            {
                var name = Path.GetFileName(directory);
                if (name is "node_modules" or "tools" or "tests")
                {
                    continue;
                }

                CopyDirectory(directory, Path.Combine(target, name));
            }
        }
    }

    internal sealed class TestSteamDbFactory : IDbContextFactory<SteamDbContext>
    {
        private readonly DbContextOptions<SteamDbContext> _options;

        public TestSteamDbFactory(string path)
        {
            _options = new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        }

        public SteamDbContext CreateDbContext() => new(_options);
    }

    private sealed class CheckEnvironment : IHostEnvironment
    {
        public CheckEnvironment(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
            ContentRootFileProvider = new PhysicalFileProvider(contentRootPath);
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "SKYNET server";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
