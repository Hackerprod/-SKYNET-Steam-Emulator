using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SKYNET_server.Models;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Updates;

/// <summary>
/// `--verify-updates`: the game update feature on temporary folders with a fake steamcmd (no network, no real steamcmd, nothing outside the
/// scratch folder): parsing of the real recorded steamcmd/acf/steam.inf fixtures, detection, the refusals before a start, the phases and the
/// cancel/commit rule, failure classification, the steamcmd gate shared with the Workshop, the admin pages through the real Razor pipeline.
/// </summary>
public static partial class GameUpdateSelfCheck
{
    private const long Gib = 1024L * 1024 * 1024;
    private static readonly AdminActor Alice = new("alice", 76561197960287930UL);

    public static bool Run(Action<string> write)
    {
        var failures = 0;
        void Check(bool ok, string name)
        {
            write($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, "skynet-verify-updates-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            RunParsing(work, Check);
            RunConfig(Check);
            RunSharedResolver(work, Check);
            RunService(work, Check);
            RunTruth(work, Check);
            RunDiskProgress(work, Check);
            RunGateWithWorkshop(work, Check);
            RunRealRunner(work, Check);
            RunHttp(work, Check);
        }
        catch (Exception ex)
        {
            Check(false, "self-check crashed: " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        write(failures == 0 ? "Game updates self-check: PASS" : $"Game updates self-check: FAIL ({failures})");
        return failures == 0;
    }

    internal static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", "UpdateFixtures", name);

    // ---- doubles -----------------------------------------------------------------------------------

    /// <summary>A steamcmd stand-in driven by the test: lines and results are queued; every line is drained before the abort flag is polled (worst case for the commit rule).</summary>
    internal sealed class ScriptedRunner : IWorkshopProcessRunner
    {
        public BlockingCollection<object> Queue { get; } = new();
        public List<WorkshopProcessRequest> Requests { get; } = new();
        public volatile bool Paused;
        public bool Started { get { lock (Requests) return Requests.Count > 0; } }
        public Action<WorkshopProcessRequest>? OnStart { get; set; }

        /// <summary>What Steam "publishes" for the check the service runs right after an update; null leaves such a run to the queue like any other.</summary>
        public string? PostUpdateCheckText { get; set; }
        public int PostUpdateChecks { get; private set; }

        public WorkshopProcessResult Run(WorkshopProcessRequest request)
        {
            lock (Requests)
            {
                if (PostUpdateCheckText != null && request.Arguments.Contains("+app_info_print") && Requests.Any(r => r.Arguments.Contains("+app_update")))
                {
                    PostUpdateChecks++;
                    foreach (var line in PostUpdateCheckText.Split('\n')) request.OnLine?.Invoke(line);
                    return new WorkshopProcessResult(0, false, false, string.Empty);
                }

                Requests.Add(request);
            }


            OnStart?.Invoke(request);
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(60))
            {
                while (Queue.TryTake(out var item))
                {
                    switch (item)
                    {
                        case string line:
                            request.OnLine?.Invoke(line);
                            break;
                        case ManualResetEventSlim pause:
                            Paused = true;
                            pause.Wait(TimeSpan.FromSeconds(20));
                            Paused = false;
                            break;
                        case WorkshopProcessResult result:
                            return result;
                        case Exception failure:
                            throw failure;
                    }
                }

                if (request.ShouldAbort?.Invoke() == true)
                {
                    return new WorkshopProcessResult(null, false, true, string.Empty);
                }

                Thread.Sleep(5);
            }

            return new WorkshopProcessResult(null, true, false, "fake runner expired");
        }

        public void Lines(params string[] lines) { foreach (var l in lines) Queue.Add(l); }
        public void Finish(int exit = 0, string tail = "") => Queue.Add(new WorkshopProcessResult(exit, false, false, tail));
    }

    internal sealed class Rig
    {
        public string Dir { get; }
        public string Root { get; }
        public string SteamCmd { get; }
        public string DataRoot { get; }
        public string InnerAcf => Path.Combine(Root, "steamapps", "appmanifest_570.acf");
        public string OuterAcf => Path.Combine(Dir, "steamapps", "appmanifest_570.acf");
        public string SteamInf => Path.Combine(Root, "game", "dota", "steam.inf");
        public ScriptedRunner Runner { get; } = new();
        public SteamCmdGate Gate { get; } = new();
        public GameUpdateService Service { get; }
        public GameUpdateStore Store { get; }
        public long Free { get; set; } = 500 * Gib;
        public int Live { get; set; }
        public GameProcessScan Scan { get; set; } = new(false, false);
        public GameProcessScan SteamCmdScan { get; set; } = new(false, false);
        public int AfterUpdateCalls { get; private set; }
        public int CatalogCalls { get; private set; }
        public Func<ApiDotaItemImportResult> Catalog { get; set; } = () => new ApiDotaItemImportResult { Success = true, ItemCount = 13709, HeroCount = 124 };
        public List<string> Audit { get; } = new();
        public DateTime Clock { get; set; } = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        public CancellationTokenSource Stopping { get; } = new();
        public Action<AdminActor, string, string, string>? Forward { get; set; }

        public Rig(string work, string name, double minFreeGb = 10, bool withOuter = true, bool withSteamCmd = true, Func<string, GameUpdateOptions>? options = null)
        {
            Dir = Path.GetFullPath(Path.Combine(work, name));
            Root = Path.Combine(Dir, "steamapps", "common", "dota 2 beta");
            Directory.CreateDirectory(Path.Combine(Root, "game", "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(Root, "game", "dota"));
            Directory.CreateDirectory(Path.Combine(Root, "steamapps"));
            File.WriteAllText(Path.Combine(Root, "game", "bin", "win64", "dota2.exe"), "MZ fake");
            File.Copy(FixturePath("steam.inf"), SteamInf);
            File.Copy(FixturePath("appmanifest_570_inner.acf"), InnerAcf);
            if (withOuter)
            {
                File.Copy(FixturePath("appmanifest_570_outer.acf"), OuterAcf);
            }

            var steamCmdDirectory = Path.Combine(Dir, "steamcmd");
            Directory.CreateDirectory(steamCmdDirectory);
            SteamCmd = Path.Combine(steamCmdDirectory, "steamcmd.exe");
            if (withSteamCmd)
            {
                File.WriteAllText(SteamCmd, "fake");
            }

            Runner.PostUpdateCheckText = File.ReadAllText(FixturePath("app_info_print_570.txt"));
            DataRoot = Path.Combine(Dir, "data");
            Store = new GameUpdateStore(DataRoot);
            var o = options?.Invoke(SteamCmd) ?? new GameUpdateOptions { SteamCmdPath = SteamCmd, MinFreeGB = minFreeGb };
            Service = new GameUpdateService(o, Runner, Gate, Store, new FakeProbe(this), () => Root, () => Live,
                () =>
                {
                    AfterUpdateCalls++;
                    return DotaSteamInfReader.TryReadClientVersion(Root, out var v, out _, out _) ? v : null;
                },
                (actor, action, target, detail) => { Audit.Add($"{actor.Name}|{action}|{target}|{detail}"); Forward?.Invoke(actor, action, target, detail); },
                _ => Free, () => Clock, null, Stopping.Token,
                refreshCatalog: () => { CatalogCalls++; return Catalog(); });
        }

        private sealed class FakeProbe : IGameProcessProbe
        {
            private readonly Rig _rig;
            public FakeProbe(Rig rig) => _rig = rig;
            public GameProcessScan Scan(string installRoot, string exeRelativePath) => _rig.Scan;
            public GameProcessScan ScanProcess(string exePath) => _rig.SteamCmdScan;
        }

        public void WriteInnerBuild(ulong build) =>
            File.WriteAllText(InnerAcf, File.ReadAllText(InnerAcf).Replace("27105673", build.ToString(), StringComparison.Ordinal));

        public void WriteClientVersion(uint version) =>
            File.WriteAllText(SteamInf, File.ReadAllText(SteamInf).Replace("ClientVersion=7007", "ClientVersion=" + version, StringComparison.Ordinal));

        public bool Wait(Func<bool> condition, int milliseconds = 8000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < milliseconds)
            {
                if (condition()) return true;
                Thread.Sleep(10);
            }

            return condition();
        }

        public bool Idle() => Wait(() => Service.CurrentJob == null || Service.CurrentJob.IsCompleted, 10000) && Wait(() => !Gate.IsBusy, 5000);
    }

    // ---- parsing -----------------------------------------------------------------------------------

    private static void RunParsing(string work, Action<bool, string> check)
    {
        var real = File.ReadAllText(FixturePath("app_info_print_570.txt"));
        check(GameUpdateService.TryParseLatest(real, out var build, out var time) && build == 27133699 && time == 1796354022,
            "app_info: the real recorded steamcmd output gives the public buildid 27133699 and timeupdated 1796354022 (the banner, the AppID line and the localized trailer are ignored)");
        check(!GameUpdateService.TryParseLatest(string.Empty, out _, out _) && !GameUpdateService.TryParseLatest("Steam Console Client\nLoading Steam API...OK\n", out _, out _)
              && !GameUpdateService.TryParseLatest("\"570\"\n{\n\t\"common\"\n\t{\n\t\t\"name\"\t\t\"Dota 2\"\n", out _, out _),
            "app_info: empty output, a banner only and a truncated block are 'no result', not an error");
        check(!GameUpdateService.TryParseLatest("\"570\"\n{\n\t\"depots\"\n\t{\n\t\t\"branches\"\n\t\t{\n\t\t\t\"beta\"\n\t\t\t{\n\t\t\t\t\"buildid\"\t\t\"5\"\n\t\t\t}\n\t\t}\n\t}\n}\n", out _, out _)
              && !GameUpdateService.TryParseLatest("\"570\"\n{\n\t\"depots\"\n\t{\n\t\t\"branches\"\n\t\t{\n\t\t\t\"public\"\n\t\t\t{\n\t\t\t\t\"buildid\"\t\t\"abc\"\n\t\t\t}\n\t\t}\n\t}\n}\n", out _, out _),
            "app_info: a private branch alone, or a non-numeric buildid, is no result");
        check(GameUpdateService.TryParseLatest("noise\n\"570\"\n{\n\t\"depots\"\n\t{\n\t\t\"branches\"\n\t\t{\n\t\t\t\"public\"\n\t\t\t{\n\t\t\t\t\"buildid\"\t\t\"9\"\n\t\t\t\t\"buildid\"\t\t\"11\"\n\t\t\t}\n\t\t}\n\t}\n}\ntrailing text \"x\" { \n", out var dup, out var noTime) && dup == 11 && noTime == 0,
            "app_info: duplicate keys (last wins), a missing timeupdated (0) and trailing text are tolerated");
        var bomb = "\"570\"\n{\n" + string.Concat(Enumerable.Repeat("\"a\"\n{\n", 200)) + new string('}', 201) + "\n";
        check(!ValveKeyValues.TryParse(bomb, out _, out _) && !ValveKeyValues.TryParse(new string('x', ValveKeyValues.MaxChars + 1), out _, out _), "kv: a 200-deep nesting and an over-size text are refused");

        check(GameUpdateService.TryParseDepots(real, out var realDepots) && realDepots.Count >= 8 && realDepots["373301"] == "2413546771360826515" && realDepots["373303"] == "9052021287888054787"
              && !realDepots.ContainsKey("228983") && !realDepots.ContainsKey("overridescddb") && !realDepots.ContainsKey("branches") && !realDepots.ContainsKey("workshopdepot") && realDepots.Keys.All(k => k.All(char.IsDigit)),
            "depots: the real app_info_print gives each depot's public manifest; keys that are not depots (overridescddb, markdlcdepots, workshopdepot, branches) and depots without a public manifest are skipped");
        string Depots(string body) => "\"570\"\n{\n\t\"depots\"\n\t{\n" + body + "\t}\n}\n";
        string Depot(string id, string gid) => $"\t\t\"{id}\"\n\t\t{{\n\t\t\t\"manifests\"\n\t\t\t{{\n\t\t\t\t\"public\"\n\t\t\t\t{{\n\t\t\t\t\t\"gid\"\t\t\"{gid}\"\n\t\t\t\t}}\n\t\t\t}}\n\t\t}}\n";
        check(GameUpdateService.TryParseDepots(Depots(Depot("1", "5") + "\t\t\"2\"\n\t\t{\n\t\t\t\"config\"\n\t\t\t{\n\t\t\t}\n\t\t}\n"), out var two) && two.Count == 1 && two["1"] == "5"
              && !GameUpdateService.TryParseDepots(Depots(string.Empty), out _) && !GameUpdateService.TryParseDepots("garbage", out _),
            "depots: a depot without manifests is ignored; no depots at all, or garbage, is 'no snapshot'");
        check(!GameUpdateService.TryParseDepots(Depots(Depot("1", "12x")), out var bad1) && bad1.Count == 0
              && !GameUpdateService.TryParseDepots(Depots(Depot("1", new string('9', 21))), out _)
              && !GameUpdateService.TryParseDepots(Depots(Depot("12345678901", "5")), out var wrongKey) && wrongKey.Count == 0
              && GameUpdateService.TryParseDepots(Depots(string.Concat(Enumerable.Range(1, 64).Select(i => Depot(i.ToString(), "7")))), out var sixtyFour) && sixtyFour.Count == 64
              && !GameUpdateService.TryParseDepots(Depots(string.Concat(Enumerable.Range(1, 70).Select(i => Depot(i.ToString(), "7")))), out var seventy) && seventy.Count == 0,
            "depots: a non-decimal or over-long manifest id refuses the snapshot; 64 depots are taken and 70 are refused whole, never truncated");
        var history = new GameUpdateState();
        for (ulong b = 1; b <= 6; b++) history.RecordDepots(b, new Dictionary<string, string> { ["1"] = b.ToString() });
        history.RecordDepots(4, new Dictionary<string, string> { ["1"] = "40" });
        check(history.DepotHistory.Select(h => h.BuildId).SequenceEqual(new ulong[] { 3, 5, 6, 4 }) && history.DepotsOf(4)!["1"] == "40" && history.DepotsOf(1) == null && history.DepotsOf(5)!["1"] == "5",
            "depots: the history keeps the last 4 builds and a build seen again is replaced, not duplicated");

        var inner = File.ReadAllText(FixturePath("appmanifest_570_inner.acf"));
        var outer = File.ReadAllText(FixturePath("appmanifest_570_outer.acf"));
        check(GameUpdateService.TryParseAcf(inner, out var innerBuild) && innerBuild == 27105673 && GameUpdateService.TryParseAcf(outer, out var outerBuild) && outerBuild == 27133699,
            "acf: the real inner (steamcmd) and outer (Steam library) manifests give 27105673 and 27133699");
        check(!GameUpdateService.TryParseAcf("\"AppState\"\n{\n\"buildid\"\t\"0\"\n}", out _) && !GameUpdateService.TryParseAcf("\"AppState\"\n{\n}", out _) && !GameUpdateService.TryParseAcf("garbage", out _),
            "acf: build 0, no build and garbage are 'unknown'");

        var rig = new Rig(work, "parse");
        var (innerPath, outerPath) = GameUpdateService.AcfPaths(rig.Root, 570);
        check(innerPath == rig.InnerAcf && outerPath == rig.OuterAcf, "acf: the inner path is <root>\\steamapps and the outer one <library>\\steamapps (the folder above 'common')");
        var detached = Path.Combine(work, "parse", "elsewhere", "dota");
        check(GameUpdateService.AcfPaths(detached, 570).Outer.Length == 0, "acf: a folder that is not under steamapps\\common has no library manifest");
        check(DotaSteamInfReader.TryReadClientVersion(rig.Root, out var version, out _, out _) && version == 7007 && DotaSteamInfReader.TryReadVersionDate(rig.Root, out var date) && date == new DateTime(2026, 12, 3),
            "steam.inf: the real file gives ClientVersion 7007 and VersionDate Dec 03 2026");

        // Both manifests, disagreement, which one is used.
        var snapshot = rig.Service.GetSnapshot(570);
        check(snapshot.InstalledInner == 27105673 && snapshot.InstalledOuter == 27133699 && snapshot.InstalledDiffer && snapshot.InstalledUsed == 27133699 && snapshot.InstalledUsedSource == "outer"
              && snapshot.SteamInfVersion == 7007 && snapshot.SteamManaged && snapshot.Warnings.Any(w => w.Contains("disagree") && w.Contains("Detection uses the one the Steam client wrote")) && snapshot.Warnings.Any(w => w.Contains("Steam client library")),
            "snapshot: both manifests are shown, the newer Steam-written library one is used (a clean finished install of this folder), the disagreement and the Steam-managed copy are warned about");
        check(new Rig(work, "parse-noouter", withOuter: false).Service.GetSnapshot(570) is { InstalledOuter: 0, SteamManaged: false, InstalledUsed: 27105673, InstalledDiffer: false },
            "snapshot: with no library manifest only the inner one is shown and there is no Steam warning");
        File.Delete(rig.InnerAcf);
        var outerOnly = rig.Service.GetSnapshot(570);
        check(outerOnly.InstalledUsed == 27133699 && outerOnly.InstalledUsedSource == "outer", "snapshot: with no inner manifest the library one is used");
        var configuredAcf = Path.Combine(work, "parse", "configured.acf");
        File.WriteAllText(configuredAcf, inner.Replace("27105673", "27200000"));
        var withConfigured = new Rig(work, "parse-config", options: steamCmd => new GameUpdateOptions { SteamCmdPath = steamCmd, AcfPath = configuredAcf });
        check(withConfigured.Service.GetSnapshot(570).InstalledUsed == 27200000 && withConfigured.Service.GetSnapshot(570).InstalledUsedSource == "configured", "snapshot: Updates:AcfPath counts as a Steam-written record and the highest trusted build wins");
        File.WriteAllText(configuredAcf, inner.Replace("27105673", "123"));
        check(withConfigured.Service.GetSnapshot(570) is { InstalledUsed: 27133699, InstalledUsedSource: "outer" }, "snapshot: a configured record older than steamcmd's own is not trusted");
        var json = JsonSerializer.Serialize(snapshot);
        check(!json.Contains(work, StringComparison.OrdinalIgnoreCase) && !json.Contains("steamapps", StringComparison.OrdinalIgnoreCase) && !json.Contains(":\\", StringComparison.Ordinal),
            "snapshot: the status JSON holds no absolute path");
    }

    // ---- progress from the staging folder (stdout withheld) ---------------------------------------------

    private static void RunDiskProgress(string work, Action<bool, string> check)
    {
        var rig = new Rig(work, "disk");
        rig.Service.DiskSampleInterval = TimeSpan.FromMilliseconds(30);
        var staging = Path.Combine(rig.Root, "steamapps", "downloading", "570");
        var state = Path.Combine(rig.Root, "steamapps", "downloading", "state_570_571");
        var other = Path.Combine(rig.Root, "steamapps", "downloading", "999");
        Directory.CreateDirectory(Path.Combine(staging, "sub"));
        Directory.CreateDirectory(state);
        Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(other, "x.bin"), new byte[4096]);
        check(GameUpdateService.MeasureDownloading(rig.Root, 570) == 0 && GameUpdateService.MeasureDownloading(Path.Combine(work, "nowhere"), 570) == 0,
            "disk progress: an empty or missing staging folder measures 0 and other apps' folders are ignored");

        check(rig.Service.StartUpdate(570, false, Alice).Accepted, "disk progress: update starts with steamcmd output withheld");
        rig.Wait(() => rig.Runner.Started);
        check(rig.Wait(() => rig.Service.GetSnapshot(570).DiskBytes == 0, 3000), "disk progress: with nothing staged yet the snapshot says 0 bytes (indeterminate, not 'percent 0')");
        var early = rig.Service.GetSnapshot(570);
        check(early.Percent < 0 && early.BytesTotal == 0 && !early.CanCancel, "disk progress: no stdout means no percent and no cancel");
        File.WriteAllBytes(Path.Combine(staging, "sub", "a.bin"), new byte[200_000]);
        check(rig.Wait(() => rig.Service.GetSnapshot(570).DiskBytes >= 200_000, 3000), "disk progress: bytes staged under downloading\\570 show up within a sample");
        File.WriteAllBytes(Path.Combine(state, "b.bin"), new byte[100_000]);
        check(rig.Wait(() => rig.Service.GetSnapshot(570).DiskBytes >= 300_000, 3000), "disk progress: the state_570_* staging counts as well and the growth follows");
        var mid = rig.Service.GetSnapshot(570);
        check(mid.Running && mid.Percent < 0 && !mid.CanCancel && mid.CancelNote.Length > 0 && mid.DiskBytes < 4096 + 300_001 + 1_000_000,
            "disk progress: growth on disk is display only: still no percent, and cancel stays refused without a fresh download line");
        check(mid.CancelNote.Contains("starts reporting the download") && !mid.CancelNote.Contains("applying the changes"), "disk progress: before the first download line the note says cancel comes later, not that steamcmd is applying changes");
        check(!rig.Service.Cancel(570).Accepted, "disk progress: Cancel is refused even though the folder is growing (no kill without stdout evidence)");
        rig.Runner.Lines("Update state (0x61) downloading, progress: 50.00 (500 / 1000)");
        check(rig.Wait(() => rig.Service.GetSnapshot(570) is { Percent: 50, CanCancel: true }), "disk progress: a real download line still gives percent and enables cancel");
        rig.Runner.Finish(1, "No connection");
        check(rig.Idle(), "disk progress: the job ends");
        check(rig.Service.GetSnapshot(570) is { Running: false, DiskBytes: -1 }, "disk progress: after the job the byte count is not reported");
        var settled = rig.Service.GetSnapshot(570);
        Thread.Sleep(150);
        check(rig.Service.GetSnapshot(570).DiskBytes == settled.DiskBytes, "disk progress: the sampler stops with the job");

        // A big folder is measured with a bounded effort.
        var big = new Rig(work, "disk-big");
        var bigDir = Path.Combine(big.Root, "steamapps", "downloading", "570");
        Directory.CreateDirectory(bigDir);
        for (var i = 0; i < 50; i++) File.WriteAllBytes(Path.Combine(bigDir, i + ".bin"), new byte[10]);
        var sw = Stopwatch.StartNew();
        var measured = GameUpdateService.MeasureDownloading(big.Root, 570);
        check(measured == 500 && sw.ElapsedMilliseconds < 1500, "disk progress: files are summed exactly and the measure returns fast");
    }

    // ---- configuration -----------------------------------------------------------------------------

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("offline");
    }

    // The update job and the Workshop share one resolver: the same order, a quiet status read, a kick only when a job needs steamcmd.
    private static void RunSharedResolver(string work, Action<bool, string> check)
    {
        var managed = Path.Combine(work, "managed", "steamcmd");
        var explicitExe = Path.Combine(work, "explicit", "steamcmd.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(explicitExe)!);
        var locator = new SteamCmdLocator(explicitExe, managed, null, () => string.Empty, null, null);
        var provisioner = new SteamCmdProvisioner(locator, new ScriptedRunner(), new SteamCmdGate(), () => new OfflineHandler());
        var options = new GameUpdateOptions { Locator = locator };
        check(!options.IsPresent && provisioner.CurrentJob == null, "shared resolver: reading the status never starts a download");
        check(options.MissingText.Contains(managed, StringComparison.OrdinalIgnoreCase) && options.MissingText.Contains("steamcmd.exe"), "shared resolver: the update job's message names the managed folder");
        check(!options.IsUsable && provisioner.CurrentJob != null, "shared resolver: a job that needs steamcmd starts its preparation");
        provisioner.CurrentJob?.Wait(TimeSpan.FromSeconds(20));
        check(provisioner.GetStatus().State == "failed" && options.MissingText.Contains("offline", StringComparison.Ordinal), "shared resolver: offline, the update job's message says so and keeps the path");
        File.WriteAllBytes(explicitExe, new byte[16]);
        check(options.IsPresent && options.EffectivePath == explicitExe && new SteamCmdOptions { Locator = locator }.EffectivePath == explicitExe, "shared resolver: the update job and the Workshop resolve the same file");
    }

    private static void RunConfig(Action<bool, string> check)
    {
        check(GameUpdateOptions.ClampMinFreeGB(null) == 10 && GameUpdateOptions.ClampMinFreeGB("") == 10 && GameUpdateOptions.ClampMinFreeGB("-5") == 10 && GameUpdateOptions.ClampMinFreeGB("abc") == 10
              && GameUpdateOptions.ClampMinFreeGB("1e12") == 10 && GameUpdateOptions.ClampMinFreeGB("NaN") == 10 && GameUpdateOptions.ClampMinFreeGB("Infinity") == 10
              && GameUpdateOptions.ClampMinFreeGB("0") == 0 && GameUpdateOptions.ClampMinFreeGB("25.5") == 25.5 && GameUpdateOptions.ClampMinFreeGB("100000") == 100000 && GameUpdateOptions.ClampMinFreeGB("100001") == 10,
            "config: MinFreeGB negative, huge, non-numeric, NaN and infinite fall back to 10; 0 and a decimal are accepted");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Updates:MinFreeGB"] = "-1",
            ["Updates:TimeoutMinutes"] = "99999999",
            ["Updates:SteamCmdLogin"] = "someone",
            ["Updates:Apps:0:AppId"] = "570",
            ["Updates:Apps:0:InstallRoot"] = @"C:\games\dota",
            ["Updates:Apps:1:AppId"] = "9",
            ["Updates:Apps:1:InstallRoot"] = @"C:\games\nine",
            ["Updates:Apps:2:AppId"] = "abc",
            ["Updates:Apps:2:InstallRoot"] = @"C:\games\bad"
        }).Build();
        var options = GameUpdateOptions.FromConfiguration(configuration);
        check(options.MinFreeGB == 10 && options.Timeout == TimeSpan.FromMinutes(2880) && options.Apps.Count == 1 && options.Apps[0].AppId == 570 && options.Apps[0].ExeRelativePath == GameUpdateOptions.DotaExe,
            "config: a huge timeout is clamped, an app without an exe (other than Dota) and a non-numeric app id are dropped, Dota gets its exe");
        check(new GameUpdateOptions().Timeout == TimeSpan.FromHours(6) && new GameUpdateOptions().MinFreeGB == 10 && new GameUpdateOptions().CheckTimeout == TimeSpan.FromSeconds(90) && new GameUpdateOptions().CommitGrace == TimeSpan.FromMinutes(10),
            "config: defaults are 6 hours, 10 GB, a 90 s check and a 10 minute commit grace");
        check(!typeof(GameUpdateOptions).GetProperties().Any(p => p.Name.Contains("Login", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("User", StringComparison.OrdinalIgnoreCase)),
            "config: there is no login, user or password setting");
        check(GameUpdateService.BuildUpdateArguments(@"C:\g\dota 2 beta", 570, false).SequenceEqual(new[] { "+force_install_dir", @"C:\g\dota 2 beta", "+login", "anonymous", "+app_update", "570", "+quit" })
              && GameUpdateService.BuildUpdateArguments(@"C:\g", 570, true).SequenceEqual(new[] { "+force_install_dir", @"C:\g", "+login", "anonymous", "+app_update", "570", "validate", "+quit" })
              && GameUpdateService.BuildCheckArguments(570).SequenceEqual(new[] { "+login", "anonymous", "+app_info_update", "1", "+app_info_print", "570", "+quit" }),
            "args: update has no 'validate' unless asked, login is anonymous only, the check is +app_info_update 1 +app_info_print");
    }

    // ---- the service -------------------------------------------------------------------------------

    private static void RunService(string work, Action<bool, string> check)
    {
        var real = File.ReadAllText(FixturePath("app_info_print_570.txt"));

        // Detection through the check job.
        var rig = new Rig(work, "check");
        var started = rig.Service.StartCheck(570);
        check(started.Accepted, "check: Check now is accepted");
        rig.Wait(() => rig.Runner.Started);
        check(rig.Service.GetSnapshot(570) is { Running: true, Phase: "checking" } && !rig.Service.StartCheck(570).Accepted && !rig.Service.StartUpdate(570, false, Alice).Accepted,
            "check: while it runs it shows 'checking' and neither another check nor an update can start");
        rig.Runner.Lines(real.Split('\n'));
        rig.Runner.Finish();
        check(rig.Idle(), "check: the job ends and frees the gate");
        var request = rig.Runner.Requests.Single();
        check(request.Arguments.SequenceEqual(GameUpdateService.BuildCheckArguments(570)) && request.Timeout == TimeSpan.FromSeconds(90) && request.WorkingDirectory == Path.GetDirectoryName(rig.SteamCmd) && request.ExePath == rig.SteamCmd,
            "check: steamcmd runs anonymously with +app_info_print, in the steamcmd folder, with a 90 s timeout");
        var after = rig.Service.GetSnapshot(570);
        check(after.Latest == 27133699 && after.LatestAt.StartsWith("2026-") && after.InstalledUsed == 27133699 && after.UpdateAvailable == "no" && after.LastResultKind == "check" && after.LastCheck.Length > 0,
            "check: latest build 27133699 vs the trusted library record 27133699 -> up to date; the check time is kept");
        var innerOnly = new Rig(work, "check-inner", withOuter: false);
        innerOnly.Service.StartCheck(570);
        innerOnly.Wait(() => innerOnly.Runner.Started);
        innerOnly.Runner.Lines(real.Split('\n'));
        innerOnly.Runner.Finish();
        innerOnly.Idle();
        check(innerOnly.Service.GetSnapshot(570) is { Latest: 27133699, InstalledUsed: 27105673, UpdateAvailable: "yes", LastResultKind: "check" }, "check: with only steamcmd's record (27105673) the latest build 27133699 is an available update (advisory)");
        var stored = File.ReadAllText(Path.Combine(rig.DataRoot, "updates", "570.json"));
        check(stored.Contains("27133699") && !stored.Contains(work, StringComparison.OrdinalIgnoreCase) && !stored.Contains(":\\", StringComparison.Ordinal), "check: the state file under Data\\updates holds the builds and times, no path");
        check(new GameUpdateStore(rig.DataRoot).Load(570).LatestBuildId == 27133699, "check: the state survives a new store instance (a restart)");
        check(new GameUpdateStore(rig.DataRoot).Load(570).DepotsOf(27133699) is { } kept && kept["373301"] == "2413546771360826515", "check: the public depot manifests of that build are remembered with the state");

        rig.Runner.Requests.Clear();
        check(rig.Service.StartCheck(570).Accepted, "check: it can be repeated");
        rig.Runner.Lines("Connecting anonymously to Steam Public...FAILED");
        rig.Runner.Finish(1, "No connection");
        rig.Idle();
        check(rig.Service.GetSnapshot(570) is { LastResultKind: "failure", Latest: 27133699 } s && s.LastResultMessage.Contains("reach Steam"), "check: a failed check says so in plain words and keeps the last known build");
        File.WriteAllText(rig.OuterAcf, File.ReadAllText(rig.OuterAcf).Replace("27133699", "27105673"));
        check(rig.Service.GetSnapshot(570).UpdateAvailable == "yes", "check: with both records at 27105673 an update is available");

        // Refusals before a start.
        var low = new Rig(work, "refuse", minFreeGb: 10);
        low.Free = 10 * Gib - 1;
        var refusedLow = low.Service.StartUpdate(570, false, Alice);
        check(!refusedLow.Accepted && refusedLow.Message.Contains("Not enough free space") && refusedLow.Message.Contains("10 GB") && low.Runner.Requests.Count == 0 && !low.Gate.IsBusy,
            "free space: one byte under the floor refuses to start, says so with the numbers, never runs steamcmd and frees the gate");
        low.Free = 10 * Gib;
        check(low.Service.StartUpdate(570, false, Alice).Accepted, "free space: exactly at the floor starts");
        low.Runner.Finish(1, "x");
        low.Idle();
        low.Free = -1;
        check(!low.Service.StartUpdate(570, false, Alice).Accepted && !low.Gate.IsBusy, "free space: unreadable free space refuses");
        low.Free = 500 * Gib;
        low.Live = 1;
        check(low.Service.StartUpdate(570, false, Alice) is { Accepted: false } r1 && r1.Message == "Close the game and any dedicated servers using this copy first.", "running: a live dedicated server refuses with the plain message");
        low.Live = 0;
        low.Scan = new GameProcessScan(true, false);
        check(low.Service.StartUpdate(570, false, Alice) is { Accepted: false } r2 && r2.Message == "Close the game and any dedicated servers using this copy first.", "running: a game process under the folder refuses");
        low.Scan = new GameProcessScan(false, true);
        check(low.Service.StartUpdate(570, false, Alice) is { Accepted: false } r3 && r3.Message.Contains("Cannot verify that no game is running"), "running: a process whose path cannot be read refuses with 'cannot verify'");
        check(!low.Gate.IsBusy && low.Runner.Requests.Count == 1, "refusals: none of them leaves the gate held or runs steamcmd");
        check(!low.Service.StartUpdate(571, false, Alice).Accepted && !low.Service.StartCheck(1).Accepted && !low.Service.StartUpdate(0, true, Alice).Accepted && !low.Service.Cancel(571).Accepted, "hostile: only the configured app id is accepted");
        var noTool = new Rig(work, "notool", withSteamCmd: false);
        check(!noTool.Service.StartUpdate(570, false, Alice).Accepted && !noTool.Service.StartCheck(570).Accepted && !noTool.Service.GetSnapshot(570).SteamCmdFound && noTool.Service.GetSnapshot(570).Warnings.Any(w => w.Contains("steamcmd was not found")),
            "steamcmd missing: update and check are refused and the card says why");
        var noGame = new Rig(work, "nogame");
        File.Delete(Path.Combine(noGame.Root, "game", "bin", "win64", "dota2.exe"));
        check(!noGame.Service.TryResolveApp(570, out _, out var noGameMessage) && noGameMessage.Contains("not installed") && !noGame.Service.StartUpdate(570, false, Alice).Accepted && noGame.Runner.Requests.Count == 0,
            "install root: a folder without the game exe is refused (no install from scratch)");
        foreach (var bad in new[] { string.Empty, "relative\\dota", @"C:\", @"\\server\share" })
        {
            var hostile = new GameUpdateService(new GameUpdateOptions { SteamCmdPath = rig.SteamCmd }, rig.Runner, new SteamCmdGate(), rig.Store, new StaticProbe(), () => bad, () => 0, () => null);
            check(!hostile.TryResolveApp(570, out _, out _) && !hostile.StartUpdate(570, false, Alice).Accepted, $"install root: '{(bad.Length == 0 ? "(empty)" : bad)}' is refused");
        }

        // A normal update: phases, progress, speed, commit, success with the client version refresh.
        var up = new Rig(work, "update", withOuter: false);
        check(up.Service.StartUpdate(570, false, Alice).Accepted, "update: accepted with the room, no game running");
        up.Wait(() => up.Runner.Started);
        var update = up.Runner.Requests.Single();
        check(update.Arguments.SequenceEqual(GameUpdateService.BuildUpdateArguments(up.Root, 570, false)) && !update.Arguments.Contains("validate") && update.Timeout == TimeSpan.FromHours(6)
              && update.ProtectedGrace == TimeSpan.FromMinutes(10) && update.WorkingDirectory == Path.GetDirectoryName(up.SteamCmd) && update.Arguments.Count(a => a == "+login") == 1 && update.Arguments[update.Arguments.ToList().IndexOf("+login") + 1] == "anonymous",
            "update: +force_install_dir <root> +login anonymous +app_update 570 +quit, no validate, a 6 hour timeout, a 10 minute commit grace");
        check(up.Service.GetSnapshot(570) is { Running: true, Phase: "starting", CanCancel: false }, "update: before steamcmd reports anything the phase is 'starting' and Cancel is not offered");
        check(!up.Service.Cancel(570).Accepted, "cancel: not accepted before the download");
        up.Runner.Lines("Update state (0x3) reconfiguring, progress: 0.00 (0 / 0)");
        up.Wait(() => up.Service.GetSnapshot(570).Phase == "preparing");
        check(up.Service.GetSnapshot(570) is { Phase: "preparing", CanCancel: false }, "update: 'reconfiguring' is the preparing phase, not cancellable");
        up.Lines(0, 0, 1000000);
        up.Lines(0.1, 1000, 1000000);
        var progress = up.Wait(() => up.Service.GetSnapshot(570).Phase == "downloading" && up.Service.GetSnapshot(570).BytesDone == 1000);
        up.Clock = up.Clock.AddSeconds(10);
        up.Runner.Lines("Update state (0x61) downloading, progress: 50.50 (500000000 / 990000000)");
        up.Wait(() => up.Service.GetSnapshot(570).BytesDone == 500000000);
        var mid = up.Service.GetSnapshot(570);
        check(progress && mid.Phase == "downloading" && Math.Abs(mid.Percent - 50.5) < 0.001 && mid.BytesTotal == 990000000 && mid.CanCancel && mid.SpeedBytesPerSecond is > 40_000_000 and < 60_000_000 && mid.ElapsedSeconds == 10,
            "progress: the progress line gives the percent, bytes, a speed from the clock (about 50 MB/s) and the elapsed time; Cancel is offered while downloading");
        up.Runner.Lines("Update state (0x101) committing, progress: 0.00 (0 / 4493)");
        up.Wait(() => up.Service.GetSnapshot(570).Phase == "committing");
        up.Runner.Lines("Update state (0x61) downloading, progress: 1.00 (10 / 1000)");
        Thread.Sleep(60);
        var commit = up.Service.GetSnapshot(570);
        check(commit.Phase == "committing" && !commit.CanCancel && commit.PhaseText.Contains("cannot be cancelled") && update.InProtectedPhase!() && !up.Service.Cancel(570).Accepted && up.Service.Cancel(570).Message.Contains("Cannot cancel right now"),
            "commit: once committing starts the phase is sticky, Cancel is refused, the timeout is protected (grace) and the text says so");
        check(update.ShouldAbort!() == false && up.Service.CurrentJob is { IsCompleted: false }, "commit: steamcmd is not aborted");
        up.WriteInnerBuild(27133699);
        up.WriteClientVersion(7008);
        up.Clock = up.Clock.AddMinutes(3);
        up.Runner.Lines("Success! App '570' fully installed.");
        up.Runner.Finish(0, "Success! App '570' fully installed.");
        check(up.Idle(), "update: the job ends and frees the gate");
        var done = up.Service.GetSnapshot(570);
        check(done is { Running: false, LastResultKind: "success" } && done.LastResultMessage.Contains("build 27105673 to 27133699") && done.LastResultMessage.Contains("Client version is now 7008") && done.LastResultMessage.Contains("The cosmetic catalog was refreshed (13709 items, 124 heroes).") && !done.LastResultMessage.Contains("press Update items")
              && done.Hint.Length == 0 && up.CatalogCalls == 1 && up.AfterUpdateCalls == 1 && done.SteamInfVersion == 7008 && done.LastUpdate.Length > 0,
            "success: the new build is reported, the client version is refreshed once through the Auto Detect path, and the cosmetic catalog is refreshed once automatically (no hint)");
        check(up.Audit.Count == 2 && up.Audit[0] == "alice|game.update.done|app:570|success" && up.Audit[1] == "alice|game.update.catalog|app:570|refreshed", "audit: a 'game.update.done' row with the outcome only, then a 'game.update.catalog' row");
        check(up.Runner.PostUpdateChecks == 1 && up.Store.Load(570).DepotsOf(27133699) is { Count: >= 8 }, "success: right after a successful update one more check (the same app_info_print arguments) records what Steam publishes now");

        // Already up to date: success, no hint.
        up.Audit.Clear();
        up.Service.StartUpdate(570, false, Alice);
        up.Runner.Lines("Success! App '570' already up to date.");
        up.Runner.Finish();
        up.Idle();
        var same = up.Service.GetSnapshot(570);
        check(same.LastResultKind == "success" && !same.LastResultMessage.Contains("Update items") && same.Hint.Length == 0 && up.AfterUpdateCalls == 2 && up.CatalogCalls == 1, "success: 'already up to date' is a success with no catalog hint when the version is unchanged");

        // Verify option.
        up.Runner.Requests.Clear();
        up.Service.StartUpdate(570, true, Alice);
        up.Wait(() => up.Runner.Started);
        check(up.Runner.Requests.Last().Arguments.Contains("validate") && up.Service.GetSnapshot(570).Verify, "verify: 'Verify files' adds validate and the card says it is a verification");
        up.Runner.Finish(1, "x");
        up.Idle();

        // Cancel during the download.
        var cancel = new Rig(work, "cancel");
        cancel.Service.StartUpdate(570, false, Alice);
        cancel.Lines(10, 100, 1000);
        cancel.Wait(() => cancel.Service.GetSnapshot(570).Phase == "downloading");
        check(cancel.Service.Cancel(570) is { Accepted: true } && !cancel.Service.Cancel(570).Accepted, "cancel: accepted during the download, a second press is not");
        check(cancel.Idle(), "cancel: the runner is told to abort and the job ends");
        var cancelled = cancel.Service.GetSnapshot(570);
        check(cancelled.LastResultKind == "cancelled" && cancelled.LastResultMessage.Contains("cancelled") && cancel.AfterUpdateCalls == 0 && cancel.CatalogCalls == 0 && cancel.Audit.Single() == "alice|game.update.done|app:570|cancelled",
            "cancel: result 'cancelled' (the partial download is kept), no client-version refresh, one done row");

        // A cancel that was accepted but lost the race with the commit is dropped: steamcmd is not killed.
        var race = new Rig(work, "race");
        race.Service.StartUpdate(570, false, Alice);
        race.Lines(10, 100, 1000);
        race.Wait(() => race.Service.GetSnapshot(570).Phase == "downloading");
        var pause = new ManualResetEventSlim(false);
        race.Runner.Queue.Add(pause);
        race.Wait(() => race.Runner.Paused);
        race.Service.Cancel(570);
        race.Runner.Lines("Update state (0x101) committing, progress: 0.00 (0 / 4493)");
        pause.Set();
        race.Wait(() => race.Service.GetSnapshot(570).Phase == "committing");
        Thread.Sleep(80);
        check(race.Service.CurrentJob is { IsCompleted: false } && race.Runner.Requests.Single().ShouldAbort!() == false, "commit: a pending Cancel never aborts once the commit has started");
        race.Runner.Lines("Success! App '570' fully installed.");
        race.Runner.Finish(0, "Success! App '570' fully installed.");
        race.Idle();
        check(race.CatalogCalls == 0 && race.Service.GetSnapshot(570).LastResultKind == "success" && race.Service.GetSnapshot(570).Hint.Length == 0, "catalog: a success that did not change the build does not run the import");

        // The automatic import failing (a result or an exception) leaves the update a success and says so.
        foreach (var throws in new[] { false, true })
        {
            var cat = new Rig(work, throws ? "catalog-throw" : "catalog-fail", withOuter: false);
            cat.Catalog = throws ? () => throw new InvalidOperationException("boom") : () => new ApiDotaItemImportResult { Success = false, Message = "another catalog import is running" };
            cat.Service.StartUpdate(570, false, Alice);
            cat.Wait(() => cat.Runner.Started);
            cat.WriteInnerBuild(27133699);
            cat.Runner.Lines("Success! App '570' fully installed.");
            cat.Runner.Finish(0, "Success! App '570' fully installed.");
            cat.Idle();
            var cs = cat.Service.GetSnapshot(570);
            check(cs.LastResultKind == "success" && cat.CatalogCalls == 1 && cs.LastResultMessage.Contains("The cosmetic catalog could not be refreshed automatically (" + (throws ? "unexpected error" : "another catalog import is running") + "); press Update items.")
                  && cs.Hint.Contains("Update items") && cat.Audit.Last() == "alice|game.update.catalog|app:570|failed",
                throws ? "catalog: an exception in the automatic import keeps the update a success and is reported with a manual fallback" : "catalog: a failed or clashing automatic import keeps the update a success and is reported with a manual fallback");
        }

        // Failure classification.
        var fail = new Rig(work, "fail");
        fail.Service.StartUpdate(570, false, Alice);
        fail.Free = 3 * Gib;
        fail.Runner.Finish(8, "Error! App '570' state is 0x202 after update job.\nDisk write failure\nLogging in user 'secretname' to Steam Public...");
        fail.Idle();
        var disk = fail.Service.GetSnapshot(570);
        check(disk.LastResultKind == "failure" && disk.LastResultMessage.Contains("The disk is full") && disk.LastResultMessage.Contains("3 GB free") && !disk.LastResultMessage.Contains("secretname") && !disk.LastResultMessage.Contains("0x202") && fail.AfterUpdateCalls == 0 && fail.CatalogCalls == 0,
            "failure: 'Disk write failure' becomes a plain disk-full message with the free space, no steamcmd text, no client-version refresh");
        fail.Free = 500 * Gib;
        foreach (var (tail, expect) in new[] { ("No subscription", "anonymous download"), ("Connection timed out", "reach Steam"), ("Login Failure: Invalid Password", "log in anonymously"), ("something odd", "did not finish"),
            ("Error! App '570' state is 0x202 after update job.", "The disk is full"), ("Not enough disk space", "The disk is full"), ("Disk write failure", "The disk is full"),
            ("No connection\n1\n2\n3\n4\n5\n6\n7", "did not finish") })
        {
            fail.Service.StartUpdate(570, false, Alice);
            fail.Runner.Finish(5, tail);
            fail.Idle();
            check(fail.Service.GetSnapshot(570).LastResultMessage.Contains(expect, StringComparison.Ordinal), $"failure: '{tail}' is explained as '{expect}'");
        }

        fail.Service.StartUpdate(570, false, Alice);
        fail.Runner.Queue.Add(new WorkshopProcessResult(null, true, false, string.Empty));
        fail.Idle();
        check(fail.Service.GetSnapshot(570).LastResultMessage.Contains("took longer than 6 hours"), "failure: a timeout says how long it waited");
        check(JsonSerializer.Serialize(fail.Service.GetSnapshot(570)).IndexOf("secretname", StringComparison.Ordinal) < 0 && string.Join("\n", fail.Audit).IndexOf("secretname", StringComparison.Ordinal) < 0
              && File.ReadAllText(Path.Combine(fail.DataRoot, "updates", "570.json")).IndexOf("secretname", StringComparison.Ordinal) < 0,
            "credentials: no steamcmd line, user name or path reaches the status, the audit rows or the state file");
        check(!JsonSerializer.Serialize(fail.Service.GetSnapshot(570)).Contains(work, StringComparison.OrdinalIgnoreCase), "credentials: the status after failures holds no absolute path");

        // Piped output lags: steamcmd may already be committing while the last line seen is a download line. Without a FRESH download line nothing is killed.
        var held = new Rig(work, "held");
        held.Service.StartUpdate(570, false, Alice);
        held.Lines(40, 400, 1000);
        held.Wait(() => held.Service.GetSnapshot(570).Phase == "downloading" && held.Service.GetSnapshot(570).CanCancel);
        check(held.Service.GetSnapshot(570).CanCancel, "evidence: a download line just delivered allows Cancel");
        held.Clock = held.Clock.AddSeconds(21);
        var staleSnap = held.Service.GetSnapshot(570);
        check(!staleSnap.CanCancel && staleSnap.CancelNote.Contains("Cannot cancel right now") && staleSnap.Phase == "downloading", "evidence: 21 s after the last download line Cancel is not offered and the card says it cannot cancel now");
        var heldRequest = held.Runner.Requests.Single();
        check(!held.Service.Cancel(570).Accepted && held.Service.Cancel(570).Message.Contains("Cannot cancel right now") && heldRequest.ShouldAbort!() == false && heldRequest.InProtectedPhase!(),
            "evidence: with stale evidence Cancel is refused, nothing is aborted and a timeout is protected (the commit lines may be held back)");
        held.Stopping.Cancel();
        Thread.Sleep(120);
        check(held.Service.CurrentJob is { IsCompleted: false } && heldRequest.ShouldAbort!() == false, "evidence: the server stopping does not kill steamcmd without fresh evidence");
        held.Runner.Lines("Success! App '570' fully installed.");
        held.Runner.Finish();
        held.Idle();
        check(held.Service.GetSnapshot(570).LastResultKind == "success", "evidence: the held-back commit finishes by itself and is reported as success");

        var fresh2 = new Rig(work, "fresh");
        fresh2.Service.StartUpdate(570, false, Alice);
        fresh2.Lines(40, 400, 1000);
        fresh2.Wait(() => fresh2.Service.GetSnapshot(570).CanCancel);
        fresh2.Clock = fresh2.Clock.AddSeconds(30);
        check(!fresh2.Service.Cancel(570).Accepted, "evidence: stale first");
        fresh2.Lines(41, 410, 1000);
        fresh2.Wait(() => fresh2.Service.GetSnapshot(570).CanCancel);
        check(fresh2.Service.Cancel(570).Accepted && fresh2.Idle() && fresh2.Service.GetSnapshot(570).LastResultKind == "cancelled", "evidence: a new download line makes it fresh again and Cancel then aborts");
        var done100 = new Rig(work, "done100");
        done100.Service.StartUpdate(570, false, Alice);
        done100.Lines(100, 1000, 1000);
        done100.Wait(() => done100.Service.GetSnapshot(570).Phase == "downloading");
        check(!done100.Service.GetSnapshot(570).CanCancel && !done100.Service.Cancel(570).Accepted, "evidence: a finished download (bytes done = total) cannot be cancelled");
        done100.Runner.Finish(1, "x");
        done100.Idle();

        // Timeout with and without proof of a download.
        var unsure = new Rig(work, "unsure");
        unsure.Service.StartUpdate(570, false, Alice);
        unsure.Lines(40, 400, 1000);
        unsure.Wait(() => unsure.Service.GetSnapshot(570).CanCancel);
        unsure.Clock = unsure.Clock.AddSeconds(60);
        unsure.Runner.Queue.Add(new WorkshopProcessResult(null, true, false, string.Empty));
        unsure.Idle();
        check(unsure.Service.GetSnapshot(570).LastResultMessage.Contains("could not be confirmed which step"), "timeout: without fresh evidence the message says the step could not be confirmed");

        // An orphan steamcmd (e.g. left over from before a restart) blocks a start and a check.
        var orphan = new Rig(work, "orphan");
        orphan.SteamCmdScan = new GameProcessScan(true, false);
        check(orphan.Service.StartUpdate(570, false, Alice) is { Accepted: false } o1 && o1.Message.Contains("already running") && orphan.Service.StartCheck(570) is { Accepted: false } && !orphan.Gate.IsBusy && orphan.Runner.Requests.Count == 0,
            "orphan: a running steamcmd of the folder refuses the update and the check, frees the gate, runs nothing");
        orphan.SteamCmdScan = new GameProcessScan(false, true);
        check(orphan.Service.StartUpdate(570, false, Alice) is { Accepted: false } o2 && o2.Message.Contains("Cannot verify") && !orphan.Service.StartCheck(570).Accepted && !orphan.Gate.IsBusy, "orphan: an unreadable steamcmd process refuses with 'cannot verify'");
        orphan.SteamCmdScan = new GameProcessScan(false, false);
        check(orphan.Service.StartCheck(570).Accepted, "orphan: with none running the check starts");
        orphan.Runner.Finish(1, "x");
        orphan.Idle();

        // Unexpected exceptions end as a plain failure and free the gate.
        var boom = new Rig(work, "boom");
        boom.Service.StartCheck(570);
        boom.Runner.Queue.Add(new NullReferenceException("x"));
        boom.Idle();
        check(boom.Service.GetSnapshot(570) is { LastResultKind: "failure" } b1 && b1.LastResultMessage.Contains("steamcmd could not be run") && !boom.Gate.IsBusy, "exception: a crash in the check is a plain failure and frees the gate");
        boom.Service.StartUpdate(570, false, Alice);
        boom.Runner.Queue.Add(new NullReferenceException("x"));
        boom.Idle();
        check(boom.Service.GetSnapshot(570) is { LastResultKind: "failure" } b2 && b2.LastResultMessage.Contains("stopped unexpectedly") && !boom.Gate.IsBusy && boom.Audit.Count == 1, "exception: a crash in the update is a plain failure, audited, and frees the gate");

        // The server stopping aborts a download but not a commit.
        var stop = new Rig(work, "stop");
        stop.Service.StartUpdate(570, false, Alice);
        stop.Lines(10, 100, 1000);
        stop.Wait(() => stop.Service.GetSnapshot(570).Phase == "downloading");
        stop.Stopping.Cancel();
        check(stop.Idle() && stop.Service.GetSnapshot(570).LastResultKind == "failure" && stop.Service.GetSnapshot(570).LastResultMessage.Contains("server was stopping"), "stopping: the server stopping interrupts a download and says so");
        var stop2 = new Rig(work, "stop2");
        stop2.Service.StartUpdate(570, false, Alice);
        stop2.Runner.Lines("Update state (0x101) committing, progress: 0.00 (0 / 4493)");
        stop2.Wait(() => stop2.Service.GetSnapshot(570).Phase == "committing");
        stop2.Stopping.Cancel();
        Thread.Sleep(80);
        check(stop2.Service.CurrentJob is { IsCompleted: false }, "stopping: the server stopping does not interrupt a commit");
        stop2.Runner.Finish(1, "x");
        stop2.Idle();
    }

    private sealed class StaticProbe : IGameProcessProbe
    {
        public GameProcessScan Scan(string installRoot, string exeRelativePath) => new(false, false);
        public GameProcessScan ScanProcess(string exePath) => new(false, false);
    }

    private static void Lines(this Rig rig, double percent, long done, long total) =>
        rig.Runner.Lines($"Update state (0x61) downloading, progress: {percent.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} ({done} / {total})");

    // ---- the steamcmd gate is shared with the Workshop -----------------------------------------------

    private static void RunGateWithWorkshop(string work, Action<bool, string> check)
    {
        var dir = Path.Combine(work, "gate");
        Directory.CreateDirectory(dir);
        var factory = new GameCoordinatorFactory(Path.Combine(dir, "steam.db"));
        var import = new WorkshopImportService(factory, new WorkshopStorage(dir), () => 76561197960287930UL);
        var rig = new Rig(work, "gate");
        var workshopRunner = new ScriptedRunner();
        var workshopOptions = new SteamCmdOptions { ExePath = rig.SteamCmd, Timeout = TimeSpan.FromSeconds(30), MaxJobBytes = 1024 * 1024 };
        var workshop = new SteamCmdService(import, workshopOptions, workshopRunner, null, rig.Gate);

        // A Workshop fetch in flight blocks the update and the check.
        SteamCmdFetchResult? fetched = null;
        var thread = new Thread(() => fetched = workshop.Fetch(true, 570, "4100001", new WorkshopImportRequest())) { IsBackground = true };
        thread.Start();
        rig.Wait(() => workshopRunner.Started);
        check(rig.Gate.IsBusy && rig.Service.StartUpdate(570, false, Alice) is { Accepted: false } a && a.Message.Contains("Another steamcmd job") && rig.Service.StartCheck(570) is { Accepted: false } && rig.Runner.Requests.Count == 0,
            "gate: a running Workshop fetch blocks both the update and the check (steamcmd is never started twice)");
        workshopRunner.Finish(1, "nothing");
        thread.Join(15000);
        check(fetched is { Outcome: SteamCmdOutcome.Failed } && !rig.Gate.IsBusy, "gate: the Workshop fetch keeps its own outcome and frees the gate");

        // A running update blocks a Workshop fetch.
        check(rig.Service.StartUpdate(570, false, Alice).Accepted, "gate: the update starts once the Workshop is done");
        rig.Wait(() => rig.Runner.Started);
        var blocked = workshop.Fetch(true, 570, "4100002", new WorkshopImportRequest());
        check(blocked.Outcome == SteamCmdOutcome.Busy && workshopRunner.Requests.Count == 1, "gate: a running update makes a Workshop fetch answer 'Busy' without running steamcmd");
        rig.Runner.Finish(1, "x");
        rig.Idle();
        workshopRunner.Finish(1, "nothing");
        check(workshop.Fetch(true, 570, "4100003", new WorkshopImportRequest()).Outcome != SteamCmdOutcome.Busy && workshopRunner.Requests.Count == 2, "gate: after the update the Workshop can fetch again");

        // The Workshop service with no shared gate behaves as before (its own gate).
        var alone = new SteamCmdService(import, workshopOptions, new ScriptedRunner());
        check(alone.IsConfigured, "gate: a Workshop service built the old way still works with a private gate");
    }

    private sealed class GameCoordinatorFactory : IDbContextFactory<SteamDbContext>
    {
        private readonly DbContextOptions<SteamDbContext> _options;

        public GameCoordinatorFactory(string path)
        {
            _options = new DbContextOptionsBuilder<SteamDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
            using var context = CreateDbContext();
            context.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
        }

        public SteamDbContext CreateDbContext() => new(_options);
    }

    // ---- the real runner and the real process probe -----------------------------------------------------

    private static void RunRealRunner(string work, Action<bool, string> check)
    {
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        if (!File.Exists(ping))
        {
            check(true, "runner: PING.EXE not available, the real-process checks are skipped");
            return;
        }

        var runner = new WorkshopProcessRunner();
        var lines = new ConcurrentQueue<string>();
        var plain = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "2", "127.0.0.1" }, work, TimeSpan.FromSeconds(20), null));
        check(plain.ExitCode == 0 && !plain.TimedOut && plain.OutputTail.Contains("127.0.0.1"), "runner: the Workshop way (no sink) still returns the output tail");
        var sunk = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "2", "127.0.0.1" }, work, TimeSpan.FromSeconds(20), null, OnLine: lines.Enqueue));
        check(sunk.ExitCode == 0 && lines.Any(l => l.Contains("127.0.0.1")), "runner: the opt-in line sink receives the output lines");
        var timed = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "5", "127.0.0.1" }, work, TimeSpan.FromSeconds(1), null));
        check(timed.TimedOut, "runner: a timeout still kills the process tree");
        var protectedRun = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "3", "127.0.0.1" }, work, TimeSpan.FromSeconds(1), null, InProtectedPhase: () => true, ProtectedGrace: TimeSpan.FromSeconds(20)));
        check(!protectedRun.TimedOut && protectedRun.ExitCode == 0, "runner: a timeout that falls in a protected phase waits (up to the grace) instead of killing");
        var graceOver = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "20", "127.0.0.1" }, work, TimeSpan.FromSeconds(1), null, InProtectedPhase: () => true, ProtectedGrace: TimeSpan.FromSeconds(2)));
        check(graceOver.TimedOut, "runner: the grace is bounded, a stuck protected process is killed after it");
        var aborted = runner.Run(new WorkshopProcessRequest(ping, new[] { "-n", "20", "127.0.0.1" }, work, TimeSpan.FromSeconds(30), () => true));
        check(aborted.Aborted && !aborted.TimedOut, "runner: the abort callback still kills the process");

        // The process probe against a real process running from a fake game folder.
        var rig = new Rig(work, "probe");
        var exe = Path.Combine(rig.Root, "game", "bin", "win64", "dota2.exe");
        var probe = new WindowsGameProcessProbe();
        var idle = probe.Scan(rig.Root, GameUpdateOptions.DotaExe);
        check(!idle.GameRunning && !idle.CannotVerify, "probe: no process runs from the folder -> not running");
        File.Copy(ping, exe, overwrite: true);
        using var game = Process.Start(new ProcessStartInfo(exe, "-n 12 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Thread.Sleep(400);
            var running = probe.Scan(rig.Root, GameUpdateOptions.DotaExe);
            check(running.GameRunning, "probe: a process whose image lies in the folder is found by its image path (QueryFullProcessImageName)");
            var sibling = probe.Scan(Path.Combine(work, "probe", "steamapps", "common", "dota 2 beta2"), GameUpdateOptions.DotaExe);
            check(!sibling.GameRunning, "probe: a sibling folder with a similar name is not confused with it");
        }
        finally
        {
            try { game.Kill(entireProcessTree: true); } catch { /* gone */ }
            game.WaitForExit(5000);
        }

        var steamExe = Path.Combine(rig.Dir, "steamcmd", "steamcmd.exe");
        File.Copy(ping, steamExe, overwrite: true);
        using var orphanProcess = Process.Start(new ProcessStartInfo(steamExe, "-n 12 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Thread.Sleep(400);
            check(probe.ScanProcess(steamExe).GameRunning && !probe.ScanProcess(Path.Combine(rig.Dir, "other", "steamcmd.exe")).GameRunning, "probe: a steamcmd process is found by its exact image path (not by name alone)");
        }
        finally
        {
            try { orphanProcess.Kill(entireProcessTree: true); } catch { /* gone */ }
            orphanProcess.WaitForExit(5000);
        }

        check(!probe.Scan(rig.Root, GameUpdateOptions.DotaExe).GameRunning, "probe: once the process has exited the folder is free again (and the exclusive open of the exe succeeds)");
        using (new FileStream(exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            check(probe.Scan(rig.Root, GameUpdateOptions.DotaExe).GameRunning, "probe: an exe that refuses a write open counts as running");
        }
    }
}
