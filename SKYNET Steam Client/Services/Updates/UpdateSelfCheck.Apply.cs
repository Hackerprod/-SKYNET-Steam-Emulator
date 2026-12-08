using System.Text;
using SKYNET.Content;

namespace SKYNET.Client.Services.Updates;

/// <summary>Self-check of the update applier: fixture installs A (7004), B (7007) and C (7010), a fake server, injected disk, lock and antivirus faults.</summary>
internal static partial class UpdateSelfCheck
{
    private const long Plenty = 100L * 1024 * 1024 * 1024;

    private static int Ioe(int code) => unchecked((int)(0x80070000u | (uint)code));

    private sealed class TestOps : RealFileOps
    {
        public long? Free;
        public Func<long>? FreeFn;
        public int WriteFailAfter = -1, Writes, WriteCode = 0x70;
        public int OpenPartFailures;
        public int ProbeFailures, ProbeDenied;
        public int ReplaceFailures, ReplaceCode = 32, ReplaceCalls;
        public string PartialReplace = "";           // a File.Replace error code: really moves dest to backup, then throws it
        public bool CorruptAfterReplace;
        public bool FailBackupRestore;
        public Action<string>? OnBackupDelete;        // called when a finished swap deletes its backup: after the read-back, before the stamp is taken
        public override void Delete(string path) { base.Delete(path); if (OnBackupDelete != null && path.Contains("backup")) OnBackupDelete(path); }
        public Func<string, long>? FreeByPath;
        public int Copies;
        public override long FreeSpace(string path) => FreeByPath != null ? FreeByPath(path) : FreeFn != null ? FreeFn() : Free ?? base.FreeSpace(path);
        public override void Copy(string from, string to) { Copies++; base.Copy(from, to); }
        public override FileStream OpenPart(string path, long length)
        {
            if (OpenPartFailures > 0) { OpenPartFailures--; throw new IOException("disk full", Ioe(0x70)); }
            return base.OpenPart(path, length);
        }
        public override void Write(FileStream part, long offset, byte[] buffer, int count)
        {
            if (WriteFailAfter >= 0 && Writes++ >= WriteFailAfter) throw new IOException("no space", Ioe(WriteCode));
            base.Write(part, offset, buffer, count);
        }
        public override void ProbeExclusive(string dest)
        {
            if (ProbeDenied > 0) { ProbeDenied--; throw new UnauthorizedAccessException("access denied"); }
            if (ProbeFailures > 0) { ProbeFailures--; throw new IOException("in use", Ioe(32)); }
            base.ProbeExclusive(dest);
        }
        public override void Replace(string part, string dest, string backup)
        {
            ReplaceCalls++;
            if (ReplaceFailures > 0) { ReplaceFailures--; throw new IOException("sharing violation", Ioe(ReplaceCode)); }
            if (PartialReplace.Length > 0)
            {
                var code = int.Parse(PartialReplace);
                PartialReplace = "";
                File.Move(dest, backup);                       // what a failed File.Replace leaves behind
                throw new IOException("replace failed half way", Ioe(code));
            }
            base.Replace(part, dest, backup);
            if (CorruptAfterReplace)
            {
                CorruptAfterReplace = false;
                using var fs = new FileStream(dest, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                fs.Seek(3, SeekOrigin.Begin);
                var b = fs.ReadByte();
                fs.Seek(3, SeekOrigin.Begin);
                fs.WriteByte((byte)(b ^ 0xFF));
            }
        }
        public override void Move(string from, string to)
        {
            if (FailBackupRestore && from.Contains("backup")) throw new IOException("cannot restore", Ioe(5));
            base.Move(from, to);
        }
    }

    private static byte[] Blocks(int tail, params int[] seeds)
    {
        var parts = new List<byte[]>();
        foreach (var sd in seeds) parts.Add(Noise(1024 * 1024, sd));
        parts.Add(Noise(tail, 13));
        return parts.SelectMany(x => x).ToArray();
    }

