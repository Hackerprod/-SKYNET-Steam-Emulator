using System.Text;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

/// <summary>Self-check of the fast plan: files the record vouches for are not read, the exact quick check, the record rules. Reads are counted with <see cref="UpdatePlanner.FilesHashed"/>.</summary>
internal static partial class UpdateSelfCheck
{
    private static void Age(string root, int seconds = 3600)
    {
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            if (!f.Contains(".skynet-update")) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddSeconds(-seconds));
    }

    // B with a new version in steam.inf and one same-size content change in pak01_dir.vpk (the other six files are identical to B)
    private static List<Entry> VerV2()
    {
        var v = VerB();
        v[0] = new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(7010)));
        var pak = (byte[])v[2].Data.Clone(); pak[1024 * 1024 + 9] ^= 0x33;
        v[2] = new Entry("game/dota/pak01_dir.vpk", pak);
        return v;
    }

    // B with one same-size content change in pak01_dir.vpk, same version
    private static List<Entry> VerB3()
    {
        var v = VerB();
        var pak = (byte[])v[2].Data.Clone(); pak[5000] ^= 1;
        v[2] = new Entry("game/dota/pak01_dir.vpk", pak);
        return v;
    }

    private static async Task<int> Reads(Func<Task> action)
    {
        var before = UpdatePlanner.FilesHashed;
        await action();
        return UpdatePlanner.FilesHashed - before;
    }

    // An install of B whose files are old enough to be recorded; the record-less all-match run saves files.json (and no header)
    private static async Task<string> RecordedInstall(string work, string name, Fake fake, Harness h)
    {
        var root = NewInstall(work, name, VerB());
        Age(root);
        Serve(fake, VerB(), 7007, "mB", 1);
        var r = await h.Go(fake, root);
        if (r.Outcome != ApplyOutcome.AlreadyCurrent || InstallRecord.ReadRecord(root) == null) throw new InvalidOperationException("recorded install not made: " + r.Outcome + " " + r.Message);
        return root;
    }

    private static string FilesJson(string root) => Path.Combine(InstallRecord.Folder(root), "files.json");

    private static async Task RecordChecks(string work)
    {
        var B = VerB(); var V2 = VerV2();
        using var fake = new Fake();
        var h = new Harness();
        ApplyResult r = null!;
        int n;
        var fp32 = new string('a', 32);

        // ---------- the record rules
        var t0 = 1_000_000_000_000_000L;
        Check(UpdatePlanner.Recordable(t0 - 10 * TimeSpan.TicksPerSecond, t0) && UpdatePlanner.Recordable(t0 - 3 * TimeSpan.TicksPerSecond, t0) && !UpdatePlanner.Recordable(t0 - TimeSpan.TicksPerSecond, t0) && !UpdatePlanner.Recordable(t0 + 5, t0)
              && UpdatePlanner.Recordable(t0 + 99, long.MaxValue), "racy rule: a write time 3 s or more older than the read is recordable; 1 s older, or in the future, is not (the clock is the read's, not the header's)");
        var rr = NewInstall(work, "recrules", B);
        Directory.CreateDirectory(InstallRecord.Folder(rr));
        void Raw(string json) => File.WriteAllText(FilesJson(rr), json);
        Raw("[[\"a\",1,2],[\"b\",3,4,\"" + fp32 + "\"]]");
        var rec = InstallRecord.ReadRecord(rr);
        Check(rec != null && rec.Count == 2 && rec["a"].Fp == null && rec["b"].Fp == fp32 && InstallRecord.ReadFiles(rr)!["b"] == (3, 4), "record: rows of 3 and 4 items are read; the tuple reader used by Finish still gives size and ticks");
        Raw("[[\"b\",3,4,\"zz\"]]");
        Check(InstallRecord.ReadRecord(rr)?.Count == 1 && InstallRecord.ReadRecord(rr)!["b"].Fp == null, "record: an fp that is not 32 hex characters makes an unknown row, not a void record");
        var bad = new[] { "[[\"a\",1,2,\"" + fp32 + "\",5]]", "[[\"a\",1,2],[\"A\",1,2]]", "[[\"a\",\"x\",2]]", "[[\"a\",1,2,7]]", "[[\"a\",1]]", "[\"a\"]", "{\"a\":1}", "[[\"a\",1,2],", "garbage", "" };
        Check(bad.All(j => { Raw(j); return InstallRecord.ReadRecord(rr) == null; }), "record: a 5-item row, a repeated path (ignoring case), wrong types, a short row, truncated or garbage text void the whole record (" + bad.Length + " cases)");
        Raw("[]");
        Check(InstallRecord.ReadRecord(rr)?.Count == 0 && InstallRecord.ReadTrusted(rr, true) == null, "record: an empty record is a record but vouches for nothing");
        InstallRecord.WriteFiles(rr, new[] { ("a", 1L, 2L, (string?)fp32), ("b", 3L, 4L, (string?)null) });
        Check(File.ReadAllText(FilesJson(rr)) == "[[\"a\",1,2,\"" + fp32 + "\"],[\"b\",3,4]]", "record: a row is written with the fingerprint as its fourth item, or with three items without one (an earlier launcher reads only 3-item rows, then knows no previous files and deletes nothing)");
        var e1 = B[1]; var mf = new ManifestFile(e1.Path, e1.Data.Length, ContentHasher.HashChunks(new MemoryStream(e1.Data), e1.Data.Length, null!, null!));
        Check(InstallRecord.IsFingerprint(mf.Fingerprint) && mf.Fingerprint == mf.Fingerprint.ToLowerInvariant(), "record: the fingerprint of a file is 32 lower-case hex characters");

        // ---------- a recorded install: the record-less all-match run saves the record only; the next UPDATE reads only what changed
        var root1 = "";
        n = await Reads(async () => root1 = await RecordedInstall(work, "rec1", fake, h));
        var rows1 = InstallRecord.ReadRecord(root1);
        Check(n == B.Count && rows1 != null && rows1.Count == B.Count && rows1.Values.All(x => x.Fp != null) && InstallRecord.ReadHeader(root1) == null && !Directory.Exists(P(root1, ".skynet-update/staging")),
            "fast: an install with no record whose files all match reads all " + B.Count + " files once and saves files.json with a fingerprint for each, no install header");
        Serve(fake, V2, 7010, "mV2", 2);
        UpdateChecker.ForgetCache();
        var stQ = await Run(fake, Exe(root1));
        Check(stQ.ExactByRecord && !stQ.Verified && stQ.State == UpdateState.UpdateAvailable && stQ.ChangedFiles == 2 && stQ.UnchangedFiles == B.Count - 2 && stQ.UnverifiedFiles == 0,
            "quick check: with the record it sees the server's same-size change in pak01 and the new steam.inf (2 differ, " + (B.Count - 2) + " unchanged) without reading a file (" + stQ.Headline + ")");
        Check(Directory.GetFiles(InstallRecord.Folder(root1)).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "files.json", "lock", "observed.json" }), "quick check: wrote nothing");
        n = await Reads(async () => r = await h.Go(fake, root1));
        Check(r.Ok && TreeIs(root1, V2) && n == 2, "fast UPDATE: only steam.inf and pak01 (same size, new content) were read, the other " + (B.Count - 2) + " files were not (" + n + " read; " + r.Outcome + " " + r.Message + ")");
        var rows2 = InstallRecord.ReadRecord(root1)!;
        Check(rows2.Count == V2.Count && B.Where(e => !e.Path.EndsWith("steam.inf") && !e.Path.EndsWith("pak01_dir.vpk")).All(e => rows2[e.Path].Fp != null) && rows2["game/dota/steam.inf"].Fp == null && rows2["game/dota/pak01_dir.vpk"].Fp == null && InstallRecord.ReadHeader(root1)?.State == "clean",
            "record after UPDATE: unchanged files keep their fingerprint; the two files swapped a moment ago are written without one (too fresh to vouch for); header clean");
        n = await Reads(async () => r = await h.Go(fake, root1));
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && n == 0, "fast: UPDATE again with nothing changed reads no file");

        // ---------- what makes a file be read
        Serve(fake, V2, 7010, "mV2", 2);
        var rootT = await RecordedInstall(work, "rec-touch", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        File.SetLastWriteTimeUtc(P(rootT, "game/bin/win64/dota2.exe"), DateTime.UtcNow.AddDays(-9));
        n = await Reads(async () => r = await h.Go(fake, rootT));
        Check(r.Ok && TreeIs(rootT, V2) && n == 3, "touched file: a changed write time with the same bytes is read (" + n + " read: steam.inf, pak01, the exe)");
        var rootE = await RecordedInstall(work, "rec-editback", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        var exeE = P(rootE, "game/bin/win64/dota2.exe"); var orig = File.ReadAllBytes(exeE);
        File.WriteAllBytes(exeE, Noise(1000, 99)); File.WriteAllBytes(exeE, orig);
        n = await Reads(async () => r = await h.Go(fake, rootE));
        Check(r.Ok && TreeIs(rootE, V2) && n == 3, "edited and edited back: a new write time means it is read, found equal and kept (" + n + " read)");
        // the documented limit: same size, new content, write time put back
        var rootL = await RecordedInstall(work, "rec-limit", fake, h);
        var vpkL = P(rootL, "game/dota/maps/dota.vpk"); var stampL = File.GetLastWriteTimeUtc(vpkL);
        var bl = File.ReadAllBytes(vpkL); bl[100] ^= 0xFF; File.WriteAllBytes(vpkL, bl); File.SetLastWriteTimeUtc(vpkL, stampL);
        var rootL2 = await RecordedInstall(work, "rec-limit2", fake, h);
        var vpkL2 = P(rootL2, "game/dota/maps/dota.vpk"); var stampL2 = File.GetLastWriteTimeUtc(vpkL2);
        File.WriteAllBytes(vpkL2, bl); File.SetLastWriteTimeUtc(vpkL2, stampL2);
        Serve(fake, V2, 7010, "mV2", 2);
        n = await Reads(async () => r = await h.Go(fake, rootL));
        Check(r.Ok && n == 2 && !Is(rootL, B[3]), "limit: same size and write time with new content is not noticed by UPDATE (" + n + " read) ...");
        UpdateChecker.ForgetCache();
        var stFull = await Run(fake, Exe(rootL), full: true);
        Check(stFull.Verified && stFull.ChangedFiles == 1 && !stFull.RecordWritten, "limit: ... a full check finds it, and writes no record when it found something");
        h.Trust = false;
        n = await Reads(async () => r = await h.Go(fake, rootL2));
        h.Trust = true;
        Check(r.Ok && n == B.Count && TreeIs(rootL2, V2), "limit: UPDATE with the record not trusted (after a full check found differences) reads all " + B.Count + " files and repairs it");

        // ---------- states and damaged records: everything is read
        var damage = new (string Name, Action<string> Do)[]
        {
            ("needs-repair", root => InstallRecord.WriteHeader(root, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, State = "needs-repair" })),
            ("unreadable header", root => File.WriteAllText(Path.Combine(InstallRecord.Folder(root), "install.json"), "{{ not json")),
            ("garbage files.json", root => File.WriteAllText(FilesJson(root), "{{")),
            ("truncated files.json", root => { var t = File.ReadAllText(FilesJson(root)); File.WriteAllText(FilesJson(root), t.Substring(0, t.Length / 2)); }),
            ("3-item rows", root => InstallRecord.WriteFiles(root, InstallRecord.ReadRecord(root)!.Select(kv => (kv.Key, kv.Value.Size, kv.Value.Ticks)).ToList())),
            ("empty record", root => File.WriteAllText(FilesJson(root), "[]")),
            ("5-item row", root => File.WriteAllText(FilesJson(root), "[[\"game/bin/win64/dota2.exe\",1000,1,\"" + fp32 + "\",1]]")),
            ("repeated path", root => File.WriteAllText(FilesJson(root), "[[\"a\",1,2,\"" + fp32 + "\"],[\"A\",1,2,\"" + fp32 + "\"]]")),
            ("no record", root => File.Delete(FilesJson(root))),
        };
        var di = 0;
        foreach (var d in damage)
        {
            var rd = await RecordedInstall(work, "rec-d" + (di++), fake, h);
            Serve(fake, V2, 7010, "mV2", 2);
            d.Do(rd);
            n = await Reads(async () => r = await h.Go(fake, rd));
            Check(r.Ok && TreeIs(rd, V2) && n == B.Count && InstallRecord.ReadHeader(rd)?.State == "clean", "full pass: " + d.Name + " => every same-size file is read (" + n + " of " + B.Count + "), UPDATE completes (" + r.Outcome + ")");
        }
        var rootU = await RecordedInstall(work, "rec-updating", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        InstallRecord.WriteHeader(rootU, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, State = "updating", TargetManifestId = "mV2", TargetVersion = 7010 });
        n = await Reads(async () => r = await h.Go(fake, rootU));
        Check(r.Ok && TreeIs(rootU, V2) && n == 2, "updating state: the record still vouches for each file by itself (" + n + " read)");

        // ---------- rows for paths the manifest no longer lists, and an interrupted update
        var rootG = await RecordedInstall(work, "rec-gone", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        var oldP = P(rootG, "legacy/old.bin"); Directory.CreateDirectory(Path.GetDirectoryName(oldP)!); File.WriteAllBytes(oldP, Noise(10, 7)); File.SetLastWriteTimeUtc(oldP, DateTime.UtcNow.AddHours(-2));
        var recG = InstallRecord.ReadRecord(rootG)!;
        InstallRecord.WriteFiles(rootG, recG.Select(kv => (kv.Key, kv.Value.Size, kv.Value.Ticks, kv.Value.Fp)).Concat(new[] { ("legacy/old.bin", 10L, File.GetLastWriteTimeUtc(oldP).Ticks, (string?)fp32) }).ToList());
        n = await Reads(async () => r = await h.Go(fake, rootG));
        Check(r.Ok && n == 2 && !File.Exists(oldP), "rows of paths the manifest does not list are ignored for trust; the file an earlier update installed and nobody edited is deleted as before");
        var rootI = await RecordedInstall(work, "rec-cut", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        using (var cts = new CancellationTokenSource())
        {
            h.Ops = new TestOps { Free = Plenty, OnBackupDelete = _ => cts.Cancel() };
            r = await h.Go(fake, rootI, cts.Token);
            h.Ops = new TestOps { Free = Plenty };
        }
        var cutState = InstallRecord.ReadHeader(rootI)?.State;
        n = await Reads(async () => r = await h.Go(fake, rootI));
        Check(cutState == "updating" && r.Ok && TreeIs(rootI, V2) && n >= 1 && n < B.Count && InstallRecord.ReadHeader(rootI)?.State == "clean", "interrupted update (" + cutState + "): resuming reads the swapped and changed files but not every file (" + n + " of " + B.Count + "), and the tree equals V2");

        // ---------- stamps that must not become trusted rows
        var rootD = await RecordedInstall(work, "rec-race", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        h.Ops = new TestOps { Free = Plenty, OnBackupDelete = _ => File.SetLastWriteTimeUtc(P(rootD, "game/dota/steam.inf"), DateTime.UtcNow.AddDays(-20)) };
        r = await h.Go(fake, rootD);
        h.Ops = new TestOps { Free = Plenty };
        Check(r.Ok && InstallRecord.ReadRecord(rootD)!["game/dota/steam.inf"].Fp == null, "swap: a file that changed between the read-back and the stamp gets no fingerprint row, so it is read next time");
        var rootC = await RecordedInstall(work, "rec-during", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        ClientManifest.TryParse(fake.ManifestJson, out var mV, out _);
        var vpkC = P(rootC, "game/dota/maps/dota.vpk");
        var moved = 0;
        var planC = UpdatePlanner.PlanByHash(mV!, rootC, (a, b) => File.SetLastWriteTimeUtc(vpkC, DateTime.UtcNow.AddDays(-30 - moved++)), default)!;
        Check(!planC.Matched.ContainsKey("game/dota/maps/dota.vpk") && !planC.VerifiedAt.ContainsKey("game/dota/maps/dota.vpk") && planC.ChangedList.All(p => !p.File.Path.EndsWith("dota.vpk")), "read: a file whose write time moved while it was read is not stamped (never recorded)");
        var rootRc = NewInstall(work, "rec-racy", B);
        Age(rootRc);
        File.SetLastWriteTimeUtc(P(rootRc, "game/bin/win64/dota2.exe"), DateTime.UtcNow.AddSeconds(-1));
        File.SetLastWriteTimeUtc(P(rootRc, "game/dota/maps/dota.vpk"), DateTime.UtcNow.AddSeconds(-10));
        Serve(fake, B, 7007, "mB", 1);
        r = await h.Go(fake, rootRc);
        var racy = InstallRecord.ReadRecord(rootRc)!;
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && racy["game/bin/win64/dota2.exe"].Fp == null && racy["game/dota/maps/dota.vpk"].Fp != null && racy.Count == B.Count, "racy: a file 1 s older than its read is written without fingerprint, one 10 s older with it, whatever the header says (there is none)");

        // ---------- replan with trusted files and one already swapped
        var rootP = await RecordedInstall(work, "rec-replan", fake, h);
        Serve(fake, V2, 7010, "mV2", 2);
        var switched = false;
        fake.OnFile = rel => { if (rel == "game/dota/steam.inf" && !switched) { switched = true; Serve(fake, V2, 7010, "mV2b", 2); } };
        n = await Reads(async () => r = await h.Go(fake, rootP));
        fake.OnFile = null;
        var recP = InstallRecord.ReadRecord(rootP)!;
        Check(r.Ok && switched && TreeIs(rootP, V2) && n == 3 && recP.Count == V2.Count && InstallRecord.ReadHeader(rootP)?.ManifestId == "mV2b", "replan: the second pass reads only the swapped file again (the changed one is in the run's cache) and trusts the rest (" + n + " read in all; " + r.Outcome + " " + r.Message + ")");

        // ---------- the exact quick check
        var rootQ = await RecordedInstall(work, "rec-quick", fake, h);
        UpdateChecker.ForgetCache();
        var q1 = await Run(fake, Exe(rootQ));
        Check(q1.State == UpdateState.UpToDate && q1.ExactByRecord && q1.UnverifiedFiles == 0 && q1.UnchangedFiles == B.Count && q1.Headline.StartsWith("Up to date by the last record") && q1.Headline.Contains("unchanged since they were last verified"), "quick check: a clean record => 'up to date by the last record', worded as unchanged since last verified (" + q1.Headline + ")");
        File.SetLastWriteTimeUtc(P(rootQ, "game/bin/win64/dota2.exe"), DateTime.UtcNow);
        UpdateChecker.ForgetCache();
        var q2 = await Run(fake, Exe(rootQ));
        Check(q2.State == UpdateState.UpToDate && q2.ChangedFiles == 0 && q2.UnverifiedFiles == 1 && q2.ProbablyDifferFiles == 0 && !q2.Headline.StartsWith("Up to date") && q2.Headline.Contains("1 file cannot be compared"), "quick check: a file with another write time is unverified, not changed, and the headline is not a plain 'Up to date' (" + q2.Headline + ")");
        Serve(fake, VerB3(), 7007, "mB3", 1);
        File.SetLastWriteTimeUtc(P(rootQ, "game/dota/pak01_dir.vpk"), DateTime.UtcNow.AddDays(-1));
        UpdateChecker.ForgetCache();
        var q3 = await Run(fake, Exe(rootQ));
        Check(q3.UnverifiedFiles == 2 && q3.ProbablyDifferFiles == 1 && q3.Headline.Contains("1 probably differ") && !q3.Headline.StartsWith("Up to date"), "quick check: of the unverified files, the one whose recorded content is not the server's is counted as probably different (" + q3.Headline + ")");
        var rootQ2 = await RecordedInstall(work, "rec-quick2", fake, h);
        InstallRecord.WriteHeader(rootQ2, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, State = "clean" });
        Serve(fake, VerB3(), 7007, "mB3", 1);
        UpdateChecker.ForgetCache();
        var q4 = await Run(fake, Exe(rootQ2));
        Check(q4.State == UpdateState.UpdateAvailable && q4.ExactByRecord && q4.ChangedFiles == 1 && !q4.Verified && q4.Headline.Contains("(by the last record)") && UpdateGate.CanUpdate(q4, out _) && q4.Headline.Contains("UPDATE repairs"),
            "exact check: a server's same-size change at the same version is 'update available', opens the UPDATE gate and says it is by the last record (" + q4.Headline + ")");
        r = await h.Go(fake, rootQ2);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent, "exact check: without ForceCompare the version guard still answers 'already current'");
        h.Force = true;
        n = await Reads(async () => r = await h.Go(fake, rootQ2));
        Check(r.Ok && n == 1 && InstallRecord.ReadHeader(rootQ2)?.State == "clean" && Is(rootQ2, new Entry("game/dota/pak01_dir.vpk", fake.Files["game/dota/pak01_dir.vpk"])), "exact check: UPDATE with ForceCompare plans and applies it, reading only that file (" + n + " read; " + r.Outcome + ")");
        r = await h.Go(fake, rootQ2);
        h.Force = false;
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent, "ForceCompare with nothing different says already current (not 'unfinished update completed')");
        var rootNo = NewInstall(work, "rec-norec", B);
        Serve(fake, B, 7007, "mB", 1);
        UpdateChecker.ForgetCache();
        var qn = await Run(fake, Exe(rootNo));
        Check(!qn.ExactByRecord && qn.State == UpdateState.UpToDate && qn.Headline.StartsWith("Up to date by file sizes"), "quick check without a record: the by-size result as before");
        Directory.CreateDirectory(InstallRecord.Folder(rootNo));
        InstallRecord.WriteFiles(rootNo, new[] { ("readme.txt", 0L, 0L) });
        UpdateChecker.ForgetCache();
        Check(!(await Run(fake, Exe(rootNo))).ExactByRecord, "quick check with only 3-item rows: by size as before");
        var rootX = await RecordedInstall(work, "rec-excl", fake, h);
        var exMan = new List<Entry>(B) { new Entry("game/dota/logs/x.txt", new byte[5]) };
        Serve(fake, exMan, 7007, "mEx", 1);
        UpdateChecker.ForgetCache();
        var qe = await Run(fake, Exe(rootX));
        Check(ContentExclusions.IsExcluded("game/dota/logs/x.txt") && qe.MissingFiles == 0 && qe.UnverifiedFiles == 0 && qe.ChangedFiles == 0 && qe.UnchangedFiles == B.Count, "quick check: a path the exclusion rules cover is skipped (not missing, not unverified)");
        var rootT2 = await RecordedInstall(work, "rec-two", fake, h);
        UpdateChecker.ForgetCache();
        var t1 = await Run(fake, Exe(rootT2));
        Serve(fake, VerB3(), 7007, "mB4", 1);
        UpdateChecker.ForgetCache();
        var t2 = await Run(fake, Exe(rootT2));
        Check(t1.State == UpdateState.UpToDate && t2.State == UpdateState.UpdateAvailable && t2.ExactByRecord && UpdateGate.CanUpdate(t2, out _), "two checks around a server change: up to date, then update available with the gate open");
        Serve(fake, B, 7007, "mB", 1);

        // ---------- the full check keeps reading everything and saves the record when nothing is wrong
        var rootF = NewInstall(work, "rec-full", B);
        Age(rootF);
        UpdateChecker.ForgetCache();
        UpdateStatus stF = null!;
        n = await Reads(async () => stF = await Run(fake, Exe(rootF), full: true));
        Check(n == B.Count && stF.Verified && stF.State == UpdateState.UpToDate && stF.RecordWritten && InstallRecord.ReadHeader(rootF) == null && InstallRecord.ReadRecord(rootF)!.Values.All(x => x.Fp != null), "full check: reads all " + B.Count + " files; no differences => it saves files.json with fingerprints, no install header (" + n + " read)");
        n = await Reads(async () => await Run(fake, Exe(rootF), full: true));
        Check(n == B.Count, "full check: with a clean record it still reads every file (" + n + ")");
        var rootF2 = NewInstall(work, "rec-full2", B); Age(rootF2);
        InstallRecord.WriteHeader(rootF2, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, State = "updating" });
        await Run(fake, Exe(rootF2), full: true);
        Check(!File.Exists(FilesJson(rootF2)), "full check: an unfinished install gets no record from it");
        var rootF3 = NewInstall(work, "rec-full3", B); Age(rootF3);
        using (new FileStream(Path.Combine(Directory.CreateDirectory(InstallRecord.Folder(rootF3)).FullName, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var stL = await Run(fake, Exe(rootF3), full: true);
            Check(stL.Verified && !stL.RecordWritten && !File.Exists(FilesJson(rootF3)), "full check: while another launcher holds the update folder it writes nothing");
        }
        Check(fake.Methods.All(m => m == "GET"), "the new paths only issue GET requests");

        // ---------- ForceCompare never leaves an unfinished header behind
        foreach (var st in new[] { "updating", "needs-repair" })
        {
            var rootFc = await RecordedInstall(work, "rec-fc-" + st, fake, h);
            InstallRecord.WriteHeader(rootFc, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, State = st });
            Serve(fake, B, 7007, "mB", 1);
            h.Force = true;
            r = await h.Go(fake, rootFc);
            h.Force = false;
            Check(r.Ok && InstallRecord.ReadHeader(rootFc)?.State == "clean", "ForceCompare with a '" + st + "' header and every file matching completes it to clean, as without the flag (" + r.Outcome + ")");
        }

        // ---------- rows a check wrote are never deleted; rows an update wrote keep today's rule
        List<Entry> Spec(uint ver, params string[] extra)
        {
            var l = VerB();
            l[0] = new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(ver)));
            foreach (var x in extra) l.Add(new Entry("legacy/" + x + ".bin", Noise(40 + x.Length, x.Length)));
            return l;
        }
        // a record made by a full check, then an update whose manifest drops the file
        var rootO = NewInstall(work, "rec-obs", Spec(7007, "obs1"));
        Age(rootO);
        Serve(fake, Spec(7007, "obs1"), 7007, "mO1", 1);
        UpdateChecker.ForgetCache();
        var stO = await Run(fake, Exe(rootO), full: true);
        Check(stO.RecordWritten && InstallRecord.ReadObserved(rootO)!.Contains("legacy/obs1.bin") && InstallRecord.ReadRecord(rootO)!.ContainsKey("legacy/obs1.bin"), "observed: a full check marks every row it wrote as not installed by an update");
        Serve(fake, Spec(7010), 7010, "mO2", 1);
        r = await h.Go(fake, rootO);
        Check(r.Ok && File.Exists(P(rootO, "legacy/obs1.bin")), "observed: an update whose manifest drops a file that only a check recorded does not delete it (" + r.Outcome + ")");
        // a record made by an update: the dropped file is deleted when unchanged
        var oldInst = Spec(7004, "upd1");
        var rootN = NewInstall(work, "rec-upd", oldInst);
        Serve(fake, Spec(7007, "upd1"), 7007, "mU1", 1);
        r = await h.Go(fake, rootN);
        Check(r.Ok && InstallRecord.ReadObserved(rootN)!.Count == 0, "observed: a record made by an update marks nothing");
        Serve(fake, Spec(7010), 7010, "mU2", 1);
        r = await h.Go(fake, rootN);
        Check(r.Ok && !File.Exists(P(rootN, "legacy/upd1.bin")), "observed: with a record made by an update the dropped, unedited file is deleted as before (" + r.Outcome + ")");
        // mixed: one file only recorded by a check, one the next update wrote itself
        var rootM = NewInstall(work, "rec-mix", Spec(7007, "mixa", "mixb"));
        Age(rootM);
        Serve(fake, Spec(7007, "mixa", "mixb"), 7007, "mM1", 1);
        UpdateChecker.ForgetCache();
        await Run(fake, Exe(rootM), full: true);
        var m2 = Spec(7010, "mixa", "mixb");
        m2[m2.Count - 1] = new Entry("legacy/mixb.bin", Noise(77, 5));
        Serve(fake, m2, 7010, "mM2", 1);
        r = await h.Go(fake, rootM);
        var obsM = InstallRecord.ReadObserved(rootM)!;
        Check(r.Ok && obsM.Contains("legacy/mixa.bin") && !obsM.Contains("legacy/mixb.bin"), "observed: a mark stays on a carried file and goes away for a file the update wrote itself");
        Serve(fake, Spec(7011), 7011, "mM3", 1);
        r = await h.Go(fake, rootM);
        Check(r.Ok && File.Exists(P(rootM, "legacy/mixa.bin")) && !File.Exists(P(rootM, "legacy/mixb.bin")), "observed: mixed record, the dropped file a check recorded stays, the one an update wrote is deleted (" + r.Outcome + ")");
        File.WriteAllText(Path.Combine(InstallRecord.Folder(rootM), "observed.json"), "{{");
        Check(InstallRecord.ReadObserved(rootM) == null, "observed: an unreadable mark file reads as unknown (nothing is deleted)");

        // ---------- Steam install: trusted files, and the check before the state file
        fake.SteamInfo = SteamJson(27133699);
        var rootS = SteamInstall(work, "rec-steam", VerA(), LaptopAcf(), out var acfS);
        Age(rootS);
        Serve(fake, B, 7007, "mB", 27133699);
        h.SteamRunning = () => false;
        r = await h.Go(fake, rootS);
        Check(r.Ok && TreeIs(rootS, B), "steam: the first update of the install reads everything and records Steam (" + r.Outcome + ")");
        Age(rootS);
        UpdateChecker.ForgetCache();
        var stS = await Run(fake, Exe(rootS), full: true);
        Check(stS.Verified && stS.RecordWritten && stS.SteamUpdateOffered, "steam: a full check of a Steam install that UPDATE may change saves the record");
        fake.SteamInfo = SteamJson(27133700);
        Serve(fake, V2, 7010, "mV2", 27133700);
        var acfBefore = Bytes(acfS);
        var exeS = P(rootS, "game/bin/win64/dota2.exe");
        h.BeforeAcf = () => { var b = File.ReadAllBytes(exeS); b[5] ^= 0xFF; File.WriteAllBytes(exeS, b); };
        n = await Reads(async () => r = await h.Go(fake, rootS));
        h.BeforeAcf = null;
        Check(r.Outcome == ApplyOutcome.SteamRecordFailed && n == 2 && Bytes(acfS).SequenceEqual(acfBefore), "steam: a trusted file modified between the plan and the state file stops the write (" + n + " read; " + r.Outcome + ")");
        var rootS2 = SteamInstall(work, "rec-steam2", VerA(), LaptopAcf(), out var acfS2);
        Age(rootS2);
        fake.SteamInfo = SteamJson(27133699); Serve(fake, B, 7007, "mB", 27133699);
        await h.Go(fake, rootS2); Age(rootS2); UpdateChecker.ForgetCache(); await Run(fake, Exe(rootS2), full: true);
        fake.SteamInfo = SteamJson(27133700); Serve(fake, V2, 7010, "mV2", 27133700);
        n = await Reads(async () => r = await h.Go(fake, rootS2));
        Check(r.Ok && n == 2 && TreeIs(rootS2, V2) && L1.GetString(Bytes(acfS2)).Contains("27133700"), "steam: trusted files pass the state-file check without being read again (" + n + " read; " + r.Outcome + " " + r.Message + ")");
        var rootS3 = SteamInstall(work, "rec-steam3", VerA(), LaptopAcf(), out _);
        Age(rootS3);
        fake.SteamInfo = SteamJson(27133699); Serve(fake, B, 7007, "mB", 27133699);
        await h.Go(fake, rootS3); Age(rootS3); UpdateChecker.ForgetCache(); await Run(fake, Exe(rootS3), full: true);
        fake.SteamInfo = SteamJson(27133700); Serve(fake, V2, 7010, "mV2", 27133700);
        h.Ops = new TestOps { Free = Plenty, OnBackupDelete = _ => File.SetLastWriteTimeUtc(P(rootS3, "game/dota/steam.inf"), DateTime.UtcNow.AddDays(-5)) };
        r = await h.Go(fake, rootS3);
        h.Ops = new TestOps { Free = Plenty };
        Check(r.Ok && InstallRecord.ReadRecord(rootS3)!["game/dota/steam.inf"].Fp == null, "steam: a swapped file whose stamp was refused is read again by the state-file check and passes (" + r.Outcome + " " + r.Message + ")");
        fake.SteamInfo = null;
    }
}
