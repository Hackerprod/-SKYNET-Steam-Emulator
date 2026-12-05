using System.Globalization;
using System.Text;
using System.Text.Json;
using SKYNET.Client.Models;

namespace SKYNET.Client.Services.Updates;

/// <summary>Self-check of the Steam part of an update: the state file patch, the options, Steam open or closed, cuts, hostile server values, backups on another drive.</summary>
internal static partial class UpdateSelfCheck
{
    // a copy of the shape of a library file caught in the middle of one of Steam's own updates (no real file is read or written)
    private static string LaptopAcf(string eol = "\n", string lastUpdatedKey = "LastUpdated", string build = "27105673")
    {
        var d = new (string Id, string Manifest, long Size)[]
        {
            ("373301", "7205291707911994239", 5552220420), ("381451", "5232075504352746697", 2106956849), ("381452", "8558544619942989121", 2112748702),
            ("381453", "4237566417662607732", 2115437783), ("381454", "7546296608339805685", 2182603599), ("381455", "1360618188111216451", 66385494596),
            ("373302", "8394202397459802149", 135713376), ("373303", "717360641008507071", 689397544), ("373305", "4435851250675935801", 0), ("401531", "1111111111111111111", 23)
        };
        var sum = d.Sum(x => x.Size);
        var sb = new StringBuilder();
        void L(string s) { sb.Append(s).Append(eol); }
        L("\"AppState\""); L("{");
        L("\t\"appid\"\t\t\"570\""); L("\t\"Universe\"\t\t\"1\""); L("\t\"LauncherPath\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\\\\steam.exe\""); L("\t\"name\"\t\t\"Dota 2\"");
        L("\t\"StateFlags\"\t\t\"1062\""); L("\t\"installdir\"\t\t\"dota 2 beta\""); L("\t\"" + lastUpdatedKey + "\"\t\t\"1796300000\""); L("\t\"LastPlayed\"\t\t\"1796398026\"");
        L("\t\"SizeOnDisk\"\t\t\"" + sum + "\""); L("\t\"StagingSize\"\t\t\"2375365393\""); L("\t\"buildid\"\t\t\"" + build + "\""); L("\t\"LastOwner\"\t\t\"76561198000000000\"");
        L("\t\"DownloadType\"\t\t\"3\""); L("\t\"UpdateResult\"\t\t\"4\""); L("\t\"BytesToDownload\"\t\t\"664207504\""); L("\t\"BytesDownloaded\"\t\t\"9697216\"");
        L("\t\"BytesToStage\"\t\t\"2421560206\""); L("\t\"BytesStaged\"\t\t\"459218598\""); L("\t\"TargetBuildID\"\t\t\"27133699\""); L("\t\"AutoUpdateBehavior\"\t\t\"0\"");
        L("\t\"AllowOtherDownloadsWhileRunning\"\t\t\"0\""); L("\t\"ScheduledAutoUpdate\"\t\t\"0\"");
        L("\t\"InstalledDepots\""); L("\t{");
        foreach (var x in d) { L("\t\t\"" + x.Id + "\""); L("\t\t{"); L("\t\t\t\"manifest\"\t\t\"" + x.Manifest + "\""); L("\t\t\t\"size\"\t\t\"" + x.Size + "\""); L("\t\t}"); }
        L("\t}");
        L("\t\"StagedDepots\""); L("\t{"); L("\t\t\"373301\""); L("\t\t{"); L("\t\t\t\"manifest\"\t\t\"2413546771360826515\""); L("\t\t\t\"size\"\t\t\"5583452303\""); L("\t\t}"); L("\t}");
        L("\t\"SharedDepots\""); L("\t{"); L("\t\t\"228983\"\t\t\"228980\""); L("\t}");
        L("\t\"UserConfig\""); L("\t{"); L("\t\t\"language\"\t\t\"english\""); L("\t\t\"optionaldlc\"\t\t\"401530\""); L("\t}");
        L("\t\"MountedConfig\""); L("\t{"); L("\t\t\"language\"\t\t\"english\""); L("\t}");
        L("}");
        return sb.ToString();
    }

    // what the server publishes for the served build (the values of a real library file at the newer build; 401531 is not the server's)
    private static readonly (string Id, string Manifest, long Size)[] ServedDepots =
    {
        ("373301", "2413546771360826515", 5583452303), ("381451", "5232075504352746697", 2106956849), ("381452", "8558544619942989121", 2112748702),
        ("381453", "4237566417662607732", 2115437783), ("381454", "7546296608339805685", 2182603599), ("381455", "4953154169869189936", 66385386187),
        ("373302", "8394202397459802149", 135713376), ("373303", "9052021287888054787", 689438504), ("373305", "4435851250675935801", 0)
    };

    private static Dictionary<string, object> SteamJson(ulong build, string target = "0", int flags = 4, IEnumerable<(string, string, long)>? extra = null)
    {
        var depots = ServedDepots.Concat(extra ?? new (string, string, long)[0]).Select(x => (object)new Dictionary<string, object> { ["id"] = x.Item1, ["manifest"] = x.Item2, ["size"] = x.Item3 }).ToList();
        return new Dictionary<string, object> { ["buildId"] = build.ToString(CultureInfo.InvariantCulture), ["targetBuildId"] = target, ["stateFlags"] = flags, ["sizeOnDisk"] = ServedDepots.Sum(x => x.Size), ["depots"] = depots };
    }