    private static List<Entry> VerA() => new()
    {
        new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(7004))),
        new Entry("game/bin/win64/dota2.exe", Noise(1000, 1)),
        new Entry("game/dota/pak01_dir.vpk", Blocks(4321, 10, 11, 12)),
        new Entry("game/dota/maps/dota.vpk", Noise(1024 * 1024, 3)),
        new Entry("legacy/a.bin", Noise(300, 20)),
        new Entry("legacy/b.bin", Noise(300, 21)),
        new Entry("sub dir/caf\u00e9.txt", Noise(50, 4)),
    };

    private static List<Entry> VerB() => new()
    {
        new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(7007))),
        new Entry("game/bin/win64/dota2.exe", Noise(1000, 1)),
        new Entry("game/dota/pak01_dir.vpk", Blocks(4321, 110, 111, 12)),
        new Entry("game/dota/maps/dota.vpk", Noise(1024 * 1024, 3)),
        new Entry("game/dota/new.bin", Noise(2 * 1024 * 1024 + 500 * 1024, 30)),
        new Entry("legacy/a.bin", Noise(300, 20)),
        new Entry("legacy/b.bin", Noise(300, 21)),
        new Entry("sub dir/caf\u00e9.txt", Noise(51, 5)),
    };

    private static List<Entry> VerC() => new()
    {
        new Entry("game/dota/steam.inf", Encoding.ASCII.GetBytes(SteamInf(7010))),
        new Entry("game/bin/win64/dota2.exe", Noise(1000, 2)),
        new Entry("game/dota/pak01_dir.vpk", Blocks(4321, 110, 211, 12)),
        new Entry("game/dota/maps/dota.vpk", Noise(900000, 33)),
        new Entry("game/dota/new.bin", Noise(3 * 1024 * 1024 + 7, 31)),
    };

    // bytes a download must move to turn the old entries into the new ones: the 1 MiB chunks that differ at the same offset
    private static long Expect(List<Entry> old, List<Entry> nu)
    {
        long total = 0;
        foreach (var n in nu)
        {
            var o = old.FirstOrDefault(x => x.Path == n.Path);
            for (var off = 0; off < n.Data.Length; off += 1024 * 1024)
            {
                var len = Math.Min(1024 * 1024, n.Data.Length - off);
                var same = o != null && off + len <= o.Data.Length;
                for (var i = 0; same && i < len; i++) same = o!.Data[off + i] == n.Data[off + i];
                if (!same) total += len;
            }
        }
        return total;
    }

    private static string Exe(string root) => Path.Combine(root, "game", "bin", "win64", "dota2.exe");

    private static string P(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    private static string NewInstall(string work, string name, List<Entry> entries)
    {
        var root = Path.Combine(work, name, "dota 2 beta");
        Write(root, entries);
        return root;
    }

    private static void Serve(Fake f, List<Entry> entries, uint version, string id, ulong build = 1)
    {
        f.Files = entries.ToDictionary(e => e.Path, e => e.Data);
        f.ManifestJson = ManifestOf(entries, version, id);
        f.Version = version; f.ManifestId = id; f.BuildId = build;
    }

    private static bool TreeIs(string root, List<Entry> entries)
    {
        foreach (var e in entries)
        {
            var p = P(root, e.Path);
            if (!File.Exists(p) || !File.ReadAllBytes(p).SequenceEqual(e.Data)) return false;
        }
        return true;
    }

    private static bool Is(string root, Entry e) => File.Exists(P(root, e.Path)) && File.ReadAllBytes(P(root, e.Path)).SequenceEqual(e.Data);

    private sealed class Harness
    {
        public List<int> Delays = new();
        public List<ProcessEntry> Procs = new();
        public TestOps Ops = new() { Free = Plenty };
        public Action<ApplyProgress>? OnProgress;
        public UpdateClient? Client;
        public Func<CancellationToken, Task<string?>> Token = Tok;
        public Func<int, CancellationToken, Task>? DelayFn;
        public Action? BeforeFinish;
        public Action<string>? Log;
        public Func<CancellationToken, Task<SteamCloseOutcome>>? EnsureClosed;
        public Func<bool> SteamRunning = () => false;
        public Action? BeforeAcf;
        public Action<string>? AcfHook;
        public Func<string, long, string?>? Alt;
        public bool Trust = true, Force;
        public Task<ApplyResult> Go(Fake f, string root, CancellationToken ct = default)
        {
            return UpdateApplier.ApplyAsync(new ApplyRequest
            {
                ExePath = Exe(root), AppId = 570, BaseUrl = f.BaseUrl, Token = Token, Ops = Ops, Client = Client,
                Processes = () => Procs, MinMargin = 1024 * 1024, BeforeFinish = BeforeFinish, Log = Log,
                Delay = DelayFn ?? ((ms, c) => { lock (Delays) Delays.Add(ms); c.ThrowIfCancellationRequested(); return Task.CompletedTask; }),
                Progress = p => OnProgress?.Invoke(p),
                EnsureSteamClosed = EnsureClosed, SteamRunning = SteamRunning, BeforeAcf = BeforeAcf, AcfHook = AcfHook, AltBackupFolder = Alt,
                Now = () => new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero),
                TrustRecord = Trust, ForceCompare = Force
            }, ct);
        }
    }

    private static bool NoUpdateFolder(string root) => !Directory.Exists(Path.Combine(root, ".skynet-update"));

    private static int Count(string folder) => Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length : 0;

    private static async Task<ApplyResult> Bounded(Task<ApplyResult> t, int ms)
    {
        return await Task.WhenAny(t, Task.Delay(ms)) == t ? await t : new ApplyResult { Outcome = ApplyOutcome.Failed, Message = "hung" };
    }

    private static async Task ApplyChecks(string work)
    {
        var A = VerA(); var B = VerB(); var C = VerC();
        using var fake = new Fake();
        var h = new Harness();
        ApplyResult r;
        int hitsBefore;

        // ---------- guards, unit level
        Check(VersionGuard.Evaluate(7007, 0, 0, 7010, 0).Proceed, "guard: server newer than steam.inf => proceed");
        var newer = VersionGuard.Evaluate(7010, 0, 0, 7007, 0);
        Check(newer.Verdict == GuardVerdict.LocalNewer && newer.Message.Contains("7010") && newer.Message.Contains("older"), "guard: local newer => nothing, says so");
        Check(VersionGuard.Evaluate(7007, 0, 0, 7007, 0).Verdict == GuardVerdict.AlreadyCurrent, "guard: equal => already current");
        Check(VersionGuard.Evaluate(7007, 0, 5, 7007, 9).Proceed && VersionGuard.Evaluate(0, 7007, 5, 7007, 9).Proceed, "guard: same version with a higher server build than the recorded one (hotfix) => proceed");
        Check(VersionGuard.Evaluate(7007, 0, 9, 7007, 9).Verdict == GuardVerdict.AlreadyCurrent && VersionGuard.Evaluate(7007, 0, 9, 7007, 5).Verdict == GuardVerdict.LocalNewer, "guard: same version, equal build => already current; lower server build => local newer");
        Check(VersionGuard.Evaluate(7007, 0, 0, 7007, 9).Verdict == GuardVerdict.AlreadyCurrent && VersionGuard.Evaluate(7007, 0, 5, 7007, 0).Verdict == GuardVerdict.AlreadyCurrent && VersionGuard.Evaluate(7010, 0, 5, 7007, 9).Verdict == GuardVerdict.LocalNewer, "guard: an unknown (zero) build on either side is unchanged; a higher local version never proceeds");
        Check(!UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 9, ServerBuild = 9 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 9, ServerBuild = 5 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 0, ServerBuild = 9 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 5, ServerBuild = 0 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7010, ServerVersion = 7007, RecordedBuild = 5, ServerBuild = 9 }, out _)
              && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpToDate, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 5, ServerBuild = 9 }, out _)
              && UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7007, RecordedBuild = 5, ServerBuild = 9 }, out _), "gate: a same-version hotfix build enables UPDATE after a normal check; equal, lower, unknown builds and a higher local version do not");
        Check(VersionGuard.Evaluate(0, 0, 0, 7007, 0).Verdict == GuardVerdict.Unknown, "guard: steam.inf unreadable and no record => refused");
        Check(VersionGuard.Evaluate(0, 7010, 0, 7007, 0).Verdict == GuardVerdict.LocalNewer && VersionGuard.Evaluate(0, 7004, 0, 7007, 0).Proceed, "guard: the record stands in only when steam.inf is unreadable");
        Check(VersionGuard.Evaluate(7004, 0, 500, 7007, 400).Verdict == GuardVerdict.LocalNewer, "guard: a recorded build newer than the server's refuses even with an older steam.inf");
        Check(VersionGuard.Evaluate(7004, 0, 0, 0, 0).Verdict == GuardVerdict.Unknown, "guard: a server that names no version is refused");

        // ---------- A -> B
        var rootAB = NewInstall(work, "ab", A);
        Directory.CreateDirectory(P(rootAB, "skynet_ws")); File.WriteAllText(P(rootAB, "skynet_ws/keep.txt"), "mine");
        Directory.CreateDirectory(P(rootAB, "game/dota/cfg")); File.WriteAllText(P(rootAB, "game/dota/cfg/user_mine.cfg"), "cfg");
        File.WriteAllText(P(rootAB, "extra.txt"), "mine");
        Serve(fake, B, 7007, "mB", 200);
        fake.Methods.Clear(); fake.Auth.Clear(); fake.Ranges.Clear();
        r = await h.Go(fake, rootAB);
        var expectAB = Expect(A, B);
        Check(r.Ok && TreeIs(rootAB, B), "A->B: the tree matches B byte for byte (" + r.Outcome + " " + r.Message + ")");
        Check(r.BytesDownloaded == expectAB && r.BytesDownloaded < B.Sum(e => (long)e.Data.Length), "A->B: only what changed was downloaded (" + r.BytesDownloaded + " of expected " + expectAB + ")");
        Check(fake.Methods.All(m => m == "GET") && fake.Auth.All(a => a == "Bearer tok-1"), "A->B: only GET requests, always with the Bearer token");
        Check(fake.Ranges.Count > 0 && fake.Ranges.Last().Path == "game/dota/steam.inf", "A->B: steam.inf is the last file requested and confirmed");
        Check(File.ReadAllText(P(rootAB, "extra.txt")) == "mine" && File.ReadAllText(P(rootAB, "skynet_ws/keep.txt")) == "mine" && File.ReadAllText(P(rootAB, "game/dota/cfg/user_mine.cfg")) == "cfg", "A->B: the user's own files are untouched");
        var hdr = InstallRecord.ReadHeader(rootAB);
        Check(hdr != null && hdr.State == "clean" && hdr.ManifestId == "mB" && hdr.ClientVersion == 7007 && hdr.BuildId == 200 && hdr.FromVersion == 7004, "A->B: install.json records the manifest, versions and a clean state");
        Check(Count(P(rootAB, ".skynet-update/staging")) == 0 && !File.Exists(P(rootAB, ".skynet-update/journal.json")) && !Directory.Exists(P(rootAB, ".skynet-update/backup")), "A->B: staging, backups and the journal are gone after a clean finish");
        var snapshot = Snapshot(rootAB);
        r = await h.Go(fake, rootAB);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && Snapshot(rootAB) == snapshot, "A->B: running again says it is already current and changes nothing");

        // ---------- B -> C: deletes what the earlier update installed, only that
        File.AppendAllText(P(rootAB, "legacy/b.bin"), "user edit");
        Serve(fake, C, 7010, "mC", 300);
        r = await h.Go(fake, rootAB);
        Check(r.Ok && TreeIs(rootAB, C), "B->C: the tree matches C (" + r.Outcome + " " + r.Message + ")");
        Check(!File.Exists(P(rootAB, "legacy/a.bin")) && !File.Exists(P(rootAB, "sub dir/caf\u00e9.txt")), "B->C: files of the previous index that C drops are deleted");
        Check(File.Exists(P(rootAB, "legacy/b.bin")) && File.Exists(P(rootAB, "extra.txt")) && File.Exists(P(rootAB, "skynet_ws/keep.txt")), "B->C: a dropped file the user edited, and the user's own files, are kept");
        Check(r.BytesDownloaded == Expect(B, C), "B->C: bytes downloaded equal the changed chunks (" + r.BytesDownloaded + " vs " + Expect(B, C) + ")");

        // ---------- A -> C directly
        var rootAC = NewInstall(work, "ac", A);
        r = await h.Go(fake, rootAC);
        Check(r.Ok && TreeIs(rootAC, C) && File.Exists(P(rootAC, "legacy/a.bin")), "A->C: the tree matches C; with no earlier record nothing is deleted (obsolete files stay)");

        // ---------- never downgrade
        var rootNew = NewInstall(work, "newer", C);
        Serve(fake, B, 7007, "mB", 200);
        var snapNew = Snapshot(rootNew); hitsBefore = fake.FileHits;
        r = await h.Go(fake, rootNew);
        Check(r.Outcome == ApplyOutcome.LocalNewer && r.Message.Contains("7010") && r.Message.Contains("7007") && Snapshot(rootNew) == snapNew && fake.FileHits == hitsBefore && NoUpdateFolder(rootNew), "downgrade: local 7010 vs server 7007 => nothing written, nothing requested, message names both");
        Serve(fake, C, 7010, "mC", 300);
        r = await h.Go(fake, rootNew);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && SnapshotGame(rootNew) == SnapshotGame2(snapNew), "downgrade: equal version => no game file touched, says you already have it");
        Serve(fake, C, 7010, "mC2", 999);
        r = await h.Go(fake, rootNew);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && SnapshotGame(rootNew) == SnapshotGame2(snapNew), "downgrade: same version, higher server build (hotfix) => no game file touched");
        Serve(fake, B, 7007, "mB", 200);
        var rootBlind = NewInstall(work, "blind", A);
        File.WriteAllText(P(rootBlind, "game/dota/steam.inf"), "garbage");
        var snapBlind = Snapshot(rootBlind);
        r = await h.Go(fake, rootBlind);
        Check(r.Outcome == ApplyOutcome.CannotDetermine && Snapshot(rootBlind) == snapBlind, "downgrade: unreadable steam.inf and no record => refused, nothing written");
        InstallRecord.WriteHeader(rootBlind, 570, new InstallHeader { ManifestId = "x", ClientVersion = 7010, State = "clean" });
        r = await h.Go(fake, rootBlind);
        Check(r.Outcome == ApplyOutcome.LocalNewer, "downgrade: unreadable steam.inf, the record says 7010 => refused as newer");
        InstallRecord.WriteHeader(rootBlind, 570, new InstallHeader { ManifestId = "x", ClientVersion = 7004, State = "clean" });
        r = await h.Go(fake, rootBlind);
        Check(r.Ok && TreeIs(rootBlind, B), "downgrade: unreadable steam.inf, the record says 7004 => updates");
        var rootBuild = NewInstall(work, "build", A);
        InstallRecord.WriteHeader(rootBuild, 570, new InstallHeader { ManifestId = "x", ClientVersion = 7004, BuildId = 900, State = "clean" });
        var snapBuild = Snapshot(rootBuild);
        r = await h.Go(fake, rootBuild);
        Check(r.Outcome == ApplyOutcome.LocalNewer && Snapshot(rootBuild) == snapBuild, "downgrade: a server that publishes a lower build than the record => refused, nothing written");

        // ---------- hotfix: the same ClientVersion, a higher build id and one differing file
        var D = VerB(); D[2] = new Entry("game/dota/pak01_dir.vpk", Blocks(4321, 110, 311, 12));
        var rootHf = NewInstall(work, "hotfix", B);
        InstallRecord.WriteHeader(rootHf, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 100, State = "clean" });
        Serve(fake, D, 7007, "mD", 200);
        UpdateChecker.ForgetCache();
        var stHf = await Run(fake, Exe(rootHf));
        Check(stHf.State == UpdateState.UpdateAvailable && !stHf.Verified && stHf.HotfixBuild && stHf.RecordedBuild == 100 && stHf.ServerBuild == 200 && UpdateGate.CanUpdate(stHf, out _)
              && stHf.Headline.StartsWith("Update available: the server has a newer build of version 7007 (hotfix).") && !stHf.Headline.Contains("repairs"), "hotfix: a normal check offers UPDATE and says so (" + stHf.Headline + ")");
        r = await h.Go(fake, rootHf);
        var hdrHf = InstallRecord.ReadHeader(rootHf);
        Check(r.Ok && TreeIs(rootHf, D) && hdrHf != null && hdrHf.State == "clean" && hdrHf.BuildId == 200 && hdrHf.ManifestId == "mD" && hdrHf.ClientVersion == 7007, "hotfix: UPDATE applies the differing file; the record ends clean with the new build (" + r.Outcome + " " + r.Message + ")");
        r = await h.Go(fake, rootHf);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent, "hotfix: pressing UPDATE again says it is already current");
        UpdateChecker.ForgetCache();
        var stHf2 = await Run(fake, Exe(rootHf));
        Check(stHf2.State == UpdateState.UpToDate && !stHf2.HotfixBuild && !UpdateGate.CanUpdate(stHf2, out _), "hotfix: after the update the check says up to date");
        var rootHfEq = NewInstall(work, "hotfixeq", B);
        InstallRecord.WriteHeader(rootHfEq, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 200, State = "clean" });
        var snapEq = Snapshot(rootHfEq);
        r = await h.Go(fake, rootHfEq);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && Snapshot(rootHfEq) == snapEq, "hotfix: the recorded build equal to the server's => nothing");
        var rootHfNew = NewInstall(work, "hotfixnewer", B);
        InstallRecord.WriteHeader(rootHfNew, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 300, State = "clean" });
        var snapNewer = Snapshot(rootHfNew);
        r = await h.Go(fake, rootHfNew);
        Check(r.Outcome == ApplyOutcome.LocalNewer && Snapshot(rootHfNew) == snapNewer, "hotfix: a recorded build higher than the server's => refused, nothing written");
        Serve(fake, B, 7007, "mB", 200);

        // ---------- steam managed: check only
        var steamLib = Path.Combine(work, "steamlib");
        var steamRoot = Path.Combine(steamLib, "steamapps", "common", "dota 2 beta");
        Write(steamRoot, A);
        File.WriteAllText(Path.Combine(steamLib, "steamapps", "appmanifest_570.acf"), "\"AppState\" { \"appid\" \"570\" }");
        var snapSteam = Snapshot(steamLib); hitsBefore = fake.FileHits;
        r = await h.Go(fake, steamRoot);
        Check(r.Outcome == ApplyOutcome.SteamManaged && Snapshot(steamLib) == snapSteam && fake.FileHits == hitsBefore, "steam: an install with appmanifest_570.acf above it is never updated: nothing written or requested");
        var steamStatus = new UpdateStatus { State = UpdateState.UpdateAvailable, ManagedBySteam = true, LocalVersion = 7004, ServerVersion = 7007 };
        Check(!UpdateGate.CanUpdate(steamStatus, out var why) && why.Contains("Steam"), "steam: the UPDATE button is disabled with the reason");
        Check(UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7004, ServerVersion = 7007 }, out _) && !UpdateGate.CanUpdate(new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7010, ServerVersion = 7007 }, out _) && !UpdateGate.CanUpdate(null, out _), "gate: enabled only for a newer server on a non-Steam install after a check");

        // ---------- game or dedicated server running
        var rootBusy = NewInstall(work, "busy", A);
        var snapBusy = Snapshot(rootBusy);
        h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", Exe(rootBusy)) };
        r = await h.Go(fake, rootBusy);
        Check(r.Outcome == ApplyOutcome.GameRunning && Snapshot(rootBusy) == snapBusy, "busy: a process running from the install blocks the update, nothing written");
        h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", null) };
        Check((await h.Go(fake, rootBusy)).Outcome == ApplyOutcome.GameRunning, "busy: a dota2 process whose path cannot be read counts as running");
        h.Procs = new List<ProcessEntry> { new ProcessEntry("notepad", @"C:\Windows\notepad.exe"), new ProcessEntry("dota2", Path.Combine(work, "elsewhere", "dota2.exe")) };
        r = await h.Go(fake, rootBusy);
        Check(r.Ok, "busy: unrelated processes and a game from another folder do not block");
        h.Procs = new List<ProcessEntry>();
        ApplyRun.BusyThrottleMs = 0;
        var rootMid = NewInstall(work, "busymid", A);
        var started = false;
        h.OnProgress = p => { if (p.Phase == ApplyPhase.Updating && p.FileIndex >= 2 && !started) { started = true; h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", Exe(rootMid)) }; } };
        r = await h.Go(fake, rootMid);
        h.OnProgress = null; h.Procs = new List<ProcessEntry>();
        Check(r.Outcome == ApplyOutcome.GameRunning && r.Resumable && Is(rootMid, A[0]), "busy: a game started mid-update stops it before the next replacement; steam.inf is still the old one");
        r = await h.Go(fake, rootMid);
        Check(r.Ok && TreeIs(rootMid, B), "busy: closing the game and pressing UPDATE again finishes");
        ApplyRun.BusyThrottleMs = 2000;

        // ---------- second launcher on the same install
        var rootLock = NewInstall(work, "lock", A);
        var gate = new ManualResetEventSlim(false); var reached = new ManualResetEventSlim(false);
        h.OnProgress = p => { if (p.Phase == ApplyPhase.Updating && !reached.IsSet) { reached.Set(); gate.Wait(10000); } };
        var first = Task.Run(() => h.Go(fake, rootLock));
        reached.Wait(10000);
        var second = await new Harness().Go(fake, rootLock);
        gate.Set(); h.OnProgress = null;
        var firstResult = await first;
        Check(second.Outcome == ApplyOutcome.AnotherUpdate && firstResult.Ok && TreeIs(rootLock, B), "lock: a second launcher on the same install is refused while the first one runs");

        // ---------- traversal, reparse points, exclusions
        var rootEvil = NewInstall(work, "evil", A);
        var snapEvil = Snapshot(rootEvil);
        var saveJson = fake.ManifestJson;
        fake.ManifestJson = ManifestOf(new[] { new Entry("ok.txt", new byte[3]), new Entry("../evil.txt", new byte[3]) }, 7007, "mB");
        r = await h.Go(fake, rootEvil);
        Check(r.Outcome == ApplyOutcome.BadManifest && Snapshot(rootEvil) == snapEvil && !File.Exists(Path.Combine(rootEvil, "..", "evil.txt")), "hostile: a manifest with a traversal name is refused whole, nothing written");
        fake.ManifestJson = saveJson;
        var outside = Path.Combine(work, "outside"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "marker.txt"), "outside");
        var rootJ = NewInstall(work, "junction", A);
        var mapsDir = P(rootJ, "game/dota/maps");
        Directory.Delete(mapsDir, true);
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + mapsDir + "\" \"" + outside + "\"") { UseShellExecute = false, CreateNoWindow = true })!;
        mk.WaitForExit(15000);
        if (Directory.Exists(mapsDir) && (File.GetAttributes(mapsDir) & FileAttributes.ReparsePoint) != 0)
        {
            var outsideBefore = Snapshot(outside);
            var rootJSnap = Snapshot(rootJ);
            Serve(fake, B, 7007, "mB", 200);
            r = await h.Go(fake, rootJ);
            Check(r.Outcome == ApplyOutcome.UnsafePath && Snapshot(outside) == outsideBefore && Snapshot(rootJ) == rootJSnap && NoUpdateFolder(rootJ), "reparse: a junction on an existing folder of a file's path refuses the whole update before writing; the target is untouched");
            Directory.Delete(mapsDir);
        }
        else Check(false, "reparse: could not create a junction for the test");
        Check(PathSafety.HasReparse(rootJ, P(rootJ, "game/dota/steam.inf")) == false, "reparse: plain folders are not flagged");
        Serve(fake, B, 7007, "mB", 200);

        var rootEx = NewInstall(work, "excl", A);
        var exclusions = new[] { "game/dota/cfg/user_x.cfg", "skynet_ws/a.txt", "SKYNET/steam_api.ini", "dota_addons/z.txt", "steamapps/a.txt", "game/bin/win64/SKYNETx.dll", "game/dota/gone.log" };
        foreach (var x in exclusions.Take(2)) { var pth = P(rootEx, x); Directory.CreateDirectory(Path.GetDirectoryName(pth)!); File.WriteAllText(pth, "local"); }
        var withEx = B.Concat(exclusions.Select(x => new Entry(x, Noise(10, 77)))).ToList();
        Serve(fake, withEx, 7007, "mBx", 200);
        InstallRecord.WriteFiles(rootEx, new[] { ("game/dota/cfg/user_old.cfg", 3L, File.GetLastWriteTimeUtc(rootEx).Ticks), ("legacy/zzz.bin", 3L, 0L) });
        File.WriteAllText(P(rootEx, "game/dota/cfg/user_old.cfg"), "abc");
        InstallRecord.WriteFiles(rootEx, new[] { ("game/dota/cfg/user_old.cfg", 3L, File.GetLastWriteTimeUtc(P(rootEx, "game/dota/cfg/user_old.cfg")).Ticks) });
        r = await h.Go(fake, rootEx);
        var skipped = exclusions.Skip(2).All(x => !File.Exists(P(rootEx, x)));
        Check(r.Ok && TreeIs(rootEx, B) && skipped && File.ReadAllText(P(rootEx, "skynet_ws/a.txt")) == "local" && File.ReadAllText(P(rootEx, "game/dota/cfg/user_x.cfg")) == "local", "exclusions: manifest entries under user/SKYNET/steamapps/addon/log rules are neither written nor overwritten (" + r.Message + ")");
        Check(File.Exists(P(rootEx, "game/dota/cfg/user_old.cfg")), "exclusions: an excluded file named by the previous record is not deleted");
        Serve(fake, B, 7007, "mB", 200);

        // ---------- disk space
        var rootSp = NewInstall(work, "space", A);
        var snapSp = Snapshot(rootSp);
        h.Ops = new TestOps { Free = 2 * 1024 * 1024 };
        r = await h.Go(fake, rootSp);
        Check(r.Outcome == ApplyOutcome.NotEnoughSpace && r.Message.Contains("MB") && Snapshot(rootSp) == snapSp && NoUpdateFolder(rootSp), "space: not enough room is refused up front with the sizes, nothing touched, no staging created");
        var plan = new UpdatePlan();
        plan.ChangedList.Add(new PlannedFile(new ManifestFile("a", 10_000_000, new byte[0]), 4_000_000));
        plan.ChangedList.Add(new PlannedFile(new ManifestFile("b", 30_000_000, new byte[0]), -1));
        var required = DiskSpace.Required(plan, 0, 1);
        Check(required == 36_000_000 + 60_000_000 + 800_000 && DiskSpace.Required(plan, 5_000_000, 1) == required - 5_000_000, "space: required = growth + 2 x largest file + margin, less staging files that already exist");
        h.Ops = new TestOps { Free = Plenty, WriteFailAfter = 2 };
        var rootFull = NewInstall(work, "full", A);
        r = await h.Go(fake, rootFull);
        Check(r.Outcome == ApplyOutcome.DiskFull && r.Resumable && r.Message.Contains("disk is full") && Is(rootFull, A[0]) && Count(P(rootFull, ".skynet-update/staging")) > 0, "disk full while writing (0x70): stops, keeps the staging files, the install still reads as old");
        Check(InstallRecord.ReadHeader(rootFull)?.State == "updating", "disk full: install.json says updating, so the install is known to be unfinished");
        h.Ops = new TestOps { Free = Plenty };
        r = await h.Go(fake, rootFull);
        Check(r.Ok && TreeIs(rootFull, B), "disk full: freeing space and pressing UPDATE resumes and finishes");
        h.Ops = new TestOps { Free = Plenty, OpenPartFailures = 1 };
        var rootFull2 = NewInstall(work, "full2", A);
        r = await h.Go(fake, rootFull2);
        Check(r.Outcome == ApplyOutcome.DiskFull && TreeIs(rootFull2, A), "disk full while reserving the staging file: stops, originals intact");
        h.Ops = new TestOps { Free = Plenty };
        Check((await h.Go(fake, rootFull2)).Ok, "disk full: the next try works");
        var rootFree = NewInstall(work, "freeper", A);
        var calls = 0;
        h.Ops = new TestOps { FreeFn = () => ++calls <= 1 ? Plenty : 1024 };
        r = await h.Go(fake, rootFree);
        Check(r.Outcome == ApplyOutcome.NotEnoughSpace && r.Resumable && TreeIs(rootFree, A), "space: the check before each file (the disk is shared) stops a file that no longer fits");
        h.Ops = new TestOps { Free = Plenty };
        Check((await h.Go(fake, rootFree)).Ok, "space: it resumes once there is room");

        // ---------- locked files and antivirus
        var rootLk = NewInstall(work, "locked", A);
        var holder = new FileStream(P(rootLk, "game/dota/pak01_dir.vpk"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var delays = 0;
        h.DelayFn = (ms, c) => { if (++delays == 3) holder.Dispose(); return Task.CompletedTask; };
        r = await h.Go(fake, rootLk);
        h.DelayFn = null;
        Check(r.Ok && TreeIs(rootLk, B) && delays >= 3, "locked file: an open handle released a few retries later lets the replacement through (" + delays + " waits; " + r.Message + ")");
        var rootLk2 = NewInstall(work, "locked2", A);
        var held = new FileStream(P(rootLk2, "game/dota/pak01_dir.vpk"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var total = 0;
        h.DelayFn = (ms, c) => { total += ms; return Task.CompletedTask; };
        r = await h.Go(fake, rootLk2);
        h.DelayFn = null;
        Check(r.Outcome == ApplyOutcome.FileInUse && r.Resumable && total >= 30000 && r.Message.Contains("pak01_dir.vpk"), "locked file: still held after 30 s of waiting => that file aborts, resumable, names the file (waited " + total + " ms)");
        held.Dispose();
        Check(Is(rootLk2, A[2]) && Count(P(rootLk2, ".skynet-update/staging")) > 0, "locked file: the original is intact and the staging file is kept");
        r = await h.Go(fake, rootLk2);
        Check(r.Ok && TreeIs(rootLk2, B), "locked file: once released, UPDATE continues and finishes");

        var rootAv = NewInstall(work, "av", A);
        h.Ops = new TestOps { Free = Plenty, ReplaceFailures = 3, ReplaceCode = 32 };
        r = await h.Go(fake, rootAv);
        Check(r.Ok && TreeIs(rootAv, B) && h.Ops.ReplaceCalls > 3, "antivirus: sharing violations on the replacement are retried with backoff and then succeed");
        foreach (var code in new[] { 1175, 1176, 1177 })
        {
            var rootRp = NewInstall(work, "replace" + code, A);
            h.Ops = new TestOps { Free = Plenty, PartialReplace = code.ToString() };
            r = await h.Go(fake, rootRp);
            Check(r.Ok && TreeIs(rootRp, B), "File.Replace half-failure " + code + ": the destination is recovered from the backup and the update completes (" + r.Message + ")");
        }

        // ---------- rollback, byte for byte
        var rootRb = NewInstall(work, "rollback", A);
        h.Ops = new TestOps { Free = Plenty, CorruptAfterReplace = true };
        r = await h.Go(fake, rootRb);
        var firstChanged = B.Where(e => e.Path != "game/dota/steam.inf" && A.Any(x => x.Path == e.Path) && !A.Any(a => a.Path == e.Path && a.Data.SequenceEqual(e.Data))).Select(e => e.Path).OrderBy(x => x, StringComparer.Ordinal).First();
        var orig = A.FirstOrDefault(a => a.Path == firstChanged);
        var restored = orig == null ? !File.Exists(P(rootRb, firstChanged)) : Is(rootRb, orig);
        Check(r.Outcome == ApplyOutcome.Failed && !r.NeedsRepair && r.Message.Contains("put back") && restored, "rollback: a file that does not read back right is replaced by its previous bytes, identical to the original (" + firstChanged + ")");
        Check(Is(rootRb, A[0]) && InstallRecord.ReadHeader(rootRb)?.State == "updating", "rollback: steam.inf was not touched, the install still reads as old and resumable");
        h.Ops = new TestOps { Free = Plenty };
        r = await h.Go(fake, rootRb);
        Check(r.Ok && TreeIs(rootRb, B), "rollback: the next run repairs it");
        var rootRb2 = NewInstall(work, "rollback2", A);
        h.Ops = new TestOps { Free = Plenty, CorruptAfterReplace = true, FailBackupRestore = true };
        r = await h.Go(fake, rootRb2);
        Check(r.Outcome == ApplyOutcome.Failed && r.NeedsRepair && InstallRecord.ReadHeader(rootRb2)?.State == "needs-repair", "rollback: when restoring the previous copy fails too, the install is marked needs-repair");
        h.Ops = new TestOps { Free = Plenty };

        // ---------- interrupted transfers
        var rootCut = NewInstall(work, "cut", A);
        fake.CutAfter = 700 * 1024;
        r = await h.Go(fake, rootCut);
        Check(r.Ok && TreeIs(rootCut, B), "cut: a connection dropped mid-file is retried and the update completes");
        var rnd = new Random(5); var cutsOk = true;
        for (var k = 0; k < 12; k++)
        {
            var rootK = NewInstall(work, "cutk" + k, A);
            fake.CutAfter = 1 + rnd.Next(0, (int)Expect(A, B));
            var rk = await h.Go(fake, rootK);
            cutsOk &= rk.Ok && TreeIs(rootK, B);
            fake.CutAfter = 0;
        }
        Check(cutsOk, "cut: 12 random cut points each recover to the exact tree");
        // ---------- a replan is cheap (the hashes of one run are kept), visible and bounded
        var manB = ClientManifest.TryParse(ManifestOf(B, 7007, "mB"), out var parsedB, out _) ? parsedB! : null;
        Check(manB != null, "replan: the fixture manifest parses");
        var rootRef = NewInstall(work, "replan-ref", A);
        UpdatePlanner.FilesHashed = 0;
        r = await h.Go(fake, rootRef);
        var hashedBase = UpdatePlanner.FilesHashed;
        Check(r.Ok && TreeIs(rootRef, B) && hashedBase >= 5, "replan: one plain run hashes every same-size file once (" + hashedBase + " files)");

        var logs = new List<string>(); var seen = new List<ApplyProgress>();
        h.Log = l => { lock (logs) logs.Add(l); };
        h.OnProgress = p => { lock (seen) seen.Add(p); };
        var rootR1 = NewInstall(work, "replan1", A);
        h.Delays.Clear(); UpdatePlanner.FilesHashed = 0;
        fake.FileStatus = 410; fake.FileStatusTimes = 1; fake.RangeServed = "mB-newer";
        r = await h.Go(fake, rootR1);
        fake.FileStatusTimes = 0; fake.RangeServed = "";
        Check(r.Ok && TreeIs(rootR1, B) && h.Delays.SequenceEqual(new[] { 1000 }), "replan 410: one replan after 1 s, the update completes (" + r.Outcome + " " + r.Message + ")");
        Check(UpdatePlanner.FilesHashed == hashedBase, "replan 410: the second comparison reads no file again (" + UpdatePlanner.FilesHashed + " vs " + hashedBase + ")");
        Check(logs.Any(l => l.Contains("replan 1") && l.Contains("HTTP 410") && l.Contains("held manifest mB") && l.Contains("mB-newer")) && logs.All(l => !l.Contains("tok-1")), "replan 410: the log names the status, the held and the served manifest, and no token (" + string.Join(" | ", logs) + ")");
        lock (seen)
        {
            Check(seen.Any(p => p.Phase == ApplyPhase.Comparing && p.Notice.Contains("file list changed")), "replan 410: the comparing phase carries the reason");
            Check(seen.Where(p => p.Phase == ApplyPhase.Updating).All(p => p.Notice.Length == 0) && seen.Where(p => p.Phase == ApplyPhase.Comparing).All(p => p.CurrentFile.Length == 0 && p.FileIndex == 0), "replan 410: no notice while updating, and no file or index left over in the comparing phase");
        }
        h.Log = null; h.OnProgress = null;

        // a file touched between the two comparisons is hashed again, whatever the kind of change; a file the run replaced is never taken from the cache
        foreach (var kind in new[] { "content", "mtime", "size" })
        {
            var rootT = NewInstall(work, "replan-touch-" + kind, A);
            var once = 0; h.Delays.Clear(); UpdatePlanner.FilesHashed = 0;
            fake.OnFile = _ =>
            {
                if (once++ != 0) return;
                var f = P(rootT, "legacy/a.bin"); var old = File.GetLastWriteTimeUtc(f);
                if (kind == "content") { var d = File.ReadAllBytes(f); d[7] ^= 0x55; File.WriteAllBytes(f, d); File.SetLastWriteTimeUtc(f, old.AddSeconds(7)); }
                else if (kind == "mtime") File.SetLastWriteTimeUtc(f, old.AddSeconds(7));
                else File.AppendAllText(f, "x");
                fake.FileStatus = 410; fake.FileStatusTimes = 1;
            };
            r = await h.Go(fake, rootT);
            fake.OnFile = null; fake.FileStatusTimes = 0;
            var expectHashed = hashedBase + (kind == "size" ? 0 : 1);
            Check(r.Ok && TreeIs(rootT, B) && UpdatePlanner.FilesHashed == expectHashed, "replan: a file changed between the comparisons (" + kind + ") is hashed again and the tree ends equal to B (" + UpdatePlanner.FilesHashed + " vs " + expectHashed + ", " + r.Message + ")");
        }
        var rootR3 = NewInstall(work, "replan-later", A);
        var laterCalls = 0; h.Delays.Clear(); UpdatePlanner.FilesHashed = 0;
        fake.OnFile = _ => { if (++laterCalls == 4) { fake.FileStatus = 410; fake.FileStatusTimes = 1; } };
        r = await h.Go(fake, rootR3);
        fake.OnFile = null; fake.FileStatusTimes = 0;
        Check(r.Ok && TreeIs(rootR3, B) && UpdatePlanner.FilesHashed == hashedBase + 3 && h.Delays.SequenceEqual(new[] { 1000 }), "replan after files were replaced: the three replaced files are hashed again, the rest comes from the cache (" + UpdatePlanner.FilesHashed + " vs " + (hashedBase + 3) + ")");
        var verify = UpdatePlanner.PlanByHash(manB!, rootR3, (a, b) => { }, default)!;
        Check(verify.ChangedList.Count == 0 && verify.Matched.Count == B.Count, "replan after files were replaced: every file of the final tree hashes equal to the manifest");

        // an index the server marks as older than its game: UPDATE changes nothing and says why
        var rootS = NewInstall(work, "index-stale", A);
        h.Delays.Clear(); fake.IndexStale = true; fake.InfoState = "refreshing";
        r = await h.Go(fake, rootS);
        fake.IndexStale = false; fake.InfoState = "ready";
        Check(r.Outcome == ApplyOutcome.ServerBusy && r.Message.Contains("preparing the update for the new build") && TreeIs(rootS, A) && h.Delays.Count == 0, "indexStale: UPDATE stops before reading the manifest, says the server is preparing the update, and changes nothing");

        // 409 (the file differs from the server's index): replans, three times at most, and the hashes survive each one
        var rootR4 = NewInstall(work, "replan-409", A);
        h.Delays.Clear(); UpdatePlanner.FilesHashed = 0; logs.Clear(); h.Log = l => { lock (logs) logs.Add(l); };
        fake.FileStatus = 409; fake.FileStatusTimes = 100;
        r = await h.Go(fake, rootR4);
        fake.FileStatusTimes = 0; h.Log = null;
        Check(r.Outcome == ApplyOutcome.ServerBusy && r.Resumable && TreeIs(rootR4, A) && h.Delays.SequenceEqual(new[] { 1000, 3000, 9000 }) && UpdatePlanner.FilesHashed == hashedBase, "server 409 x100: three replans at 1, 3 and 9 s, then the server is busy; originals intact; the files were hashed once (" + string.Join(",", h.Delays) + ", " + UpdatePlanner.FilesHashed + ")");
        Check(logs.Count(l => l.Contains("HTTP 409")) == 3, "server 409: every replan is logged with its status");
        fake.FileStatus = 409; fake.FileStatusTimes = 1; h.Delays.Clear();
        r = await h.Go(fake, rootR4);
        fake.FileStatusTimes = 0;
        Check(r.Ok && TreeIs(rootR4, B) && h.Delays.SequenceEqual(new[] { 1000 }), "server 409 once, then ready with the same manifest: the replan goes on, it does not wait for an id change");

        // 503 and 429 are waited out on the range; no replan, no new comparison
        var rootOut = NewInstall(work, "outage", A);
        h.Delays.Clear(); UpdatePlanner.FilesHashed = 0;
        fake.FileStatus = 503; fake.FileStatusTimes = 100;
        r = await h.Go(fake, rootOut);
        fake.FileStatusTimes = 0;
        Check(r.Outcome == ApplyOutcome.ServerBusy && r.Resumable && TreeIs(rootOut, A) && h.Delays.SequenceEqual(new[] { 1000, 3000, 9000 }) && UpdatePlanner.FilesHashed == hashedBase, "server 503 x100: retried 3 times at 1, 3 and 9 s without a new comparison, then the server is busy; originals intact (" + string.Join(",", h.Delays) + ")");
        h.Delays.Clear();
        fake.FileStatus = 429; fake.FileStatusTimes = 100;
        r = await h.Go(fake, rootOut);
        fake.FileStatusTimes = 0;
        Check(r.Outcome == ApplyOutcome.ServerBusy && r.Resumable && r.Message.Contains("slow down") && TreeIs(rootOut, A) && h.Delays.SequenceEqual(new[] { 5000, 5000, 9000 }) && UpdatePlanner.FilesHashed == hashedBase * 2, "server 429 x100: waits at least 5 s each time, no replan, ends as 'slow down', resumable; originals intact (" + string.Join(",", h.Delays) + ")");
        h.Delays.Clear();
        fake.FileStatus = 429; fake.FileStatusTimes = 1;
        r = await h.Go(fake, rootOut);
        Check(r.Ok && TreeIs(rootOut, B) && h.Delays.SequenceEqual(new[] { 5000 }), "server 429 once: one wait of 5 s and the update finishes without a replan (" + string.Join(",", h.Delays) + ")");
        fake.FileStatusTimes = 0;
        var rootOut503 = NewInstall(work, "outage503", A);
        h.Delays.Clear();
        fake.FileStatus = 503; fake.FileStatusTimes = 1;
        r = await h.Go(fake, rootOut503);
        fake.FileStatusTimes = 0;
        Check(r.Ok && TreeIs(rootOut503, B) && h.Delays.SequenceEqual(new[] { 1000 }), "server 503 once: waited out at the normal 1 s step");

        // after a replan the server may still be re-reading its files: wait for it, then use the new manifest
        var rootIx = NewInstall(work, "replan-index", A);
        h.Delays.Clear(); UpdatePlanner.FilesHashed = 0; seen.Clear(); h.OnProgress = p => { lock (seen) seen.Add(p); };
        var polls = 0;
        fake.OnFile = _ => { fake.OnFile = null; fake.FileStatus = 410; fake.FileStatusTimes = 1; fake.InfoState = "indexing"; };
        fake.OnInfo = () => { if (fake.InfoState == "indexing" && ++polls >= 3) { Serve(fake, B, 7007, "mB2", 200); fake.InfoState = "ready"; } };
        r = await h.Go(fake, rootIx);
        fake.OnInfo = null; fake.FileStatusTimes = 0; fake.InfoState = "ready";
        Check(r.Ok && TreeIs(rootIx, B) && InstallRecord.ReadHeader(rootIx)?.ManifestId == "mB2" && h.Delays.SequenceEqual(new[] { 1000, 5000, 5000 }) && UpdatePlanner.FilesHashed == hashedBase, "indexing after a 410: the run polls (5 s) until the server is ready, then applies the new manifest without hashing again (" + string.Join(",", h.Delays) + ")");
        lock (seen) Check(seen.Any(p => p.Phase == ApplyPhase.Comparing && p.Notice.Contains("re-reading")), "indexing: the wait is shown as a notice");
        h.OnProgress = null;
        Serve(fake, B, 7007, "mB", 200);

        var rootIx2 = NewInstall(work, "replan-index2", A);
        h.Delays.Clear();
        var capWas = ApplyRun.IndexWaitMs; ApplyRun.IndexWaitMs = 30000;
        fake.OnFile = _ => { fake.OnFile = null; fake.FileStatus = 410; fake.FileStatusTimes = 1; fake.InfoState = "indexing"; };
        r = await h.Go(fake, rootIx2);
        fake.FileStatusTimes = 0; fake.InfoState = "ready"; ApplyRun.IndexWaitMs = capWas;
        Check(r.Outcome == ApplyOutcome.ServerBusy && r.Resumable && r.Message.Contains("re-reading") && TreeIs(rootIx2, A) && h.Delays.Count == 1 + 6 && h.Delays.Skip(1).All(d => d == 5000), "indexing that never ends: the wait is capped by time, then a resumable 'server busy'; nothing replaced (" + h.Delays.Count + " waits)");

        var rootIx3 = NewInstall(work, "replan-index3", A);
        h.Delays.Clear();
        using (var cts = new CancellationTokenSource())
        {
            fake.OnFile = _ => { fake.OnFile = null; fake.FileStatus = 410; fake.FileStatusTimes = 1; fake.InfoState = "indexing"; };
            h.DelayFn = (ms, c) => { if (ms == 5000) cts.Cancel(); c.ThrowIfCancellationRequested(); return Task.CompletedTask; };
            r = await h.Go(fake, rootIx3, cts.Token);
            h.DelayFn = null;
        }
        fake.FileStatusTimes = 0; fake.InfoState = "ready";
        Check(r.Outcome == ApplyOutcome.Cancelled && r.Resumable && TreeIs(rootIx3, A), "indexing: cancelling during the wait pauses the update, nothing replaced");

        // the server moved to a new manifest while the files were compared: a replan before the download, not a cut in the middle of it
        var rootPre = NewInstall(work, "replan-pre", A);
        h.Delays.Clear(); UpdatePlanner.FilesHashed = 0; var infoHits = 0;
        fake.OnInfo = () => { if (++infoHits == 2) Serve(fake, B, 7007, "mB2", 200); };
        r = await h.Go(fake, rootPre);
        fake.OnInfo = null;
        Check(r.Ok && TreeIs(rootPre, B) && InstallRecord.ReadHeader(rootPre)?.ManifestId == "mB2" && h.Delays.SequenceEqual(new[] { 1000 }) && UpdatePlanner.FilesHashed == hashedBase, "a manifest change during the comparison is a replan before any download, and the hashes are kept (" + string.Join(",", h.Delays) + ")");
        Serve(fake, B, 7007, "mB", 200);

        // PlanByHash with the cache gives the same plan as without; a file written while it was read is not cached
        var rootU = NewInstall(work, "plan-cache", A);
        var plain = UpdatePlanner.PlanByHash(manB!, rootU, (a, b) => { }, default)!;
        var cache = new HashCache();
        UpdatePlanner.FilesHashed = 0;
        long coldDone = 0;
        var cold = UpdatePlanner.PlanByHash(manB!, rootU, (a, b) => coldDone = a, default, cache)!;
        var coldHashed = UpdatePlanner.FilesHashed;
        long lastDone = 0;
        var warm = UpdatePlanner.PlanByHash(manB!, rootU, (a, b) => lastDone = a, default, cache)!;
        bool SamePlan(UpdatePlan x, UpdatePlan y) => x.DownloadBytes == y.DownloadBytes && x.Missing == y.Missing && x.Different == y.Different && x.Compared == y.Compared
            && x.ChangedList.Select(c => c.File.Path + "/" + c.LocalSize).SequenceEqual(y.ChangedList.Select(c => c.File.Path + "/" + c.LocalSize))
            && x.Matched.Count == y.Matched.Count && x.Matched.All(kv => y.Matched.TryGetValue(kv.Key, out var v) && v == kv.Value);
        Check(SamePlan(plain, cold) && SamePlan(plain, warm) && UpdatePlanner.FilesHashed == coldHashed && lastDone == coldDone, "plan: with and without the cache the plan is equal, and a warm pass reads nothing but still reports full progress");
        var cache2 = new HashCache();
        UpdatePlanner.FilesHashed = 0; var touches = 0;
        UpdatePlanner.PlanByHash(manB!, rootU, (a, b) => File.SetLastWriteTimeUtc(P(rootU, "game/dota/maps/dota.vpk"), DateTime.UtcNow.AddDays(-3 - touches++)), default, cache2);
        var hashedOnce = UpdatePlanner.FilesHashed;
        UpdatePlanner.PlanByHash(manB!, rootU, (a, b) => { }, default, cache2);
        Check(UpdatePlanner.FilesHashed - hashedOnce >= 1, "plan: a file whose time changed while it was being read is not kept in the cache");

        var rootOut2 = NewInstall(work, "outage2", A);
        var cutTimes = 0;
        fake.OnFile = _ => { if (cutTimes++ >= 1) fake.CutAfter = 300 * 1024; };
        r = await h.Go(fake, rootOut2);
        fake.OnFile = null; fake.CutAfter = 0;
        Check(r.Outcome == ApplyOutcome.NoNetwork && r.Resumable && Is(rootOut2, A[0]), "cut: a link that keeps failing ends as 'lost connection' after 3 retries (1, 3 and 9 s), resumable (" + r.Outcome + " " + r.Message + ")");
        Check(Count(P(rootOut2, ".skynet-update/staging")) > 0, "cut: the staging files are kept");
        r = await h.Go(fake, rootOut2);
        Check(r.Ok && TreeIs(rootOut2, B) && r.BytesDownloaded < Expect(A, B), "cut: resuming downloads less than the full difference (" + r.BytesDownloaded + " of " + Expect(A, B) + ")");

        var rootBad = NewInstall(work, "flip", A);
        fake.FlipTimes = 1;
        r = await h.Go(fake, rootBad);
        Check(r.Ok && TreeIs(rootBad, B), "bad chunk: one flipped byte is caught by the hash, the range is fetched again");
        var rootBad2 = NewInstall(work, "flip2", A);
        fake.FlipTimes = 1000;
        r = await h.Go(fake, rootBad2);
        fake.FlipTimes = 0;
        Check(r.Outcome == ApplyOutcome.Failed && r.Resumable && !r.NeedsRepair && r.Message.Contains("did not verify") && Is(rootBad2, A[0]) && TreeIs(rootBad2, A), "bad chunk: data that never verifies fails without replacing anything");
        // a staging chunk damaged on disk is found again by the hash on resume
        var staging = P(rootBad2, ".skynet-update/staging");
        var parts = Directory.Exists(staging) ? Directory.GetFiles(staging, "*.part") : new string[0];
        foreach (var pth in parts) { using var fs = new FileStream(pth, FileMode.Open, FileAccess.ReadWrite); if (fs.Length > 10) { fs.Seek(5, SeekOrigin.Begin); fs.WriteByte(0xEE); } }
        r = await h.Go(fake, rootBad2);
        Check(r.Ok && TreeIs(rootBad2, B), "resume: staging chunks the journal claims are re-hashed, so a damaged one is fetched again");
        var rootTorn = NewInstall(work, "torn", A);
        cutTimes = 0;
        fake.OnFile = _ => { if (cutTimes++ < 100) fake.CutAfter = 300 * 1024; };
        await h.Go(fake, rootTorn);
        fake.OnFile = null; fake.CutAfter = 0;
        File.WriteAllText(P(rootTorn, ".skynet-update/journal.json"), "{ not json");
        r = await h.Go(fake, rootTorn);
        Check(r.Ok && TreeIs(rootTorn, B), "resume: an unreadable journal only costs a re-check, the update still completes");

        // ---------- A->B partial, then the server moves to C
        var rootP = NewInstall(work, "partial", A);
        Serve(fake, B, 7007, "mB", 200);
        using (var cts = new CancellationTokenSource())
        {
            long first0 = -1;
            h.OnProgress = p => { if (p.CurrentFile.EndsWith("pak01_dir.vpk")) { if (first0 < 0) first0 = p.BytesDownloaded; else if (p.BytesDownloaded - first0 > 1024 * 1024 + 10) cts.Cancel(); } };
            r = await h.Go(fake, rootP, cts.Token);
            h.OnProgress = null;
        }
        Check(r.Outcome == ApplyOutcome.Cancelled && r.Resumable && Is(rootP, A[0]) && Is(rootP, A[2]), "cancel: stopping mid-file leaves the originals in place and reports it as paused (" + r.Outcome + " " + r.Message + ")");
        Serve(fake, C, 7010, "mC", 300);
        r = await h.Go(fake, rootP);
        var direct = Expect(A, C);
        Check(r.Ok && TreeIs(rootP, C) && r.BytesDownloaded <= direct - 1024 * 1024, "A->B partial then C: only staging chunks that still match C are reused (" + r.BytesDownloaded + " downloaded, " + direct + " for a direct A->C)");

        // ---------- cancellation against silent servers
        var rootM = NewInstall(work, "mute", A);
        Serve(fake, B, 7007, "mB", 200);
        fake.FileMode = "mute";
        using (var cts = new CancellationTokenSource())
        {
            var t = h.Go(fake, rootM, cts.Token);
            cts.CancelAfter(800);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            r = await Bounded(t, 8000);
            Check(r.Outcome == ApplyOutcome.Cancelled && sw.ElapsedMilliseconds < 3800, "cancel: a server that sent headers and went silent is abandoned " + (sw.ElapsedMilliseconds - 800) + " ms after the click");
        }
        fake.Unmute.Set(); Thread.Sleep(300); fake.Unmute.Reset();
        var partsM = P(rootM, ".skynet-update/staging");
        var unlocked = true;
        if (Directory.Exists(partsM)) foreach (var pth in Directory.GetFiles(partsM, "*.part")) { try { using (new FileStream(pth, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } } catch { unlocked = false; } }
        Check(unlocked, "cancel: no staging file is left locked");
        fake.FileMode = "noresponse";
        using (var cts = new CancellationTokenSource())
        {
            var t = h.Go(fake, rootM, cts.Token);
            cts.CancelAfter(800);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            r = await Bounded(t, 8000);
            Check(r.Outcome == ApplyOutcome.Cancelled && sw.ElapsedMilliseconds < 3800, "cancel: a server that accepts and never answers is abandoned too (" + (sw.ElapsedMilliseconds - 800) + " ms)");
        }
        fake.Unmute.Set(); Thread.Sleep(300); fake.Unmute.Reset();
        fake.FileMode = "normal"; fake.DripMs = 100;
        using (var cts = new CancellationTokenSource())
        {
            var t = h.Go(fake, rootM, cts.Token);
            cts.CancelAfter(1500);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            r = await Bounded(t, 8000);
            Check(r.Outcome == ApplyOutcome.Cancelled && sw.ElapsedMilliseconds < 3500, "cancel: a trickling server is abandoned at once (" + sw.ElapsedMilliseconds + " ms in total)");
        }
        fake.DripMs = 0; Thread.Sleep(1500);
        fake.FileMode = "mute";
        using (var quick = new UpdateClient(fake.BaseUrl) { StallTimeout = 1, RangeHeaderTimeout = 1 })
        {
            h.Client = quick;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            r = await Bounded(h.Go(fake, rootM), 25000);
            Check((r.Outcome == ApplyOutcome.NoNetwork || r.Outcome == ApplyOutcome.Failed) && r.Resumable && sw.ElapsedMilliseconds < 20000, "watchdog: a body that stays silent ends the update by itself (" + r.Outcome + " after " + sw.ElapsedMilliseconds + " ms)");
            fake.Unmute.Set(); Thread.Sleep(300); fake.Unmute.Reset();
            h.Client = null;
        }
        fake.FileMode = "normal"; fake.Unmute.Set(); Thread.Sleep(200); fake.Unmute.Reset();
        Check(InstallRecord.UnfinishedMessage(Exe(rootM)) != null, "play: a half-applied update blocks starting the game with a clear message");
        r = await h.Go(fake, rootM);
        Check(InstallRecord.UnfinishedMessage(Exe(rootM)) == null, "play: once the update is finished the game starts normally");
        Check(r.Ok && TreeIs(rootM, B), "cancel: after all the aborts, the next run finishes the update (" + r.Message + ")");

        // ---------- the sign-in
        var rootTok = NewInstall(work, "tok", A);
        var tokSnap = Snapshot(rootTok); hitsBefore = fake.FileHits;
        h.Token = ct => Task.FromResult<string?>(null);
        r = await h.Go(fake, rootTok);
        Check(r.Outcome == ApplyOutcome.NotSignedIn && Snapshot(rootTok) == tokSnap && fake.FileHits == hitsBefore, "session: no token => sign in, nothing sent or written");
        h.Token = Tok;
        Check(fake.Methods.All(m => m == "GET"), "client: every request of the whole run was a GET");

        await AdversarialChecks(work, fake, A, B);

        // ---------- a real process killed mid-update
        await KillChild(work, fake, A, B);
    }

    private static void Junction(string link, string target)
    {
        var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"") { UseShellExecute = false, CreateNoWindow = true })!;
        mk.WaitForExit(15000);
    }

    // Failures a user can hit for real: every one must leave UPDATE working and the game with a way out.
    private static async Task AdversarialChecks(string work, Fake fake, List<Entry> A, List<Entry> B)
    {
        var h = new Harness();
        ApplyResult r;
        Serve(fake, B, 7007, "mB", 200);

        // adv1: cut after steam.inf was replaced, before the record is finished
        var root1 = NewInstall(work, "adv1", A);
        h.BeforeFinish = () => throw new IOException("the disk went away");
        r = await h.Go(fake, root1);
        h.BeforeFinish = null;
        Check(r.Outcome == ApplyOutcome.Failed && r.Resumable && Is(root1, B[0]) && InstallRecord.ReadHeader(root1)?.State == "updating", "adv1: a fault after steam.inf was replaced leaves the record 'updating' and says so (" + r.Message + ")");
        var stuck = new UpdateStatus { State = UpdateState.UpToDate, Unfinished = true, LocalVersion = 7007, ServerVersion = 7007 };
        Check(UpdateGate.CanUpdate(stuck, out _) && stuck.Headline.Contains("not finished"), "adv1: UPDATE is enabled in that state and the text says what it does");
        Check(InstallRecord.UnfinishedMessage(Exe(root1))!.Contains("launch anyway"), "adv1: the game is offered a 'launch anyway' way out with the reason");
        r = await h.Go(fake, root1);
        Check(r.Ok && r.Message.Contains("completed") && TreeIs(root1, B) && InstallRecord.ReadHeader(root1)?.State == "clean" && InstallRecord.ReadFiles(root1) != null && InstallRecord.UnfinishedMessage(Exe(root1)) == null, "adv1: UPDATE verifies by hash and finishes the record instead of saying 'already current' (" + r.Message + ")");
        Check((await h.Go(fake, root1)).Outcome == ApplyOutcome.AlreadyCurrent, "adv1: afterwards it is a normal up-to-date install");
        var root1b = NewInstall(work, "adv1b", B);
        Directory.CreateDirectory(InstallRecord.Folder(root1b));
        InstallRecord.WriteHeader(root1b, 570, new InstallHeader { ManifestId = "old", ClientVersion = 7004, State = "needs-repair" });
        File.WriteAllBytes(P(root1b, "game/dota/pak01_dir.vpk"), Noise(5000, 99));
        r = await h.Go(fake, root1b);
        Check(r.Ok && TreeIs(root1b, B) && InstallRecord.ReadHeader(root1b)?.State == "clean", "adv1: 'needs-repair' with steam.inf already new: a damaged file is found by hash, fixed, and the install is clean again");
        Serve(fake, A, 7004, "mA", 100);
        var root1c = NewInstall(work, "adv1c", B);
        Directory.CreateDirectory(InstallRecord.Folder(root1c));
        InstallRecord.WriteHeader(root1c, 570, new InstallHeader { ManifestId = "x", ClientVersion = 7004, State = "updating" });
        r = await h.Go(fake, root1c);
        Check(r.Outcome == ApplyOutcome.LocalNewer && r.Message.Contains("launch the game anyway") && InstallRecord.UnfinishedMessage(Exe(root1c)) != null && Is(root1c, B[0]), "adv1: a server that went back to an older build never downgrades; the message points to launching anyway");
        Serve(fake, B, 7007, "mB", 200);
        r = await h.Go(fake, root1c);
        Check(r.Ok && InstallRecord.ReadHeader(root1c)?.State == "clean", "adv1: when the server serves the right build again, UPDATE finishes the repair");

        // adv5: no usable record while the files are the server's version
        var damaged = new[] { "absent", "garbage" };
        foreach (var kind in damaged)
        {
            var root5 = NewInstall(work, "adv5" + kind, B);
            File.WriteAllBytes(P(root5, "game/dota/pak01_dir.vpk"), A[2].Data);
            if (kind == "garbage") { Directory.CreateDirectory(InstallRecord.Folder(root5)); File.WriteAllText(Path.Combine(InstallRecord.Folder(root5), "install.json"), "{{ not json"); }
            var st = await Run(fake, Exe(root5), full: true);
            Check(st.State == UpdateState.UpdateAvailable && st.Verified && st.LocalVersion == st.ServerVersion && UpdateGate.CanUpdate(st, out _) && st.Headline.Contains("repairs"), "adv5 (" + kind + " record): a full check that finds changed files enables UPDATE even at the same version");
            r = await h.Go(fake, root5);
            Check(r.Ok && TreeIs(root5, B) && InstallRecord.ReadHeader(root5)?.State == "clean", "adv5 (" + kind + " record): UPDATE hashes the install, repairs the file and writes a clean record (" + r.Message + ")");
        }
        var root5c = NewInstall(work, "adv5clean", B);
        var snap5 = Snapshot(root5c);
        r = await h.Go(fake, root5c);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && SnapshotGame(root5c) == SnapshotGame2(snap5) && InstallRecord.ReadHeader(root5c) == null && InstallRecord.ReadRecord(root5c)?.Count == B.Count && !Directory.Exists(P(root5c, ".skynet-update/staging")),
            "adv5: with no record and nothing different, UPDATE says current and writes only files.json (no install header, no game file)");

        // adv2: read-only files
        var root2 = NewInstall(work, "adv2", A);
        var pak = P(root2, "game/dota/pak01_dir.vpk");
        File.SetAttributes(pak, FileAttributes.ReadOnly);
        r = await h.Go(fake, root2);
        Check(r.Ok && TreeIs(root2, B) && (File.GetAttributes(pak) & FileAttributes.ReadOnly) != 0, "adv2: a read-only file is replaced and keeps its read-only mark (" + r.Message + ")");
        File.SetAttributes(pak, FileAttributes.Normal);
        var root2b = NewInstall(work, "adv2b", A);
        var pakB = P(root2b, "game/dota/pak01_dir.vpk");
        File.SetAttributes(pakB, FileAttributes.ReadOnly);
        h.Ops = new TestOps { Free = Plenty, CorruptAfterReplace = true };
        r = await h.Go(fake, root2b);
        Check(r.Outcome == ApplyOutcome.Failed && Is(root2b, A[2]) && (File.GetAttributes(pakB) & FileAttributes.ReadOnly) != 0, "adv2: a read-only file that fails to read back is restored byte for byte, still read-only");
        File.SetAttributes(pakB, FileAttributes.Normal);
        h.Ops = new TestOps { Free = Plenty };
        Check((await h.Go(fake, root2b)).Ok && TreeIs(root2b, B), "adv2: UPDATE works afterwards");
        var root2c = NewInstall(work, "adv2c", A);
        var waited = 0;
        h.DelayFn = (ms, c) => { waited += ms; return Task.CompletedTask; };
        h.Ops = new TestOps { Free = Plenty, ProbeDenied = 1000 };
        r = await h.Go(fake, root2c);
        h.DelayFn = null;
        Check(r.Outcome == ApplyOutcome.AccessDenied && r.Message.Contains("denied") && !r.Message.Contains("in use") && waited >= 30000 && Is(root2c, A[2]), "adv2: access denied is reported as access denied (not 'in use') and the original is intact");
        h.Ops = new TestOps { Free = Plenty };
        Check((await h.Go(fake, root2c)).Ok && TreeIs(root2c, B), "adv2: UPDATE works once the permissions are fixed");

        // adv3: a folder becomes a junction while the update runs
        var outside = Path.Combine(work, "outside3"); Directory.CreateDirectory(outside); File.WriteAllText(Path.Combine(outside, "marker.txt"), "outside");
        var root3 = NewInstall(work, "adv3", A);
        var subDir = P(root3, "sub dir");
        var done3 = false;
        fake.OnFile = rel =>
        {
            if (done3 || !rel.EndsWith("new.bin")) return;
            done3 = true;
            Directory.Delete(subDir, true);
            Junction(subDir, outside);
        };
        var before3 = Snapshot(outside);
        r = await h.Go(fake, root3);
        fake.OnFile = null;
        Check(r.Outcome == ApplyOutcome.UnsafePath && r.Resumable && Snapshot(outside) == before3 && Is(root3, A[0]) && InstallRecord.ReadHeader(root3)?.State == "updating", "adv3: a junction created mid-update is caught before the next write; the target is untouched (" + r.Outcome + " " + r.Message + ")");
        try { Directory.Delete(subDir); } catch { }
        Write(root3, A.Where(e => e.Path.StartsWith("sub dir")).ToList());
        r = await h.Go(fake, root3);
        Check(r.Ok && TreeIs(root3, B), "adv3: with the link removed UPDATE finishes");

        // adv4: a path longer than Windows allows
        var longRel = string.Join("/", Enumerable.Range(0, 6).Select(i => "very_long_folder_name_number_" + i + "_xxxxxxxxxxxxxxxxxxxx")) + "/file.bin";
        var withLong = B.Concat(new[] { new Entry(longRel, Noise(20, 5)) }).ToList();
        Serve(fake, withLong, 7007, "mBL", 200);
        var root4 = NewInstall(work, "adv4", A);
        var snap4 = Snapshot(root4);
        r = await h.Go(fake, root4);
        Check(r.Outcome == ApplyOutcome.PathTooLong && r.Message.Contains("too long") && Snapshot(root4) == snap4 && NoUpdateFolder(root4), "adv4: a destination path over 259 characters is refused in planning; nothing written, state never 'updating'");
        Serve(fake, B, 7007, "mB", 200);
        Check((await h.Go(fake, root4)).Ok && TreeIs(root4, B), "adv4: UPDATE works once the server's list is fine");
    }

    private static async Task KillChild(string work, Fake fake, List<Entry> A, List<Entry> B)
    {
        var root = NewInstall(work, "kill", A);
        Serve(fake, B, 7007, "mB", 200);
        var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName;
        var psi = new System.Diagnostics.ProcessStartInfo(exe, "--verify-launcher-updates --apply-child \"" + Exe(root) + "\" " + fake.BaseUrl + " 1500000") { UseShellExecute = false, CreateNoWindow = true };
        using var child = System.Diagnostics.Process.Start(psi)!;
        try
        {
            if (!child.WaitForExit(60000)) { Check(false, "process kill: the child never ended"); return; }
        }
        finally { try { if (!child.HasExited) child.Kill(); } catch { } }
        Check(child.ExitCode != 0 && Is(root, A[0]) && Directory.Exists(P(root, ".skynet-update/staging")), "process kill: the process was killed mid-update; originals intact, staging kept (exit " + child.ExitCode + ")");
        var h = new Harness();
        var r = await h.Go(fake, root);
        Check(r.Ok && TreeIs(root, B) && r.BytesDownloaded < Expect(A, B), "process kill: the next run resumes from the staging files and finishes (" + r.BytesDownloaded + " of " + Expect(A, B) + ")");
    }

    private static int ApplyChild(string[] args)
    {
        var i = Array.IndexOf(args, "--apply-child");
        var exe = args[i + 1]; var url = args[i + 2]; var killAt = long.Parse(args[i + 3]);
        var req = new ApplyRequest
        {
            ExePath = exe, AppId = 570, BaseUrl = url, Token = Tok, MinMargin = 1024 * 1024,
            Processes = () => new List<ProcessEntry>(),
            Delay = (ms, c) => Task.CompletedTask,
            Progress = p => { if (p.BytesDownloaded >= killAt) System.Diagnostics.Process.GetCurrentProcess().Kill(); }
        };
        var r = Task.Run(() => UpdateApplier.ApplyAsync(req, default)).GetAwaiter().GetResult();
        return r.Ok ? 0 : 2;
    }
}
