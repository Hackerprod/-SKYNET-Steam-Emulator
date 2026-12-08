using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace SKYNET_server.Services.Updates;

// Part of `--verify-client-updates`: the index part of Check (ContentService.EnsureCurrent): one job that creates or regenerates the index, with progress, cancel and failure.
public static partial class ContentSelfCheck
{
    private static void RunCheckFlow(string work, Action<bool, string> check)
    {
        var rig = new GameUpdateSelfCheck.Rig(work, "checkflow");
        var gate = new ContentGate();
        _installed = ("100", 7007);
        var content = new ContentService(rig.DataRoot, new ContentOptions { ProbeCache = TimeSpan.Zero, IdentityCache = TimeSpan.Zero }, gate, rig.Service, new RigProbe(rig), () => rig.Live,
            _ => (_installed.Build, _installed.Version, "Dec 03 2026"), logger: NullLogger.Instance);
        rig.Service.ContentGate = gate;
        Put(rig.Root, "game/dota/cfg/server.cfg", Random(81, 40));
        Put(rig.Root, "game/dota/small.bin", Random(82, 5000));
        var bigPath = Path.Combine(rig.Root, "game", "dota", "big.bin");
        using (var big = File.Create(bigPath)) // 1 GiB written in blocks: long enough to watch the job run and to cancel it
        {
            var block = Random(83, 8 * Mib);
            for (var i = 0; i < 128; i++) big.Write(block);
        }

        var cachePath = Path.Combine(rig.DataRoot, "updates", "570", "vpk-cache.json.gz");

        void Wait() => content.IndexThread(570)?.Join(120000);

        // the first index is created by Check; a second Check while it runs joins it (nothing new starts); progress is visible; cancel stops it and publishes nothing
        var first = content.EnsureCurrent(570, Alice);
        var thread = content.IndexThread(570);
        var again = content.EnsureCurrent(570, Alice);
        var sawProgress = false;
        var sawCancel = false;
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 20000 && content.GetSnapshot(570).Indexing)
        {
            var s = content.GetSnapshot(570);
            if (s.Stage == "hashing" && s.BytesTotal > 0 && s.BytesDone > 0 && s.FilesTotal > 0)
            {
                sawProgress = true;
                sawCancel = s.CanCancel;
                break;
            }

            Thread.Sleep(2);
        }

        var cancelResult = content.CancelIndex(570);
        Wait();
        var cancelled = content.GetSnapshot(570);
        check(first is { Accepted: true } && again == null && ReferenceEquals(thread, content.IndexThread(570)), "check: with no index Check starts the first one, and a second Check while it runs starts nothing else");
        check(sawProgress && sawCancel, "check: while the index is built the status shows the stage, files and bytes done of the total and offers Cancel" + $" ({sawProgress}/{sawCancel}/{content.GetSnapshot(570).Message})");
        check(cancelResult.Accepted && !cancelled.Indexing && !cancelled.Published && cancelled.State == "unavailable" && cancelled.Message.Contains("cancelled", StringComparison.Ordinal) && !File.Exists(cachePath) && gateFree(content),
            "check: Cancel stops the job, publishes nothing, leaves no cache and frees the gate");

        // the next Check builds it; a Check on a current index starts no job and reads nothing
        var built = content.EnsureCurrent(570, Alice);
        Wait();
        var ready = content.GetSnapshot(570);
        check(built is { Accepted: true } && ready.State == "ready" && ready.Published && ready.FileCount >= 3 && ready.BuildId == "100" && !ready.OutOfDate, "check: the index is current when the job ends");
        var thread2 = content.IndexThread(570);
        var stopwatch = Stopwatch.StartNew();
        var noop = content.EnsureCurrent(570, Alice);
        var after = content.GetSnapshot(570);
        check(noop == null && ReferenceEquals(thread2, content.IndexThread(570)) && !after.Indexing && after.ManifestId == ready.ManifestId && after.IndexedUtc == ready.IndexedUtc && stopwatch.ElapsedMilliseconds < 500,
            "check: on a current index Check starts no job and reads nothing (it answers at once)");

        // the copy changes (Steam updated it): the same Check regenerates and ends current; only changed files are read
        File.AppendAllText(Path.Combine(rig.Root, "game", "dota", "small.bin"), "more");
        _installed = ("200", 7010);
        var stale = content.GetSnapshot(570);
        var regen = content.EnsureCurrent(570, Alice);
        Wait();
        var current = content.GetSnapshot(570);
        check(stale.OutOfDate && regen is { Accepted: true } && current.State == "ready" && !current.OutOfDate && current.BuildId == "200" && current.ManifestId != ready.ManifestId && current.Message.Contains("(1 read, ", StringComparison.Ordinal),
            "check: after the copy changed, one Check regenerates the stale index in its own job and ends current, reading only what changed");

        // a failure shows on the status and keeps launchers waiting; the next Check recovers
        _installed = ("300", 7011);
        File.AppendAllText(Path.Combine(rig.Root, "game", "dota", "small.bin"), "again");
        using (var hold = new FileStream(Path.Combine(rig.Root, "game", "dota", "small.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failedStart = content.EnsureCurrent(570, Alice);
            Wait();
            var failed = content.GetSnapshot(570);
            check(failedStart is { Accepted: true } && failed.LastIndexFailed && failed.State == "refreshing" && failed.OutOfDate && failed.Message.Contains("could not be read", StringComparison.Ordinal) && failed.Message.Contains("Launchers wait until a Check succeeds", StringComparison.Ordinal) && !failed.Message.Contains("still served", StringComparison.Ordinal) && !failed.Indexing && gateFree(content),
                "check: a failed index shows the failure on the status (the old index is not served) and frees the gate");
        }

        var recovered = content.EnsureCurrent(570, Alice);
        Wait();
        check(recovered is { Accepted: true } && content.GetSnapshot(570) is { State: "ready", OutOfDate: false, BuildId: "300", LastIndexFailed: false }, "check: the next Check after a failure regenerates the index and ends current");

        // cancelled or failed while the index is older than the game: the texts say launchers wait, never that the previous index is still served
        _installed = ("350", 7011);
        File.SetLastWriteTimeUtc(bigPath, File.GetLastWriteTimeUtc(bigPath).AddHours(1));
        content.EnsureCurrent(570, Alice);
        var seen = Stopwatch.StartNew();
        while (seen.ElapsedMilliseconds < 20000 && content.GetSnapshot(570) is { Indexing: true, BytesDone: 0 }) Thread.Sleep(2);
        content.CancelIndex(570);
        Wait();
        var cancelledStale = content.GetSnapshot(570);
        check(cancelledStale.OutOfDate && cancelledStale.Message.Contains("Launchers wait until a Check succeeds", StringComparison.Ordinal) && !cancelledStale.Message.Contains("stays published", StringComparison.Ordinal),
            "check: a cancelled index that leaves the published one older than the game says launchers wait (" + cancelledStale.Message + ")");

        // a game open refuses the index part, the same for every Check
        rig.Scan = new GameProcessScan(true, false);
        _installed = ("400", 7012);
        var refused = content.EnsureCurrent(570, Alice);
        rig.Scan = new GameProcessScan(false, false);
        check(refused is { Accepted: false } && refused.Message.Contains("open", StringComparison.Ordinal) && !content.GetSnapshot(570).Indexing, "check: with a game open the index part is refused and nothing starts");
        _installed = ("100", 7007);
        File.Delete(bigPath);
    }
}