    private static SteamInfo? ParseSteam(Dictionary<string, object> d, ulong served)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(d));
        return SteamInfo.Parse(doc.RootElement, served);
    }

    private static SteamInfo Served(ulong build = 27133699) => ParseSteam(SteamJson(build), build)!;

    private static readonly Encoding L1 = Encoding.GetEncoding(28591);

    private static string SteamInstall(string work, string name, List<Entry> entries, string acf, out string acfPath)
    {
        var lib = Path.Combine(work, name);
        var root = Path.Combine(lib, "steamapps", "common", "dota 2 beta");
        Write(root, entries);
        acfPath = Path.Combine(lib, "steamapps", "appmanifest_570.acf");
        File.WriteAllBytes(acfPath, L1.GetBytes(acf));
        return root;
    }

    private static byte[] Bytes(string path) => File.ReadAllBytes(path);

    private static long FixedStamp => new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static async Task SteamChecks(string work)
    {
        var A = VerA(); var B = VerB();
        using var fake = new Fake();
        var h = new Harness();
        ApplyResult r;

        // ---------- the state file patch (pure text)
        var before = LaptopAcf();
        var p = SteamAcfPatcher.Compute(before, Served(), 1796400000);
        var beforeLines = before.Split('\n'); var afterLines = p.Text.Split('\n');
        Check(p.Status == AcfPatchStatus.Patch && p.Text.Contains("\"buildid\"\t\t\"27133699\"") && p.Text.Contains("\"StateFlags\"\t\t\"4\"") && p.Text.Contains("\"UpdateResult\"\t\t\"0\"") && p.Text.Contains("\"TargetBuildID\"\t\t\"0\""), "acf: StateFlags 4, UpdateResult 0, the served buildid and TargetBuildID 0 are written");
        Check(new[] { "BytesToDownload", "BytesDownloaded", "StagingSize", "BytesToStage", "BytesStaged" }.All(k => p.Text.Contains("\"" + k + "\"\t\t\"0\"")) && !p.Text.Contains("StagedDepots") && p.Text.Contains("\"LastUpdated\"\t\t\"1796400000\""), "acf: the byte counters and StagingSize are 0, the StagedDepots block is gone, LastUpdated is set");
        var expectedSum = ServedDepots.Sum(x => x.Size) + 23;
        Check(p.Text.Contains("\"SizeOnDisk\"\t\t\"" + expectedSum + "\"") && expectedSum == 81311737326L, "acf: SizeOnDisk is the sum of every installed depot (" + expectedSum + ") including the one the server does not have");
        Check(p.Text.Contains("\"401531\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"1111111111111111111\"\n\t\t\t\"size\"\t\t\"23\"") && p.Text.Contains("\"373301\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"2413546771360826515\"\n\t\t\t\"size\"\t\t\"5583452303\"") && p.Text.Contains("\"manifest\"\t\t\"4953154169869189936\""), "acf: the server's depots get its manifest and size; the depot it does not have (401531) is left as it is");
        // line by line: every line outside the planned values is identical and in order; the only lines gone are the 8 of StagedDepots
        var planned = new[] { "\"buildid\"", "\"StateFlags\"", "\"SizeOnDisk\"", "\"LastUpdated\"", "\"StagingSize\"", "\"UpdateResult\"", "\"BytesToDownload\"", "\"BytesDownloaded\"", "\"BytesToStage\"", "\"BytesStaged\"", "\"TargetBuildID\"", "\"manifest\"", "\"size\"" };
        var stagedAt = Array.IndexOf(beforeLines, "\t\"StagedDepots\"");
        var oldOther = beforeLines.Select((l, i) => (l, i)).Where(t => !(t.i >= stagedAt && t.i < stagedAt + 8) && !planned.Any(k => t.l.Contains(k))).Select(t => t.l).ToList();
        var newOther = afterLines.Where(l => !planned.Any(k => l.Contains(k))).ToList();
        Check(stagedAt > 0 && beforeLines.Length - afterLines.Length == 8 && oldOther.SequenceEqual(newOther), "acf: every other line (LauncherPath, LastOwner, SharedDepots, UserConfig, MountedConfig, installdir ...) is identical and in place; only the 8 lines of StagedDepots are gone");
        Check(SteamAcfPatcher.Compute(p.Text, Served(), 1796499999).Status == AcfPatchStatus.NoChange, "acf: idempotent, patching the result again changes nothing (LastUpdated is not touched when nothing else changes)");
        var pc = SteamAcfPatcher.Compute(LaptopAcf("\r\n"), Served(), 1);
        Check(pc.Status == AcfPatchStatus.Patch && !pc.Text.Replace("\r\n", "").Contains("\n") && !pc.Text.Contains("StagedDepots"), "acf: CRLF line endings are kept");
        var low = SteamAcfPatcher.Compute(LaptopAcf("\n", "lastupdated"), Served(), 1796400001);
        Check(low.Text.Contains("\"lastupdated\"\t\t\"1796400001\"") && !low.Text.Contains("\"LastUpdated\""), "acf: a lower-case lastupdated key (as Steam writes it) is found");
        Check(SteamAcfPatcher.Compute(LaptopAcf(build: "999999999"), Served(), 1).Status == AcfPatchStatus.Refused, "acf: a file already at a newer build than the server's is never lowered");
        var pm = SteamAcfPatcher.Compute(before, ParseSteam(SteamJson(27133699, extra: new[] { ("999999", "5", 5L) }), 27133699)!, 1);
        Check(pm.Status == AcfPatchStatus.Refused && pm.Reason.Contains("lacks"), "acf: a depot the server expects and the file lacks refuses (none is inserted)");
        Check(SteamAcfPatcher.Compute("\"AppState\" { \"appid\" \"570\" }", Served(), 1).Status == AcfPatchStatus.Refused && SteamAcfPatcher.Compute("garbage", Served(), 1).Status == AcfPatchStatus.Refused && SteamAcfPatcher.Compute(before.Replace("{\n\t\t\"373301\"", "{\n\t\t\"373301\" bare"), Served(), 1).Status == AcfPatchStatus.Refused, "acf: a file that is not a game's, or does not parse, refuses");

        // duplicate keys and a BOM are refused, never guessed at
        Check(SteamAcfPatcher.Compute(before.Replace("\t\"LastOwner\"", "\t\"buildid\"\t\t\"1\"\n\t\"LastOwner\""), Served(), 1).Status == AcfPatchStatus.Refused
              && SteamAcfPatcher.Compute(before.Replace("\t\"UpdateResult\"\t\t\"4\"", "\t\"UpdateResult\"\t\t\"4\"\n\t\"UpdateResult\"\t\t\"0\""), Served(), 1).Status == AcfPatchStatus.Refused
              && SteamAcfPatcher.Compute(before.Replace("\t\t\"373301\"\n\t\t{\n\t\t\t\"manifest\"", "\t\t\"373301\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"5\"\n\t\t\t\"manifest\""), Served(), 1).Status == AcfPatchStatus.Refused
              && SteamAcfPatcher.Compute(before.Replace("\t\t\"373302\"", "\t\t\"373301\""), Served(), 1).Status == AcfPatchStatus.Refused, "acf: a repeated key (buildid, UpdateResult), a repeated depot or a repeated depot value refuses");
        var bom = SteamAcfPatcher.Compute("\u00EF\u00BB\u00BF" + before, Served(), 1);
        Check(bom.Status == AcfPatchStatus.Refused && bom.Reason.Contains("byte-order mark"), "acf: a file with a BOM is refused with a message that says so");

        // the server's real library fixture (found beside the repository when this runs from a build folder)
        var fixtures = FindFixtures();
        if (fixtures != null)
        {
            var outer = L1.GetString(File.ReadAllBytes(Path.Combine(fixtures, "appmanifest_570_outer.acf")));
            var info = ParseSteam(SteamJson(27133699), 27133699)!;
            var po = SteamAcfPatcher.Compute(outer, info, 1796500000);
            var diffs = outer.Split('\n').Zip(po.Text.Split('\n'), (a, b) => (a, b)).Where(t => t.a != t.b).Select(t => t.a.Trim()).ToList();
            Check(po.Status == AcfPatchStatus.Patch && po.Text.Split('\n').Length == outer.Split('\n').Length && diffs.All(d => d.StartsWith("\"BytesToDownload\"") || d.StartsWith("\"BytesDownloaded\"") || d.StartsWith("\"BytesToStage\"") || d.StartsWith("\"BytesStaged\"") || d.StartsWith("\"lastupdated\"")),
                "acf: on the server's library fixture only the byte counters and lastupdated change (" + diffs.Count + " lines)");
            Check(SteamAcfPatcher.Compute(po.Text, info, 5).Status == AcfPatchStatus.NoChange, "acf: the fixture patched once is a fixed point");
        }
        else Check(true, "acf: the repository fixtures were not found from this folder; only the generated library file was used");

        // ---------- hostile values from the server
        Check(ParseSteam(SteamJson(27133699), 27133699) != null && ParseSteam(SteamJson(27133699), 27133700) == null, "server values: a valid object parses and only for the build the server serves");
        Dictionary<string, object> With(Action<Dictionary<string, object>> f) { var d = SteamJson(27133699); f(d); return d; }
        Dictionary<string, object> Depot(Dictionary<string, object> d, int i) => (Dictionary<string, object>)((List<object>)d["depots"])[i];
        var bad = new List<Dictionary<string, object>>
        {
            With(d => Depot(d, 0)["manifest"] = "12\"34"), With(d => Depot(d, 0)["manifest"] = "12}34"), With(d => Depot(d, 0)["manifest"] = "12\n34"),
            With(d => Depot(d, 0)["manifest"] = "-5"), With(d => Depot(d, 0)["manifest"] = "0x10"), With(d => Depot(d, 0)["manifest"] = "99999999999999999999999999"),
            With(d => Depot(d, 0)["size"] = -1), With(d => Depot(d, 0)["size"] = "1\"2"), With(d => Depot(d, 0)["size"] = 1.5),
            With(d => Depot(d, 0)["id"] = "37 33"), With(d => Depot(d, 0)["id"] = "12\"\n\t}\t\"x"), With(d => Depot(d, 1)["id"] = "373301"),
            With(d => d["depots"] = new List<object>()),
            With(d => d["depots"] = Enumerable.Range(1, 65).Select(i => (object)new Dictionary<string, object> { ["id"] = i.ToString(), ["manifest"] = "1", ["size"] = 1 }).ToList()),
            With(d => d["stateFlags"] = 1062), With(d => d["targetBuildId"] = "200"), With(d => d["buildId"] = "2\"00")
        };
        Check(bad.All(b => ParseSteam(b, 27133699) == null), "server values: " + bad.Count + " hostile objects (quote, brace, line break, sign, hex, overflow, fraction, duplicate id, too many depots, an update in progress, a target build) are all rejected");
        Check(ParseSteam(With(d => Depot(d, 0)["size"] = 1L << 51), 27133699) == null && ParseSteam(With(d => { Depot(d, 0)["size"] = (1L << 49) + 1; Depot(d, 1)["size"] = (1L << 49) + 1; }), 27133699) == null && ParseSteam(With(d => Depot(d, 0)["size"] = "99999999999999999"), 27133699) == null, "server values: a depot over 2^50 bytes, or sizes whose sum passes it, are rejected");
        Check(Served().Depots.All(x => SteamInfo.IsDecimal(x.Id, 10) && SteamInfo.IsDecimal(x.Manifest, 20)), "server values: what is accepted is digits only, so no value can break out of a quoted string");

        // ---------- the layout
        var root0 = SteamInstall(work, "layout0", A, LaptopAcf(), out var acf0);
        Check(UpdateLayout.FindSteamAcf(root0, 570) == acf0, "layout: <library>\\steamapps\\common\\<installdir> with its appmanifest beside it is the supported variant");
        var innerRoot = Path.Combine(work, "layoutInner", "dota 2 beta"); Write(innerRoot, A); Directory.CreateDirectory(Path.Combine(innerRoot, "steamapps")); File.WriteAllBytes(Path.Combine(innerRoot, "steamapps", "appmanifest_570.acf"), L1.GetBytes(LaptopAcf()));
        Check(UpdateLayout.IsSteamManaged(innerRoot, 570) && UpdateLayout.FindSteamAcf(innerRoot, 570) == null, "layout: steamcmd's inner file (<root>\\steamapps) is Steam-owned but not the supported variant: check only");
        File.WriteAllBytes(acf0, L1.GetBytes(LaptopAcf().Replace("\"dota 2 beta\"", "\"another folder\"")));
        Check(UpdateLayout.FindSteamAcf(root0, 570) == null, "layout: an installdir that is not this folder's name is not supported");

        // ---------- Steam open and no confirmed close: nothing changes
        var rootOff = SteamInstall(work, "off", A, LaptopAcf(), out var acfOff);
        var libOff = Path.Combine(work, "off");
        Serve(fake, B, 7007, "mB", 27133699);
        fake.SteamInfo = SteamJson(27133699);
        var snapOff = Snapshot(libOff); var hits = fake.FileHits;
        h.SteamRunning = () => true;
        r = await h.Go(fake, rootOff);
        Check(r.Outcome == ApplyOutcome.SteamOpen && r.Message.Contains("Close Steam") && Snapshot(libOff) == snapOff && fake.FileHits == hits, "Steam open, no confirmed close: 'Close Steam and press UPDATE again', no file touched, nothing downloaded");

        // ---------- Steam closed: files, then the state file
        h.SteamRunning = () => false;
        var acfOriginal = Bytes(acfOff);
        r = await h.Go(fake, rootOff);
        var afterAcf = Bytes(acfOff);
        Check(r.Ok && TreeIs(rootOff, B) && r.Message.Contains("Steam's state file now says"), "Steam closed: the files are B and Steam's state file is recorded (" + r.Outcome + " " + r.Message + ")");
        Check(L1.GetString(afterAcf) == SteamAcfPatcher.Compute(LaptopAcf(), Served(), FixedStamp).Text, "acf: the file on disk is exactly the planned patch of the original");
        var backups = Directory.GetFiles(P(rootOff, ".skynet-update/acf-backup"));
        Check(backups.Length == 1 && Bytes(backups[0]).SequenceEqual(acfOriginal), "acf: a byte-identical copy of the original was kept under .skynet-update\\acf-backup");
        Check(!File.Exists(acfOff + ".skynet-tmp") && InstallRecord.ReadHeader(rootOff)?.State == "clean" && InstallRecord.ReadHeader(rootOff)?.SteamPending == false, "acf: no temporary file is left and the record is clean with nothing pending");
        var snapDone = Snapshot(libOff); var hits2 = fake.FileHits;
        r = await h.Go(fake, rootOff);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && Snapshot(libOff) == snapDone && Bytes(acfOff).SequenceEqual(afterAcf) && fake.FileHits == hits2, "idempotent: pressing UPDATE again changes nothing, not even the state file");

        // ---------- a cut between the files and the state file: the next UPDATE does only the state file
        var rootCut = SteamInstall(work, "cutacf", A, LaptopAcf(), out var acfCut);
        var cutOriginal = Bytes(acfCut);
        h.BeforeAcf = () => throw new InvalidOperationException("power cut");
        r = await h.Go(fake, rootCut);
        h.BeforeAcf = null;
        Check(r.Outcome == ApplyOutcome.Failed && r.Resumable && TreeIs(rootCut, B) && Bytes(acfCut).SequenceEqual(cutOriginal) && InstallRecord.ReadHeader(rootCut)?.SteamPending == true, "cut: the files are B, Steam's state file is untouched and the record says it is pending");
        hits = fake.FileHits;
        r = await h.Go(fake, rootCut);
        Check(r.Ok && fake.FileHits == hits && L1.GetString(Bytes(acfCut)).Contains("\"buildid\"\t\t\"27133699\"") && InstallRecord.ReadHeader(rootCut)?.SteamPending == false, "cut: with steam.inf already new the version guard does not skip the state file; it is written after the hash check and nothing is downloaded again");
        // a file that changed after it was verified: the state file is not written; a file only touched is hashed again and passes
        var rootEdit = SteamInstall(work, "edited", A, LaptopAcf(), out var acfEdit);
        var editOriginal = Bytes(acfEdit);
        var exeEdit = P(rootEdit, "game/bin/win64/dota2.exe");
        h.BeforeAcf = () => { var b = File.ReadAllBytes(exeEdit); b[5] ^= 0xFF; File.WriteAllBytes(exeEdit, b); };
        r = await h.Go(fake, rootEdit);
        h.BeforeAcf = null;
        Check(r.Outcome == ApplyOutcome.SteamRecordFailed && r.Message.Contains("changed while updating") && Bytes(acfEdit).SequenceEqual(editOriginal), "recheck: a verified file whose bytes changed (same length, new write time) before the write stops it: Steam's state file is untouched");
        r = await h.Go(fake, rootEdit);
        Check(r.Ok && TreeIs(rootEdit, B) && !Bytes(acfEdit).SequenceEqual(editOriginal), "recheck: the next UPDATE hashes it again, repairs it and records Steam");
        var rootTouch = SteamInstall(work, "touched", A, LaptopAcf(), out var acfTouch);
        h.BeforeAcf = () => File.SetLastWriteTimeUtc(P(rootTouch, "game/bin/win64/dota2.exe"), new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        r = await h.Go(fake, rootTouch);
        h.BeforeAcf = null;
        Check(r.Ok && !Bytes(acfTouch).SequenceEqual(L1.GetBytes(LaptopAcf())), "recheck: a file whose write time changed but whose bytes are the same is hashed again and passes");
        var rootBusyAcf = SteamInstall(work, "busyacf", A, LaptopAcf(), out var acfBusyAcf);
        ApplyRun.BusyThrottleMs = 0;
        h.BeforeAcf = () => h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", Exe(rootBusyAcf)) };
        r = await h.Go(fake, rootBusyAcf);
        h.BeforeAcf = null; h.Procs = new List<ProcessEntry>();
        Check(r.Outcome == ApplyOutcome.GameRunning && Bytes(acfBusyAcf).SequenceEqual(L1.GetBytes(LaptopAcf())), "recheck: the game started before the write: the state file is not written");
        var rootBehind = SteamInstall(work, "behind", B, LaptopAcf(), out var acfBehind);
        InstallRecord.WriteHeader(rootBehind, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 27133699, State = "clean" });
        r = await h.Go(fake, rootBehind);
        Check(r.Ok && L1.GetString(Bytes(acfBehind)).Contains("\"buildid\"\t\t\"27133699\""), "behind: files equal to the server's and an older build in Steam's file: only the state file is written");

        // ---------- Steam starts while updating
        var rootMidSteam = SteamInstall(work, "steammid", A, LaptopAcf(), out var acfMid);
        var midOriginal = Bytes(acfMid);
        var steamCalls = 0;
        h.SteamRunning = () => ++steamCalls > 6;
        r = await h.Go(fake, rootMidSteam);
        Check(r.Outcome == ApplyOutcome.SteamOpen && r.Resumable && Bytes(acfMid).SequenceEqual(midOriginal) && InstallRecord.ReadHeader(rootMidSteam)?.State == "updating", "steam starts mid-update: the run stops resumable, the state file is untouched");
        h.SteamRunning = () => false;
        r = await h.Go(fake, rootMidSteam);
        Check(r.Ok && TreeIs(rootMidSteam, B) && L1.GetString(Bytes(acfMid)).Contains("\"buildid\"\t\t\"27133699\""), "steam starts mid-update: closing it and pressing UPDATE finishes both");

        // ---------- Steam starts between the check and the write
        var rootRace = SteamInstall(work, "race", A, LaptopAcf(), out var acfRace);
        var raceOriginal = Bytes(acfRace);
        var steamNow = false;
        h.SteamRunning = () => steamNow;
        h.AcfHook = stage => { if (stage == "tmp") steamNow = true; };
        r = await h.Go(fake, rootRace);
        Check(r.Outcome == ApplyOutcome.SteamOpen && Bytes(acfRace).SequenceEqual(raceOriginal) && !File.Exists(acfRace + ".skynet-tmp") && TreeIs(rootRace, B), "race: Steam appearing right before the swap aborts without writing (files done, state file and temporary clean)");
        h.AcfHook = null; steamNow = false;
        Check((await h.Go(fake, rootRace)).Ok && !Bytes(acfRace).SequenceEqual(raceOriginal), "race: the next UPDATE records it");

        // ---------- the state file is locked, or the write fails half way
        var rootLock = SteamInstall(work, "locked", A, LaptopAcf(), out var acfLock);
        var lockOriginal = Bytes(acfLock);
        using (var held = new FileStream(acfLock, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            r = await h.Go(fake, rootLock);
            Check(r.Outcome == ApplyOutcome.SteamOpen && Bytes(acfLock).SequenceEqual(lockOriginal) && TreeIs(rootLock, B), "locked: a state file Steam still holds is not written; the files are done and UPDATE finishes it later");
        }
        Check((await h.Go(fake, rootLock)).Ok, "locked: once released the state file is recorded");
        foreach (var stage in new[] { "tmp", "replaced" })
        {
            var rootF = SteamInstall(work, "fail-" + stage, A, LaptopAcf(), out var acfF);
            var fOriginal = Bytes(acfF);
            h.AcfHook = s => { if (s == stage) throw new IOException("disk error"); };
            r = await h.Go(fake, rootF);
            h.AcfHook = null;
            Check(r.Outcome == ApplyOutcome.SteamRecordFailed && Bytes(acfF).SequenceEqual(fOriginal) && !File.Exists(acfF + ".skynet-tmp") && r.Resumable, "write fails at '" + stage + "': the original state file is back byte for byte, no temporary left, UPDATE can retry");
            Check((await h.Go(fake, rootF)).Ok && !Bytes(acfF).SequenceEqual(fOriginal), "write fails at '" + stage + "': the retry works");
        }

        // ---------- the server does not publish, or publishes something the file cannot take: nothing is touched
        var rootNo = SteamInstall(work, "nopub", A, LaptopAcf(), out _);
        var libNo = Path.Combine(work, "nopub");
        var snapNo = Snapshot(libNo);
        fake.SteamInfo = null; hits = fake.FileHits;
        r = await h.Go(fake, rootNo);
        Check(r.Outcome == ApplyOutcome.SteamStateUnavailable && Snapshot(libNo) == snapNo && fake.FileHits == hits, "no steam in info: the install is not touched at all and the message says to update from Steam");
        fake.SteamInfo = SteamJson(27133699, extra: new[] { ("999999", "5", 5L) });
        r = await h.Go(fake, rootNo);
        Check(r.Outcome == ApplyOutcome.SteamStateUnavailable && Snapshot(libNo) == snapNo && fake.FileHits == hits && r.Message.Contains("lacks"), "a depot missing in Steam's file: nothing is touched, before any download");
        fake.SteamInfo = SteamJson(27133700);
        r = await h.Go(fake, rootNo);
        Check(r.Outcome == ApplyOutcome.SteamStateUnavailable && Snapshot(libNo) == snapNo, "steam for another build than the one served: ignored, nothing touched");
        fake.SteamInfo = SteamJson(27133699, flags: 1062);
        Check((await h.Go(fake, rootNo)).Outcome == ApplyOutcome.SteamStateUnavailable && Snapshot(libNo) == snapNo, "steam not at rest (StateFlags 1062): ignored, nothing touched");
        fake.SteamInfo = SteamJson(27133699);
        var rootNewer = SteamInstall(work, "newerbuild", A, LaptopAcf(build: "999999999"), out _);
        var snapNewer = Snapshot(Path.Combine(work, "newerbuild"));
        r = await h.Go(fake, rootNewer);
        Check(r.Outcome == ApplyOutcome.SteamStateUnavailable && Snapshot(Path.Combine(work, "newerbuild")) == snapNewer, "never lower: Steam's file at a newer build than the server's refuses and nothing is touched");

        // ---------- the close step: Steam is closed only when the run is about to change files, and only through the confirmed request (fakes only)
        await CloseFlowChecks(work, fake, h, A, B);
        h.SteamRunning = () => false; h.EnsureClosed = null;

        // ---------- the gate and the status
        UpdateStatus St(bool acf, bool offered) => new UpdateStatus { State = UpdateState.UpdateAvailable, ManagedBySteam = true, SteamAcfSupported = acf, SteamUpdateOffered = offered, LocalVersion = 7004, ServerVersion = 7007 };
        Check(!UpdateGate.CanUpdate(St(false, false), out var w2) && w2.Contains("laid out") && !UpdateGate.CanUpdate(St(true, false), out var w3) && w3.Contains("does not publish") && UpdateGate.CanUpdate(St(true, true), out _),
            "gate: a Steam install enables UPDATE with a supported layout and a published state, each refusal with its own reason");
        fake.ManifestJson = ManifestOf(B, 7007, "mB");
        var rootS = SteamInstall(work, "statuslib", A, LaptopAcf(), out _);
        UpdateChecker.ForgetCache();
        var st = await Run(fake, Exe(rootS));
        Check(st.SteamUpdateOffered && st.Headline.Contains("asks to close Steam") && !st.Headline.Contains("allow") && !st.Headline.Contains("option"), "check: the server publishing Steam's state, the status offers UPDATE and says it asks to close Steam");
        fake.SteamInfo = null; UpdateChecker.ForgetCache();
        var stNoPub = await Run(fake, Exe(rootS));
        Check(!stNoPub.SteamUpdateOffered && stNoPub.SteamAcfSupported && stNoPub.Headline.Contains("does not publish") && !stNoPub.Headline.Contains("laid out"), "check: no Steam state published: its own message, not the layout one");
        var stLay = await Run(fake, Exe(root0));
        Check(!stLay.SteamUpdateOffered && !stLay.SteamAcfSupported && stLay.Headline.Contains("not laid out") && !stLay.Headline.Contains("does not publish"), "check: an unsupported layout: its own message");
        fake.SteamInfo = SteamJson(27133699);
        var oldCfg = JsonSerializer.Deserialize<GameIniSettings>("{\"ServerUrl\":\"x\",\"allowSteamUpdate\":true,\"AllowSteamUpdate\":true}");
        Check(oldCfg != null && oldCfg.ServerUrl == "x" && !JsonSerializer.Serialize(new GameIniSettings()).Contains("AllowSteamUpdate", StringComparison.OrdinalIgnoreCase), "option: an old config that still has the removed setting reads fine and it is never written again");
        Check(Views.GameSettingsWindow.IsUpdatable(570) && !Views.GameSettingsWindow.IsUpdatable(480) && !Views.GameSettingsWindow.IsUpdatable(0), "option: only Dota 2 (570) is updatable");

        // ---------- a hotfix build (same ClientVersion, higher build id) in a Steam install: files and the state file are updated
        var Dh = VerB(); Dh[2] = new Entry("game/dota/pak01_dir.vpk", Blocks(4321, 110, 311, 12));
        var rootHot = SteamInstall(work, "hotfixsteam", B, LaptopAcf(build: "27133699"), out var acfHot);
        InstallRecord.WriteHeader(rootHot, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 27133699, State = "clean" });
        Serve(fake, Dh, 7007, "mD", 27160998);
        fake.SteamInfo = SteamJson(27160998);
        h.SteamRunning = () => false; h.BeforeAcf = null;
        UpdateChecker.ForgetCache();
        var stHot = await UpdateChecker.CheckAsync(new UpdateCheckRequest { ExePath = Exe(rootHot), AppId = 570, BaseUrl = fake.BaseUrl }, Tok, null, default);
        Check(stHot.State == UpdateState.UpdateAvailable && stHot.HotfixBuild && stHot.SteamUpdateOffered && UpdateGate.CanUpdate(stHot, out _) && stHot.Headline.Contains("(hotfix)"), "hotfix steam: a normal check offers UPDATE");
        r = await h.Go(fake, rootHot);
        Check(r.Ok && TreeIs(rootHot, Dh) && InstallRecord.ReadHeader(rootHot)?.BuildId == 27160998 && InstallRecord.ReadHeader(rootHot)?.State == "clean" && L1.GetString(Bytes(acfHot)).Contains("\"buildid\"\t\t\"27160998\""), "hotfix steam: the files are the hotfix build, the record and Steam's state file say the new build (" + r.Outcome + " " + r.Message + ")");
        fake.SteamInfo = null;

        await CrossDriveChecks(work, fake, h);
    }

    private static SteamCloseDeps FakeClose(SteamPresence[] seq, List<string> shut, List<int> delays, int[] probes, string? exe = "C:\\fake\\Steam\\steam.exe", Func<int, CancellationToken, Task>? delay = null)
        => new SteamCloseDeps
        {
            Probe = () => seq[Math.Min(probes[0]++, seq.Length - 1)],
            SteamExe = () => exe,
            Shutdown = path => shut.Add(path),
            Delay = delay ?? ((ms, c) => { delays.Add(ms); c.ThrowIfCancellationRequested(); return Task.CompletedTask; })
        };

    // The closer and the way a run uses it. Fake process list, fake shutdown, fake clock: no real process is read or started.
    private static async Task CloseFlowChecks(string work, Fake fake, Harness h, List<Entry> A, List<Entry> B)
    {
        const SteamPresence N = SteamPresence.None, C = SteamPresence.Client, W = SteamPresence.HelpersOnly, U = SteamPresence.Unknown;
        List<string> shut; List<int> delays; int[] probes; SteamCloseOutcome o;
        void Reset() { shut = new(); delays = new(); probes = new[] { 0 }; }

        Check(SteamCloser.NeedsClose(true, true) && !SteamCloser.NeedsClose(true, false) && !SteamCloser.NeedsClose(false, true) && !SteamCloser.NeedsClose(false, false), "close: it is needed only for a Steam install while Steam runs");
        Reset(); var fd = FakeClose(new[] { N }, shut, delays, probes);
        Check(fd.Shutdown.Method.Name != "RealShutdown" && fd.Probe.Method.Name != "RealProbe" && fd.SteamExe.Method.Name != "RealSteamExe", "close: the self-check runs with fakes, never the real probe, path lookup or shutdown");
        o = await SteamCloser.CloseAsync(fd, default, null);
        Check(o.Result == SteamCloseResult.NotRunning && shut.Count == 0 && delays.Count == 0, "close: Steam not running: nothing is sent and nothing is waited for");

        Reset(); var seen = new List<int>();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C, C, C, N, N }, shut, delays, probes), default, s => seen.Add(s));
        Check(o.Result == SteamCloseResult.Closed && shut.Count == 1 && shut[0].EndsWith("steam.exe") && delays.Count == 3 && delays.All(d => d == 500) && seen.Count == 3, "close: running, one -shutdown request to steam.exe, polls every 500 ms until two clean polls (" + o.Result + ", " + shut.Count + " requests, " + delays.Count + " waits)");

        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C, N, C, N, N }, shut, delays, probes), default, null);
        Check(o.Result == SteamCloseResult.Closed && probes[0] == 5 && shut.Count == 1, "close: Steam that is gone for one poll and comes back is not taken as closed; still one request");
        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C, N, U, N, N }, shut, delays, probes), default, null);
        Check(o.Result == SteamCloseResult.Closed && probes[0] == 5, "close: a poll that cannot tell counts as not closed");

        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { W, W, N, N }, shut, delays, probes), default, null);
        Check(o.Result == SteamCloseResult.Closed && shut.Count == 0 && delays.Count == 2, "close: only steamwebhelper left: -shutdown is not sent (it would start Steam's window), the helpers are waited for");

        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C }, shut, delays, probes), default, null);
        Check(o.Result == SteamCloseResult.TimedOut && shut.Count == 1 && delays.Count == 120 && o.Message.Contains("60 seconds") && o.Message.Contains("never forces") && o.Message.Contains("No game file was changed") && o.Message.Contains("may still be closing"), "close: Steam that never closes: one request, 60 s of waiting (120 polls on the fake clock), then a message that says nothing was forced or changed (" + delays.Count + ")");

        Reset();
        using (var cts = new CancellationTokenSource())
        {
            o = await SteamCloser.CloseAsync(FakeClose(new[] { C }, shut, delays, probes, delay: (ms, c) => { delays.Add(ms); if (delays.Count == 3) cts.Cancel(); c.ThrowIfCancellationRequested(); return Task.CompletedTask; }), cts.Token, null);
        }
        Check(o.Result == SteamCloseResult.Cancelled && shut.Count == 1 && delays.Count == 3 && o.Message.Contains("may still be closing") && o.Message.Contains("No game file was changed"), "close: cancelled during the wait: the wait stops, the message says the request was sent");

        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C }, shut, delays, probes, exe: null), default, null);
        Check(o.Result == SteamCloseResult.CannotAsk && shut.Count == 0 && delays.Count == 0 && o.Message.Contains("could not ask Steam"), "close: no steam.exe to ask: CannotAsk, no wait");
        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C }, shut, delays, probes, exe: "C:\\fake\\Steam\\steamwebhelper.exe"), default, null);
        Check(o.Result == SteamCloseResult.CannotAsk && shut.Count == 0, "close: only a file named steam.exe is ever started");
        Reset();
        var throwing = FakeClose(new[] { C }, shut, delays, probes); throwing.Shutdown = _ => throw new InvalidOperationException("denied");
        o = await SteamCloser.CloseAsync(throwing, default, null);
        Check(o.Result == SteamCloseResult.CannotAsk && delays.Count == 0, "close: a shutdown that cannot be started: CannotAsk, no wait");
        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { U }, shut, delays, probes), default, null);
        Check(o.Result == SteamCloseResult.CannotAsk && shut.Count == 0, "close: processes that cannot be listed: no request is sent");

        // a token that is already cancelled: nothing is sent
        Reset();
        using (var pre = new CancellationTokenSource())
        {
            pre.Cancel();
            o = await SteamCloser.CloseAsync(FakeClose(new[] { C }, shut, delays, probes), pre.Token, null);
        }
        Check(o.Result == SteamCloseResult.Cancelled && shut.Count == 0 && delays.Count == 0, "close: a token already cancelled: Cancelled, no shutdown is sent");
        // a probe that throws in the middle of the wait never escapes
        Reset();
        var calls0 = 0;
        var thrower = FakeClose(new[] { C }, shut, delays, probes); thrower.Probe = () => { if (++calls0 == 3) throw new InvalidOperationException("probe broke"); return C; };
        o = await SteamCloser.CloseAsync(thrower, default, null);
        Check(o.Result == SteamCloseResult.CannotAsk && shut.Count == 1 && o.Message.Contains("probe broke") && o.Message.Contains("may still be closing"), "close: a probe that throws mid-wait is a result with a message, not an exception");
        // a progress callback that throws is only a lost display
        Reset();
        o = await SteamCloser.CloseAsync(FakeClose(new[] { C, C, N, N }, shut, delays, probes), default, s => throw new InvalidOperationException("ui"));
        Check(o.Result == SteamCloseResult.Closed && shut.Count == 1, "close: a progress callback that throws does not stop the close");
        // which steam.exe may be asked
        Check(SteamCloser.PickSteamExe(new string?[] { null }, _ => true) == null && SteamCloser.PickSteamExe(new string?[0], _ => true) == null
            && SteamCloser.PickSteamExe(new string?[] { null, "C:\\s\\steam.exe" }, _ => true) == "C:\\s\\steam.exe" && SteamCloser.PickSteamExe(new string?[] { "C:\\s\\steam.exe" }, _ => false) == null
            && SteamCloser.PickSteamExe(new string?[] { "C:\\s\\steam.exe.bat", "C:\\s\\steam.exe " }, _ => true) == null,
            "close: a running steam whose path cannot be read (elevated, another session) is never replaced by the registry path: nothing is started; only an existing file named steam.exe counts");

        // ---- inside a run (Steam installs; the closer is a fake that flips the fake Steam)
        var libC = Path.Combine(work, "closeA");
        var rootC = SteamInstall(work, "closeA", A, LaptopAcf(), out var acfC);
        var acfC0 = Bytes(acfC);
        var steamUp = true; var calls = 0; var originalAtCall = false; var after = 0; var restart = false;
        h.SteamRunning = () => steamUp || (restart && ++after > 3);
        Func<SteamCloseOutcome> result = () => new SteamCloseOutcome { Result = SteamCloseResult.Closed };
        h.EnsureClosed = ct => { calls++; originalAtCall = TreeIs(rootC, A) && Bytes(acfC).SequenceEqual(acfC0); if (result().Result == SteamCloseResult.Closed) steamUp = false; return Task.FromResult(result()); };
        var r = await h.Go(fake, rootC);
        Check(r.Ok && calls == 1 && originalAtCall && TreeIs(rootC, B) && !Bytes(acfC).SequenceEqual(acfC0), "run: Steam open and a confirmed close: asked once, with the install still untouched, then the files and Steam's state file are updated (" + r.Outcome + " " + r.Message + ")");

        // a close that fails or is cancelled: nothing changed, the outcome carries the closer's message
        foreach (var bad in new[] { SteamCloseResult.TimedOut, SteamCloseResult.CannotAsk, SteamCloseResult.Cancelled })
        {
            var name = "closeBad" + bad;
            var rootB = SteamInstall(work, name, A, LaptopAcf(), out var acfB);
            var snap = Snapshot(Path.Combine(work, name)); var hitsB = fake.FileHits; var acfB0 = Bytes(acfB);
            steamUp = true; calls = 0;
            result = () => new SteamCloseOutcome { Result = bad, Message = "closer says " + bad };
            r = await h.Go(fake, rootB);
            Check(r.Outcome == (bad == SteamCloseResult.Cancelled ? ApplyOutcome.Cancelled : ApplyOutcome.SteamOpen) && r.Message == "closer says " + bad && r.Resumable && calls == 1 && TreeIs(rootB, A) && Bytes(acfB).SequenceEqual(acfB0) && fake.FileHits == hitsB, "run: close " + bad + ": the update stops with the closer's message, no file or state file touched, nothing downloaded");
        }

        // Steam coming back after the close step: the checks before the swap still stop it
        var rootRe = SteamInstall(work, "closeRe", A, LaptopAcf(), out var acfRe); var acfRe0 = Bytes(acfRe);
        steamUp = true; calls = 0; after = 0; restart = true;
        result = () => new SteamCloseOutcome { Result = SteamCloseResult.Closed };
        r = await h.Go(fake, rootRe);
        restart = false;
        Check(r.Outcome == ApplyOutcome.SteamOpen && calls == 1 && Bytes(acfRe).SequenceEqual(acfRe0) && !TreeIs(rootRe, B), "run: Steam started again after the close step: SteamOpen before the first swap, the state file is untouched");

        // a game started after the run began (from Steam): Steam is not closed under it
        var rootLate = SteamInstall(work, "closeLate", A, LaptopAcf(), out _);
        steamUp = true; calls = 0; restart = false; result = () => new SteamCloseOutcome { Result = SteamCloseResult.Closed };
        var lateStarted = false;
        h.SteamRunning = () => { if (!lateStarted) { lateStarted = true; h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", Exe(rootLate)) }; } return true; };
        r = await h.Go(fake, rootLate);
        h.Procs = new List<ProcessEntry>(); h.SteamRunning = () => steamUp || (restart && ++after > 3);
        Check(r.Outcome == ApplyOutcome.GameRunning && calls == 0 && TreeIs(rootLate, A), "run: the game started just before the close step: Steam is not closed, nothing changed");

        // the closer is not called for a run that will not write
        steamUp = true; calls = 0; result = () => new SteamCloseOutcome { Result = SteamCloseResult.Closed };
        var rootGame = SteamInstall(work, "closeGame", A, LaptopAcf(), out _);
        h.Procs = new List<ProcessEntry> { new ProcessEntry("dota2", Exe(rootGame)) };
        r = await h.Go(fake, rootGame);
        h.Procs = new List<ProcessEntry>();
        Check(r.Outcome == ApplyOutcome.GameRunning && calls == 0, "run: the game is running: Steam is not closed");
        fake.SteamInfo = null;
        var rootNp = SteamInstall(work, "closeNoPub", A, LaptopAcf(), out _);
        r = await h.Go(fake, rootNp);
        fake.SteamInfo = SteamJson(27133699);
        Check(r.Outcome == ApplyOutcome.SteamStateUnavailable && calls == 0, "run: the server does not publish Steam's state: Steam is not closed");
        var rootLay = SteamInstall(work, "closeLay", A, LaptopAcf().Replace("\"dota 2 beta\"", "\"another folder\""), out _);
        r = await h.Go(fake, rootLay);
        Check(r.Outcome == ApplyOutcome.SteamManaged && calls == 0, "run: an unsupported layout: Steam is not closed");
        var rootCur = SteamInstall(work, "closeCur", B, SteamAcfPatcher.Compute(LaptopAcf(), Served(), FixedStamp).Text, out _);
        InstallRecord.WriteHeader(rootCur, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 27133699, State = "clean" });
        r = await h.Go(fake, rootCur);
        Check(r.Outcome == ApplyOutcome.AlreadyCurrent && calls == 0, "run: nothing to update: Steam is not closed (" + r.Outcome + ")");
        r = await h.Go(fake, rootC);
        Check(calls == 0, "run: pressing UPDATE again on an updated install does not close Steam");

        // Steam not running: the closer is not used
        steamUp = false; calls = 0;
        var rootNr = SteamInstall(work, "closeNr", A, LaptopAcf(), out _);
        r = await h.Go(fake, rootNr);
        Check(r.Ok && calls == 0, "run: Steam not running: the closer is not called and the update goes on");

        // only the state file lags: Steam is closed for that step too
        var rootAcf = SteamInstall(work, "closeAcf", B, LaptopAcf(), out var acfAcf);
        InstallRecord.WriteHeader(rootAcf, 570, new InstallHeader { ManifestId = "mB", ClientVersion = 7007, BuildId = 27133699, State = "clean" });
        steamUp = true; calls = 0; result = () => new SteamCloseOutcome { Result = SteamCloseResult.Closed };
        r = await h.Go(fake, rootAcf);
        Check(r.Ok && calls == 1 && L1.GetString(Bytes(acfAcf)).Contains("\"buildid\"\t\t\"27133699\""), "run: only Steam's state file lags: Steam is closed for that step (" + r.Outcome + " " + r.Message + ")");

        // a non-Steam install never involves Steam
        var rootPlain = NewInstall(work, "closePlain", A);
        steamUp = true; calls = 0;
        r = await h.Go(fake, rootPlain);
        Check(r.Ok && calls == 0, "run: an install that is not Steam's never asks Steam to close");
        h.EnsureClosed = null; h.SteamRunning = () => false;
    }

    private static string? FindFixtures()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            var c = Path.Combine(dir, "SKYNET server", "Assets", "UpdateFixtures");
            if (File.Exists(Path.Combine(c, "appmanifest_570_outer.acf"))) return c;
            dir = Path.GetDirectoryName(dir.TrimEnd('\\'));
        }
        return null;
    }

    // ---------- backups of replaced files on another drive
    private static async Task CrossDriveChecks(string work, Fake fake, Harness h)
    {
        ApplyResult r;
        var A = VerA(); var B = VerB();
        Serve(fake, B, 7007, "mB", 27133699);
        fake.SteamInfo = null;
        // a folder on another drive when this machine has one besides the work folder's; otherwise a sibling folder (the copy-and-move logic is the same)
        var workDrive = Path.GetPathRoot(Path.GetFullPath(work)) ?? "";
        var altBase = Path.Combine(work, "alt");
        var real = false;
        try
        {
            var c = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "skynet-s3b-alt-" + System.Diagnostics.Process.GetCurrentProcess().Id);
            if (!string.Equals(Path.GetPathRoot(c), workDrive, StringComparison.OrdinalIgnoreCase)) { altBase = c; real = true; }
        }
        catch (Exception) { }
        Directory.CreateDirectory(altBase);
        var slack = DiskSpace.PerFileSlack;
        DiskSpace.PerFileSlack = 1024 * 1024;
        try
        {
            var probe = NewInstall(work, "xprobe", A);
            Check(ClientManifest.TryParse(ManifestOf(B, 7007, "mB"), out var man, out _) && man != null, "cross: the fixture manifest parses");
            var plan = UpdatePlanner.PlanByHash(man!, probe, (a, b) => { }, default)!;
            var req = DiskSpace.Required(plan, 0, 1024 * 1024); var crossNeed = DiskSpace.RequiredCross(plan, 0, 1024 * 1024);
            var ranked = new UpdatePlan();
            ranked.ChangedList.Add(new PlannedFile(new ManifestFile("a.bin", 10, new byte[0]), 0));
            ranked.ChangedList.Add(new PlannedFile(new ManifestFile("b.bin", 5, new byte[0]), 100));
            ranked.ChangedList.Add(new PlannedFile(new ManifestFile("game/dota/steam.inf", 1, new byte[0]), 1));
            Check(DiskSpace.RequiredCross(ranked, 0, 1) == 15 + 1 && DiskSpace.InApplyOrder(ranked.ChangedList).Last().File.Path == "game/dota/steam.inf", "cross: the need is the largest prefix of growth plus the file being staged, in apply order (15, not total growth + biggest = 10), steam.inf last");
            Check(crossNeed < req && DiskSpace.LargestLocal(plan) > 0, "cross: growth + biggest file + margin is below growth + twice the biggest + margin (" + crossNeed + " < " + req + ")");
            long FreeAt(string path, long game) => path.StartsWith(altBase, StringComparison.OrdinalIgnoreCase) ? 10L * 1024 * 1024 * 1024 : game;

            // room for the cautious figure: the backups stay beside the game
            var rootN = NewInstall(work, "xnormal", A);
            var ops = new TestOps { FreeByPath = pth => FreeAt(pth, req + 1024) };
            h.Ops = ops; h.Alt = (root, need) => throw new InvalidOperationException("the other drive must not be asked");
            r = await h.Go(fake, rootN);
            Check(r.Ok && ops.Copies == 0 && TreeIs(rootN, B), "cross: with room for the cautious figure nothing is copied to another drive");

            // not for the cautious figure but for growth + biggest: the backups go to the other drive
            var rootX = NewInstall(work, "xcross", A);
            ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed + 1024) };
            var used = Path.Combine(altBase, "bk");
            h.Ops = ops; h.Alt = (root, need) => { Directory.CreateDirectory(used); return used; };
            r = await h.Go(fake, rootX);
            Check(r.Ok && TreeIs(rootX, B) && ops.Copies > 0, "cross: it updates with the backups on the other drive (" + ops.Copies + " copies" + (real ? ", a different volume" : ", same volume in this run") + "): " + r.Outcome + " " + r.Message);
            Check(!Directory.Exists(used) || Directory.GetFiles(used).Length == 0, "cross: no backup file is left on the other drive");

            // a file that reads back wrong is restored from the other drive, byte for byte
            var rootR = NewInstall(work, "xrollback", A);
            ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed + 1024), CorruptAfterReplace = true };
            h.Ops = ops;
            r = await h.Go(fake, rootR);
            var firstChanged = B.Where(e => e.Path != "game/dota/steam.inf" && A.Any(x => x.Path == e.Path) && !A.Any(a => a.Path == e.Path && a.Data.SequenceEqual(e.Data))).Select(e => e.Path).OrderBy(x => x, StringComparer.Ordinal).First();
            var orig = A.First(a => a.Path == firstChanged);
            Check(r.Outcome == ApplyOutcome.Failed && !r.NeedsRepair && r.Message.Contains("put back") && Is(rootR, orig) && ops.Copies > 0, "cross rollback: a file that does not read back right is restored from the backup on the other drive, identical to the original (" + firstChanged + ")");
            h.Ops = new TestOps { Free = Plenty };
            Check((await h.Go(fake, rootR)).Ok, "cross rollback: the next run finishes");

            // below growth + biggest, or no other drive: refused up front
            var rootT = NewInstall(work, "xtight", A); var snapT = Snapshot(rootT);
            h.Ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed - 4096) }; h.Alt = (root, need) => used;
            r = await h.Go(fake, rootT);
            Check(r.Outcome == ApplyOutcome.NotEnoughSpace && Snapshot(rootT) == snapT, "cross: below growth + biggest file the update is refused up front, nothing touched");
            h.Ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed + 1024) }; h.Alt = (root, need) => null;
            r = await h.Go(fake, rootT);
            Check(r.Outcome == ApplyOutcome.NotEnoughSpace && Snapshot(rootT) == snapT, "cross: no other drive with room means the same refusal");
            Check(AltBackup.Find(rootT, 1024, new TestOps { Free = Plenty }, new[] { Path.Combine(work, "samedrive") }) == null, "cross: a candidate on the game's own drive is never chosen");
            // the folders made for the other drive go away with the backups (and the drive-root one too)
            var tmpTop = Path.Combine(altBase, "SKYNET-update-tmp");
            var nested = Path.Combine(tmpTop, "skynet-update-backup", "abcd1234");
            var rootEmpty = NewInstall(work, "xclean", A);
            h.Ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed + 1024) }; h.Alt = (root, need) => { Directory.CreateDirectory(nested); return nested; };
            r = await h.Go(fake, rootEmpty);
            Check(r.Ok && !Directory.Exists(tmpTop), "cross: after the run no empty skynet-update-backup or SKYNET-update-tmp folder is left on the other drive");
            var rootEmpty2 = NewInstall(work, "xclean2", A);
            h.Ops = new TestOps { FreeByPath = pth => FreeAt(pth, crossNeed + 1024), CorruptAfterReplace = true };
            r = await h.Go(fake, rootEmpty2);
            Check(r.Outcome == ApplyOutcome.Failed && !Directory.Exists(tmpTop), "cross: and also after a rollback");
            if (real) Check(AltBackup.Find(rootT, 1024, new TestOps { Free = Plenty }, new[] { altBase }) is { } f && f.StartsWith(altBase, StringComparison.OrdinalIgnoreCase) && Directory.Exists(f), "cross: a folder on another drive is chosen and created");
        }
        finally
        {
            DiskSpace.PerFileSlack = slack;
            h.Alt = null; h.Ops = new TestOps { Free = Plenty };
            if (real) { try { Directory.Delete(altBase, true); } catch (Exception) { } }
        }
    }
}
