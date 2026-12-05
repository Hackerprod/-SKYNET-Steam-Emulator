using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using SKYNET.Content;
using SKYNET_server.Models;
using SKYNET_server.Services.Workshop;

namespace SKYNET_server.Services.Updates;

/// <summary>
/// `--verify-client-updates`: the content index and its client API on generated fixture folders in a temporary directory (never a real
/// game folder): chunking, manifest round trip and id, path and exclusion rules, incremental indexing, the HTTP API (auth, Range,
/// traversal, manifest changes, refreshing during an update, concurrency) through a real loopback server.
/// </summary>
public static partial class ContentSelfCheck
{
    private const long Mib = 1024 * 1024;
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
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, "skynet-verify-content-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            RunPathRules(Check);
            RunExclusions(Check);
            RunHasher(Check);
            RunManifest(work, Check);
            RunIndexer(work, Check);
            RunSteamState(work, Check);
            RunApi(work, Check);
        }
        catch (Exception ex)
        {
            Check(false, "self-check crashed: " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }

        write(failures == 0 ? "Client updates self-check: PASS" : $"Client updates self-check: FAIL ({failures})");
        return failures == 0;
    }

    private static byte[] Random(int seed, long length)
    {
        var bytes = new byte[length];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static void Put(string root, string rel, byte[] content)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    // ---- path rules ----------------------------------------------------------------------------------

    private static void RunPathRules(Action<bool, string> check)
    {
        var valid = new[] { "a", "a/b.txt", "game/dota/pak01_000.vpk", "a b/c d.txt", "ünï/ç.txt", ".hidden", "a..b/c", "x/y/z/w.v", "A/B" };
        check(valid.All(ContentPathRules.IsValidRelative), "paths: ordinary relative paths (spaces, dots inside names, non-ASCII) are valid");
        var invalid = new[]
        {
            "", "/a", "a/", "a//b", "../a", "a/../b", "./a", "a/./b", "a\\b", "C:/x", "a:b", "a/b:stream", "con", "CON.txt", "a/nul.txt", "aux", "COM1", "lpt9.log", "a.", "a /b", "a/b ",
            "a/b.", "x/\u0001y", "a/b?c", "a*b", "a<b", "a\"b", "a|b", "\\\\?\\C:\\x", "//server/share", new string('a', 256), "a/" + new string('b', 2000), "a/..", "a\0b", "CONIN$", "clock$/x"
        };
        var accepted = invalid.Where(ContentPathRules.IsValidRelative).ToList();
        check(accepted.Count == 0, "paths: " + invalid.Length + " hostile names (empty, absolute, .., drive, stream, device, trailing dot or space, control, too long) are refused" + (accepted.Count > 0 ? " (accepted: " + string.Join("|", accepted) + ")" : string.Empty));

        var root = Path.Combine(Path.GetTempPath(), "skynet-root-probe");
        check(ContentPathRules.TryResolve(root, "a/b.txt", out var full) && full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
              && !ContentPathRules.TryResolve(root, "..", out _) && !ContentPathRules.TryResolve(root, "a/../../b", out _) && !ContentPathRules.TryResolve(root, "C:\\Windows\\win.ini", out _)
              && !ContentPathRules.TryResolve(root, "", out _), "paths: TryResolve stays under the root and refuses .., absolute and empty");

        var parts = new[] { "a", "b", "..", ".", "/", "\\", ":", "%2e%2e", "\0", " ", "con", "*", "x.", "ok" };
        var random = new System.Random(7);
        var leaks = 0;
        var sample = string.Empty;
        for (var i = 0; i < 2000; i++)
        {
            var count = random.Next(1, 9);
            var text = string.Concat(Enumerable.Range(0, count).Select(_ => parts[random.Next(parts.Length)] + (random.Next(3) == 0 ? "/" : string.Empty)));
            var segments = text.Split('/');
            var bad = text.Contains('\\') || text.Contains(':') || text.Contains('\0') || text.Contains('*') || segments.Any(s => s.Length == 0 || s == ".." || s == "." || s.EndsWith('.') || s.EndsWith(' ') || s.Equals("con", StringComparison.OrdinalIgnoreCase));
            if (bad && ContentPathRules.IsValidRelative(text)) { leaks++; sample = "valid:" + text; }
            if (ContentPathRules.TryResolve(root, text, out var resolved)
                && (!resolved.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || resolved.Split(Path.DirectorySeparatorChar).Any(s => s == "..")))
            {
                leaks++;
                sample = "resolved:" + text + " -> " + resolved;
            }
        }

        check(leaks == 0, "paths: 2000 random hostile combinations never pass the rules nor resolve outside the root" + (leaks > 0 ? " (" + sample + ")" : string.Empty));
    }

    // ---- exclusions ----------------------------------------------------------------------------------

    private static void RunExclusions(Action<bool, string> check)
    {
        var excluded = new[]
        {
            "steamapps/appmanifest_570.acf", "steamapps/workshop/content/570/1/x.vpk", "game/dota/steamapps/x", "SKYNET/steam_api.ini", "game/bin/win64/SKYNET/steam_api.ini", "game/bin/win64/SKYNET/steam_api.log",
            "game/bin/win64/SKYNET_hook.dll", "game/bin/win64/skynet.dll", "game/dota/scripts/vscripts/skynet_ws/a.lua", "game/dota/scripts/vscripts/SKYNET_WS/a/b.lua", "game/dota_addons/foo/addon.txt",
            "dota_addons/x", ".skynet-update/journal.json", ".skynet-update/staging/0.part", "game/dota/logs/console.log", "game/dota/console.log", "game/dota/crash.dmp",
            "game/dota/cfg/user_convars_1.vcfg", "game/dota/cfg/config.cfg", "game/dota/cfg/autoexec.cfg", "game/dota/cfg/machine_convars.vcfg", "game/dota/cfg/video.txt", "game/dota/cfg/anything.vcfg",
            "game/dota/addons/x.txt", "game/dota/addons/sub/y.vpk", "game/dota/replays/1.dem", "game/dota/screenshots/a.jpg", "game/dota/save/x", "game/dota/shadercache/a.bin", "game/dota/foo.tmp", "game/dota/x.part", "steam_api.ini", "game/bin/win64/steam_api.ini", "SKYNET.txt"
        };
        var included = new[]
        {
            "game/dota/pak01_000.vpk", "game/bin/win64/dota2.exe", "game/bin/win64/steam_api64.dll", "game/bin/win64/engine2.dll", "game/dota/steam.inf", "game/dota/cfg/server.cfg", "game/dota/cfg/gameinfo.txt",
            "game/dota/scripts/vscripts/ai.lua", "game/dota/scripts/vscripts/bots/bot_x.lua", "game/dota/maps/dota.vpk", "game/core/pak01_dir.vpk", "game/dota/resource/localization/dota_english.txt",
            "skynetwork/readme.txt", "game/dota/skynet_readme.txt", "game/dota/cfg/user.txt", "game/dota/cfg/configs/x", "game/dota/logsnot/x.txt", "game/dota/saved/a", "game/dota/replay_viewer/a",
            "game/dota/panorama/videos/events/a.webm", "steamapps_extra/x", "a/b/c.txt", "game/dota/panorama/layout/x.xml", "dota_addons_x/y", "game/dota/pak01_446.vpk"
        };
        var wrongExcluded = excluded.Where(p => !ContentExclusions.IsExcluded(p)).ToList();
        var wrongIncluded = included.Where(ContentExclusions.IsExcluded).ToList();
        check(wrongExcluded.Count == 0 && wrongIncluded.Count == 0,
            $"exclusions: a table of {excluded.Length + included.Length} paths (user cfg, skynet_ws, dota_addons, steamapps, logs, SKYNET folder and shadow files, staging) is classified as expected"
            + (wrongExcluded.Count + wrongIncluded.Count > 0 ? " (wrong: " + string.Join("|", wrongExcluded.Concat(wrongIncluded)) + ")" : string.Empty));
        check(ContentExclusions.IsExcludedFolder("game/dota_addons") && ContentExclusions.IsExcludedFolder("x/skynet_ws/y") && !ContentExclusions.IsExcludedFolder("game/dota") && !ContentExclusions.IsExcludedFolder(string.Empty),
            "exclusions: whole folders are pruned from the walk");
    }

    // ---- hasher --------------------------------------------------------------------------------------

    private static void RunHasher(Action<bool, string> check)
    {
        var ok = true;
        foreach (var size in new long[] { 0, 1, Mib - 1, Mib, Mib + 1, 5 * Mib + 7 })
        {
            var data = Random((int)size + 1, size);
            using var stream = new MemoryStream(data);
            var chunks = ContentHasher.HashChunks(stream, size, null!, null!);
            var expectedCount = (int)((size + Mib - 1) / Mib);
            if (chunks.Length != expectedCount * 32 || ContentHasher.ChunkCount(size) != expectedCount) ok = false;
            for (var i = 0; i < expectedCount && ok; i++)
            {
                var length = (int)Math.Min(Mib, size - i * Mib);
                var expected = SHA256.HashData(data.AsSpan((int)(i * Mib), length));
                if (!chunks.AsSpan(i * 32, 32).SequenceEqual(expected)) ok = false;
            }

            if (!ContentHasher.FileHash(chunks).AsSpan().SequenceEqual(SHA256.HashData(chunks))) ok = false;
        }

        check(ok, "hasher: sizes 0, 1, 1 MiB - 1, 1 MiB, 1 MiB + 1 and 5 MiB + 7 give the right chunk count, a short last chunk and SHA-256 per chunk");
        var threw = false;
        try { ContentHasher.HashChunks(new MemoryStream(new byte[100]), 99, null!, null!); } catch (InvalidDataException) { threw = true; }
        var shortThrew = false;
        try { ContentHasher.HashChunks(new MemoryStream(new byte[100]), 101, null!, null!); } catch (InvalidDataException) { shortThrew = true; }
        check(threw && shortThrew, "hasher: a file that is longer or shorter than the size it was announced with is reported as changed");
    }

    // ---- manifest ------------------------------------------------------------------------------------

    private static ContentManifest Make(params (string Path, byte[] Data)[] files) =>
        new(570, "100", 7007, "Dec 03 2026", new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc),
            files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new ContentFile(f.Path, f.Data.Length, 1000, 0, ContentHasher.HashChunks(new MemoryStream(f.Data), f.Data.Length, null!, null!))).ToList());

    private static void RunManifest(string work, Action<bool, string> check)
    {
        var a = Make(("a/x.bin", Random(1, 3 * Mib + 5)), ("b.txt", Random(2, 10)), ("empty", Array.Empty<byte>()));
        var gzip = a.ToGzip();
        var parsed = ContentManifest.TryParseGzip(gzip, 1L << 30, out var back, out _) && back != null && back.ManifestId == a.ManifestId && back.Files.Count == 3
                     && back.Files.Zip(a.Files).All(p => p.First.Path == p.Second.Path && p.First.Size == p.Second.Size && p.First.Chunks.SequenceEqual(p.Second.Chunks) && p.First.MtimeTicks == p.Second.MtimeTicks)
                     && back.TotalBytes == a.TotalBytes && back.BuildId == "100" && back.ClientVersion == 7007;
        check(parsed && a.ManifestId.Length == 16, "manifest: gzip round trip keeps paths, sizes, mtimes, chunk hashes and the 16-hex id");

        var sameButMtime = new ContentManifest(570, "999", 1, "x", DateTime.UtcNow, a.Files.Select(f => new ContentFile(f.Path, f.Size, f.MtimeTicks + 12345, f.Flags, f.Chunks)).ToList());
        check(sameButMtime.ManifestId == a.ManifestId, "manifest: the id ignores mtime, build, version and index time (re-indexing unchanged content gives the same id)");
        var flipped = a.Files.Select(f => f.Path == "b.txt" ? new ContentFile(f.Path, f.Size, f.MtimeTicks, f.Flags, ContentHasher.HashChunks(new MemoryStream(Random(3, 10)), 10, null!, null!)) : f).ToList();
        check(new ContentManifest(570, "100", 7007, "x", DateTime.UtcNow, flipped).ManifestId != a.ManifestId, "manifest: different content (same sizes) changes the id");
        check(new ContentManifest(570, "100", 7007, "x", DateTime.UtcNow, a.Files.Select(f => new ContentFile(f.Path, f.Size, f.MtimeTicks, f.Path == "b.txt" ? 1 : 0, f.Chunks)).ToList()).ManifestId != a.ManifestId,
            "manifest: the executable flag is part of the id");

        var json = Encoding.UTF8.GetString(a.ToJson());
        ContentManifest? junk;
        var rejects = new[]
        {
            json.Replace("\"p\":\"b.txt\"", "\"p\":\"../b.txt\""),
            json.Replace("\"p\":\"b.txt\"", "\"p\":\"C:/b.txt\""),
            json.Replace("\"p\":\"empty\"", "\"p\":\"B.TXT\""),
            json.Replace("\"manifestId\":\"" + a.ManifestId + "\"", "\"manifestId\":\"0000000000000000\""),
            json.Replace("\"v\":1", "\"v\":2"),
            json.Replace("\"c\":\"\"", "\"c\":\"AAAA\""),
            json.Substring(0, json.Length / 2)
        };
        var firstHash = a.Files[0].HashHex;
        var tampered = json.Replace(firstHash, (firstHash[0] == '0' ? "1" : "0") + firstHash.Substring(1));
        check(rejects.All(r => !ContentManifest.TryParse(Encoding.UTF8.GetBytes(r), out junk, out _)) && !ContentManifest.TryParse(Encoding.UTF8.GetBytes(tampered), out junk, out _)
              && !ContentManifest.TryParseGzip(new byte[] { 1, 2, 3 }, 1 << 20, out junk, out _) && !ContentManifest.TryParseGzip(gzip, 100, out junk, out _),
            "manifest: a path with .., an absolute path, a path that repeats another ignoring case, a wrong id, a wrong version, a bad chunk list, a tampered hash, truncation, bad gzip and an oversize body are all refused");
    }

    // ---- indexer -------------------------------------------------------------------------------------

    private static (string Build, uint Version, string Date) Version() => ("100", 7007, "Dec 03 2026");

    private static ContentIndexer.Result Index(string root, ContentManifest? previous, Func<bool>? cancelled = null) =>
        ContentIndexer.Run(570, root, previous, Version, _ => { }, cancelled ?? (() => false));

    private static bool Cmd(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            if (!process.WaitForExit(15000)) { try { process.Kill(); } catch (InvalidOperationException) { } return false; }
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static void RunIndexer(string work, Action<bool, string> check)
    {
        var root = Path.Combine(work, "tree");
        Put(root, "game/dota/pak01_000.vpk", Random(11, Mib + 5));
        Put(root, "game/dota/sub/b.bin", Random(12, 100));
        Put(root, "game/dota/sub/deep/c.txt", Random(13, 7));
        Put(root, "empty.dat", Array.Empty<byte>());
        Put(root, "game/bin/win64/dota2.exe", Random(14, 50));
        foreach (var excluded in new[] { "game/dota/logs/x.log", "game/dota/cfg/user_a.cfg", "game/dota/scripts/vscripts/skynet_ws/w.lua", "steamapps/appmanifest_570.acf", "game/bin/win64/SKYNET/steam_api.ini", ".skynet-update/j.json", "game/dota_addons/a/b.txt" })
        {
            Put(root, excluded, Random(15, 20));
        }

        var first = Index(root, null);
        var paths = first.Manifest.Files.Select(f => f.Path).ToList();
        check(first.Hashed == 5 && first.Reused == 0 && first.BytesHashed == Mib + 5 + 100 + 7 + 50 && paths.SequenceEqual(paths.OrderBy(p => p, StringComparer.Ordinal)),
            "index: the first run reads every included file once, in ordinal order");
        check(paths.Count == 5 && paths.All(p => !ContentExclusions.IsExcluded(p)), "index: user cfg, skynet_ws, dota_addons, steamapps, logs, the SKYNET folder and the staging folder never enter the manifest");
        check(first.Manifest.Files.Single(f => f.Path == "game/bin/win64/dota2.exe").Flags == 1 && first.Manifest.Files.Single(f => f.Path == "empty.dat").Chunks.Length == 0, "index: an exe is flagged and an empty file has no chunks");

        var second = Index(root, first.Manifest);
        check(second.Hashed == 0 && second.Reused == 5 && second.BytesHashed == 0 && second.Manifest.ManifestId == first.Manifest.ManifestId, "index: an unchanged tree reads 0 bytes and keeps the same id");

        var small = Path.Combine(root, "game", "dota", "sub", "b.bin");
        File.AppendAllText(small, "more");
        var third = Index(root, second.Manifest);
        check(third.Hashed == 1 && third.Reused == 4 && third.BytesHashed == 104 && third.Manifest.ManifestId != second.Manifest.ManifestId, "index: a grown file is the only one read again and the id changes");

        var big = Path.Combine(root, "game", "dota", "pak01_000.vpk");
        File.SetLastWriteTimeUtc(big, File.GetLastWriteTimeUtc(big).AddSeconds(30));
        var fourth = Index(root, third.Manifest);
        check(fourth.Hashed == 1 && fourth.BytesHashed == Mib + 5 && fourth.Manifest.ManifestId == third.Manifest.ManifestId, "index: a touched file (new mtime, same content) is read again but the id stays");

        var deep = Path.Combine(root, "game", "dota", "sub", "deep", "c.txt");
        var stamp = File.GetLastWriteTimeUtc(deep);
        File.WriteAllBytes(deep, Random(99, 7));
        File.SetLastWriteTimeUtc(deep, stamp);
        var sameStamp = Index(root, fourth.Manifest);
        check(sameStamp.Hashed == 0 && sameStamp.Manifest.ManifestId == fourth.Manifest.ManifestId, "index: same size and same mtime with other bytes is NOT noticed (the cache trusts size and mtime; an index with no previous manifest starts clean)");
        var fresh = Index(root, null);
        check(fresh.Manifest.ManifestId != fourth.Manifest.ManifestId, "index: starting without a previous manifest does see it");

        File.Delete(deep);
        Put(root, "game/dota/new.bin", Random(21, 2 * Mib));
        var fifth = Index(root, fresh.Manifest);
        check(fifth.Hashed == 1 && fifth.Manifest.Files.All(f => f.Path != "game/dota/sub/deep/c.txt") && fifth.Manifest.Files.Any(f => f.Path == "game/dota/new.bin"), "index: a deleted file leaves the manifest and a new file is read");

        var polls = 0;
        var cancelled = false;
        try { Index(root, null, () => ++polls > 3); } catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "index: cancelling stops the run");

        // a file that changes while it is read: one-file tree, so the polls are predictable (walk 1, file loop 1, then 3 chunks per attempt)
        var root2 = Path.Combine(work, "tree2");
        var live = Path.Combine(root2, "live.bin");
        (bool Ok, string Message) Churn(int[] touchAt)
        {
            Put(root2, "live.bin", Random(31, 3 * Mib - 100));
            var calls = 0;
            try
            {
                var result = Index(root2, null, () =>
                {
                    if (touchAt.Contains(++calls)) File.AppendAllText(live, "x");
                    return false;
                });
                return (result.Manifest.Files.Count == 1 && result.Manifest.Files[0].Size == new FileInfo(live).Length, string.Empty);
            }
            catch (ContentIndexException ex) { return (false, ex.Message); }
        }

        var forever = Churn(new[] { 4, 7, 10, 13 });
        check(!forever.Ok && forever.Message.Contains("changing", StringComparison.Ordinal) && forever.Message.Contains("live.bin", StringComparison.Ordinal) && !forever.Message.Contains(work, StringComparison.OrdinalIgnoreCase),
            "index: a file that changes during all four reads fails the index with a clear message naming it (relative name), and nothing half-read is kept");
        check(Churn(new[] { 4, 7, 10 }).Ok, "index: a file that changed during three reads is read a fourth time and indexed with its final size and hash");
        check(Churn(new[] { 4 }).Ok, "index: a file that changed once while it was read is read again and indexed");

        // reparse points and unsafe names
        var outside = Path.Combine(work, "outside");
        Put(outside, "secret.txt", Random(41, 9));
        var junction = Path.Combine(root, "game", "link");
        if (Cmd($"mklink /J \"{junction}\" \"{outside}\""))
        {
            var withLink = Index(root, null);
            check(withLink.Manifest.Files.All(f => !f.Path.Contains("secret") && !f.Path.StartsWith("game/link", StringComparison.Ordinal)) && withLink.SkippedUnsafe >= 1, "index: a junction is never followed and is counted as skipped");
            Directory.Delete(junction);
        }
        else
        {
            check(true, "index: junction check skipped (mklink not available here)");
        }

        var trailing = @"\\?\" + Path.Combine(root, "game", "dota", "trail.");
        var created = false;
        try { File.WriteAllText(trailing, "x"); created = true; } catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException) { /* skipped below */ }
        if (created)
        {
            var unsafeRun = Index(root, null);
            check(unsafeRun.SkippedUnsafe >= 1 && unsafeRun.Manifest.Files.All(f => !f.Path.EndsWith('.')), "index: a name the path rules refuse (trailing dot) is skipped, not published");
            try { File.Delete(trailing); } catch (IOException) { /* scratch */ }
        }
        else
        {
            check(true, "index: unsafe-name check skipped (the file system refused to create it)");
        }
    }

    // ---- API ----------------------------------------------------------------------------------------

    private sealed class RigProbe : IGameProcessProbe
    {
        private readonly GameUpdateSelfCheck.Rig _rig;
        public RigProbe(GameUpdateSelfCheck.Rig rig) => _rig = rig;
        public GameProcessScan Scan(string installRoot, string exeRelativePath) => _rig.Scan;
        public GameProcessScan ScanProcess(string exePath) => _rig.SteamCmdScan;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr inBuffer, uint inSize, IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    private static bool MakeSparse(FileStream stream) => DeviceIoControl(stream.SafeFileHandle, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

    // Steam's state of the served build: published only when the server's copy is complete and is exactly that build
    private static void RunSteamState(string work, Action<bool, string> check)
    {
        var inner = File.ReadAllText(GameUpdateSelfCheck.FixturePath("appmanifest_570_inner.acf"));
        var outer = File.ReadAllText(GameUpdateSelfCheck.FixturePath("appmanifest_570_outer.acf"));
        var a = ContentSteamState.Parse(inner, 27105673UL);
        var b = ContentSteamState.Parse(outer, 27133699UL);
        check(a != null && a.Depots.Count == 9 && a.SizeOnDisk == 5036119865L + 2106956849L + 2112748702L + 2117066348L + 2182603599L + 62982302727L + 135713376L + 689397544L && a.TargetBuildId == 0 && a.StateFlags == 4,
            "steam state: steamcmd's file gives its build, nine depots, the size as their sum, and Steam's resting target of 0");
        check(b != null && b.SizeOnDisk == 81311737303L && b.Depots.Any(d => d.Id == "373301" && d.Manifest == "2413546771360826515" && d.Size == 5583452303L), "steam state: the library file gives the same shape (SizeOnDisk is the sum of the depot sizes)");
        check(ContentSteamState.Parse(inner, 27133699UL) == null && ContentSteamState.Parse(outer, 27105673UL) == null, "steam state: a file of another build than the served one is not published");
        check(ContentSteamState.Parse(inner.Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"1062\""), 27105673UL) == null
              && ContentSteamState.Parse(inner.Replace("\"UpdateResult\"\t\t\"0\"", "\"UpdateResult\"\t\t\"4\""), 27105673UL) == null, "steam state: an update in progress (StateFlags 1062, UpdateResult 4) is not published");
        check(ContentSteamState.Parse(inner.Replace("\"InstalledDepots\"", "\"Nothing\""), 27105673UL) == null, "steam state: no installed depots is not published");
        var hostile = new[]
        {
            inner.Replace("\"3281666953747398678\"", "\"12\\\"34\""), inner.Replace("\"3281666953747398678\"", "\"-5\""), inner.Replace("\"3281666953747398678\"", "\"99999999999999999999999\""),
            inner.Replace("\"5036119865\"", "\"-1\""), inner.Replace("\"5036119865\"", "\"1e9\""), inner.Replace("\"373301\"", "\"37 3301\""), inner.Replace("\"373301\"", "\"abc\""),
            inner.Replace("\"5036119865\"", "\"{}\"")
        };
        check(hostile.All(h => ContentSteamState.Parse(h, 27105673UL) == null), "steam state: " + hostile.Length + " hostile depot values (quote, sign, overflow, exponent, brace, non-decimal id) make the whole state unpublished");
        var many = inner.Replace("\t\"InstalledDepots\"\n\t{", "\t\"InstalledDepots\"\n\t{" + string.Concat(Enumerable.Range(1, 70).Select(i => "\n\t\t\"" + (900000 + i) + "\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"1\"\n\t\t\t\"size\"\t\t\"1\"\n\t\t}")));
        check(many.Length > inner.Length && ContentSteamState.Parse(many, 27105673UL) == null, "steam state: more depots than the limit is not published");
        check(ContentSteamState.Parse(inner.Replace("\"5036119865\"", "\"1125899906842625\""), 27105673UL) == null
              && ContentSteamState.Parse(inner.Replace("\"5036119865\"", "\"562949953421313\"").Replace("\"2106956849\"", "\"562949953421313\""), 27105673UL) == null
              && ContentSteamState.Parse(inner.Replace("\"5036119865\"", "\"999999999999999999\""), 27105673UL) == null, "steam state: a depot over 2^50 bytes, or sizes whose sum passes it, are not published");
        var dir = Path.Combine(work, "steamstate"); Directory.CreateDirectory(dir);
        var fi = Path.Combine(dir, "inner.acf"); var fo = Path.Combine(dir, "outer.acf");
        File.WriteAllText(fi, inner); File.WriteAllText(fo, outer);
        check(ContentSteamState.Read(new[] { fi, fo }, "27133699")?.BuildId == 27133699UL && ContentSteamState.Read(new[] { fi, fo }, "27105673")?.BuildId == 27105673UL, "steam state: the file that matches the served build is the one used, in the configured order");
        check(ContentSteamState.Read(new[] { fi, Path.Combine(dir, "none.acf"), "" }, "1") == null && ContentSteamState.Read(new[] { fi }, "x") == null && ContentSteamState.Read(new[] { fi }, "0") == null && ContentSteamState.Read(new[] { Path.Combine(dir, "none.acf") }, "27105673") == null, "steam state: a missing file, an unmatched or malformed build id give nothing");
        File.WriteAllBytes(Path.Combine(dir, "huge.acf"), new byte[2 * 1024 * 1024]);
        check(ContentSteamState.Read(new[] { Path.Combine(dir, "huge.acf") }, "27105673") == null, "steam state: a file over the size limit is ignored");
    }

    private static void RunApi(string work, Action<bool, string> check)
    {
        var rig = new GameUpdateSelfCheck.Rig(work, "content");
        var gate = new ContentGate();
        var audit = new List<string>();
        var content = new ContentService(rig.DataRoot, new ContentOptions { ProbeCache = TimeSpan.Zero }, gate, rig.Service, new RigProbe(rig), () => rig.Live,
            _ => ("100", 7007, "Dec 03 2026"), (actor, action, target, detail) => { lock (audit) audit.Add(action + "|" + detail); });
        rig.Service.ContentGate = gate;
        rig.Service.UpdateFinished = content.OnUpdateFinished;
        var root = rig.Root;

        var pak = Random(51, 5 * Mib + 7);
        Put(root, "game/dota/pak01_000.vpk", pak);
        Put(root, "game/dota/cfg/server.cfg", Random(52, 30));
        Put(root, "game/dota/cfg/user_x.cfg", Random(53, 30));
        Put(root, "game/bin/win64/SKYNET_shadow.dll", Random(54, 30));
        Put(root, "game/bin/win64/SKYNET/steam_api.ini", Random(55, 30));
        Put(root, "game/dota/scripts/vscripts/skynet_ws/x.lua", Random(56, 30));
        Put(root, "game/dota/empty.txt", Array.Empty<byte>());

        var state = (SteamApiStateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SteamApiStateService));
        void SetField(string name, object value) => typeof(SteamApiStateService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(state, value);
        var sync = new object();
        var apiState = new ApiState();
        var sessions = new Dictionary<string, ApiSession>(StringComparer.Ordinal);
        SetField("_sync", sync);
        SetField("_sessions", sessions);
        SetField("_events", new List<ApiQueuedEvent>());
        SetField("_flushSignal", new ManualResetEventSlim(false));
        SetField("_presenceTimeout", TimeSpan.FromSeconds(90));
        SetField("_sessionTimeout", TimeSpan.FromMinutes(30));
        SetField("_gameServerLeaseTimeout", TimeSpan.FromSeconds(90));
        SetField("_gameServerLeases", new Dictionary<ulong, DateTime>());
        SetField("_gameServerOwners", new Dictionary<ulong, (ulong SteamId, string ProcessRole, string ClientInstanceId)>());
        SetField("_logger", NullLogger<SteamApiStateService>.Instance);
        SetField("_state", apiState);
        SetField("_nextEventSequence", 1000L);
        void AddSession(string token, ulong steamId, uint appId, bool web = false, string role = "client")
        {
            lock (sync)
            {
                sessions[token] = new ApiSession { AccessToken = token, SteamId = steamId, WebSession = web, ProcessRole = role, AppId = appId, ExpiresAtUtc = DateTime.UtcNow.AddHours(1), LastSeenUtc = DateTime.UtcNow };
            }
        }

        AddSession("tok-a", 76561197960300001UL, 570);
        AddSession("tok-b", 76561197960300002UL, 570);
        AddSession("tok-c", 76561197960300003UL, 570);
        AddSession("tok-480", 76561197960300004UL, 480);
        AddSession("tok-999", 76561197960300005UL, 999);
        AddSession("tok-web", 76561197960300006UL, 570, web: true);
        AddSession("tok-rate", 76561197960300007UL, 570);
        AddSession("tok-launcher", 76561197960300008UL, 0, role: "launcher");
        AddSession("tok-dedicated", 76561197960300009UL, 570, role: "dedicated");

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(content);
        builder.Services.AddSingleton(rig.Service);
        builder.Services.AddSingleton(new WorkshopRateLimiter());
        var app = builder.Build();
        ContentClientApi.Map(app.MapGroup("/api"));
        app.Start();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            RunApiCore(work, check, rig, content, audit, address, root, pak);
        }
        finally
        {
            app.StopAsync().GetAwaiter().GetResult();
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
