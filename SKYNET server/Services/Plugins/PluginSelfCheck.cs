using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SKYNET_server.Persistence;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Plugins;

/// <summary>
/// `--verify-plugins`: export and import of Game Coordinator and backend module folders on temporary folders (no network, no live server):
/// the round trip of the real GC/570 and backend modules, every hostile zip the reader must refuse (nothing may change on a refusal),
/// the swap with its previous versions and rollback, a new coordinator, a disabled coordinator that stays disabled, interrupted swaps
/// repaired, a locked folder, two imports racing each other and a reader, and the copy fallback of the move.
/// </summary>
public static partial class PluginSelfCheck
{
    private static readonly AdminActor Actor = new("check", 76561197960287930UL);

    public static bool Run(Action<string> write)
    {
        var failures = 0;
        void Check(bool ok, string name)
        {
            write($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }

        var scratchBase = Environment.GetEnvironmentVariable("SKYNET_VERIFY_SCRATCH");
        var work = Path.Combine(string.IsNullOrWhiteSpace(scratchBase) ? Path.GetTempPath() : scratchBase, $"skynet-plugins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            var source = FindSourceRoot();
            if (source == null)
            {
                write("FAIL could not find the GC and Backends source folders");
                return false;
            }

            RunGc(work, source, Check);
            RunBackends(work, source, Check);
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

        write(failures == 0 ? "Plugin self-check: PASS" : $"Plugin self-check: FAIL ({failures})");
        return failures == 0;
    }

    // ---- fixtures -------------------------------------------------------------------------------------------------

    private sealed class FakeSource : IGameCoordinatorDescriptorSource
    {
        public List<string> Calls { get; } = new();
        public IReadOnlyList<GcDescriptor> Describe() => Array.Empty<GcDescriptor>();
        public GcRuntimeInfo? GetRuntimeInfo(uint appId) => null;
        public void Unload(uint appId) { lock (Calls) Calls.Add("unload " + appId); }
        public void Reload(uint appId) { lock (Calls) Calls.Add("reload " + appId); }
        public string[] Snapshot() { lock (Calls) return Calls.ToArray(); }
        public void Clear() { lock (Calls) Calls.Clear(); }
    }

    private static string? FindSourceRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "GC", "570", "gc.json")) && Directory.Exists(Path.Combine(dir.FullName, "Backends", "tbh")))
                {
                    return dir.FullName;
                }
            }
        }

        return null;
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, dir);
            if (rel.Split(Path.DirectorySeparatorChar).Contains("node_modules")) continue;
            Directory.CreateDirectory(Path.Combine(to, rel));
        }

        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, file);
            if (rel.Split(Path.DirectorySeparatorChar).Contains("node_modules")) continue;
            File.Copy(file, Path.Combine(to, rel));
        }
    }

    /// <summary>Path and content hash of every file and folder, so "nothing changed" is one string comparison.</summary>
    private static string Tree(string root)
    {
        if (!Directory.Exists(root)) return "<missing>";
        var lines = new List<string>();
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            lines.Add(File.Exists(path) ? rel + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : rel + "/");
        }

        lines.Sort(StringComparer.Ordinal);
        return string.Join('\n', lines);
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string MakeZip(string path, params (string Name, byte[] Data)[] entries) => MakeZip(path, null, entries);

    private static string MakeZip(string path, Action<ZipArchiveEntry, string>? tweak, params (string Name, byte[] Data)[] entries)
    {
        using (var stream = new FileStream(path, FileMode.Create))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                tweak?.Invoke(entry, name);
                using var sink = entry.Open();
                sink.Write(data, 0, data.Length);
            }
        }

        return path;
    }

    private static string GcJson(uint appId, int? entryVersion = null, string extra = "") =>
        "{ \"appId\": " + appId + ", \"name\": \"Sample " + appId + "\"" + (entryVersion is { } v ? ", \"entryVersion\": " + v : "") + extra + " }";

    private const string GoodMain = "export async function handle(): Promise<boolean> {\n    return true;\n}\n";

    private static (string, byte[])[] GoodGc(uint appId, string marker = "A") => new (string, byte[])[]
    {
        ($"{appId}/gc.json", Bytes(GcJson(appId))),
        ($"{appId}/main.ts", Bytes($"// {marker}\n" + GoodMain)),
        ($"{appId}/modules/Extra.ts", Bytes($"export const marker = \"{marker}\";\n")),
    };

    private static (string, byte[])[] GoodBackend(string id, string marker = "A") => new (string, byte[])[]
    {
        ($"{id}/backend.json", Bytes("{ \"id\": \"" + id + "\", \"name\": \"Sample " + marker + "\", \"enabled\": true, \"appIds\": [1], \"hosts\": [\"" + id + ".example.test\"] }")),
        ($"{id}/main.ts", Bytes($"// {marker}\nexport function handle(): void {{\n}}\n")),
        ($"{id}/fixtures/body.txt", Bytes("captured " + marker)),
    };

    private sealed class GcWorld
    {
        public string Work = string.Empty;
        public string Data = string.Empty;
        public string GcRoot = string.Empty;
        public GameCoordinatorSwitchService Switch = null!;
        public FakeSource Source = null!;
        public PluginPackager Packager = null!;
        public string Zips = string.Empty;
    }

    private static GcWorld NewGcWorld(string work, string name, PluginLimits? limits = null)
    {
        var world = new GcWorld { Work = Path.Combine(work, name) };
        world.Data = Path.Combine(world.Work, "Data");
        world.GcRoot = Path.Combine(world.Work, "GC");
        world.Zips = Path.Combine(world.Work, "zips");
        Directory.CreateDirectory(world.Data);
        Directory.CreateDirectory(world.GcRoot);
        Directory.CreateDirectory(world.Zips);
        var factory = new GcSwitchSelfCheck.TestSteamDbFactory(Path.Combine(world.Work, "steam.db"));
        using (var context = factory.CreateDbContext())
        {
            context.Database.EnsureCreated();
            DatabaseSchemaMaintenance.EnsureSteamCurrent(context);
        }

        world.Switch = new GameCoordinatorSwitchService(factory, NullLogger<GameCoordinatorSwitchService>.Instance);
        world.Source = new FakeSource();
        world.Switch.RegisterSource(world.Source);
        world.Packager = new PluginPackager(world.Data, null, limits).AddKind(new GcPluginKind(world.GcRoot, world.Switch));
        return world;
    }

    private static string StagingLeft(GcWorld w) => Path.Combine(w.Data, "Plugins", "staging");

    private static bool NoLeftovers(string root, string staging) =>
        !Directory.Exists(root) || (!Directory.GetDirectories(root, "_old-*").Any() && !Directory.GetDirectories(root, "_incoming-*").Any())
            && (!Directory.Exists(staging) || !Directory.EnumerateFileSystemEntries(staging).Any());

    // ---- Game Coordinators ----------------------------------------------------------------------------------------

    private static void RunGc(string work, string source, Action<bool, string> check)
    {
        var w = NewGcWorld(work, "gc");
        CopyTree(Path.Combine(source, "GC", "570"), Path.Combine(w.GcRoot, "570"));
        var live = Path.Combine(w.GcRoot, "570");
        var contractDll = typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location;
        Directory.CreateDirectory(Path.Combine(live, "contracts"));
        File.Copy(contractDll, Path.Combine(live, "contracts", "DotaContracts-test.dll"));
        Directory.CreateDirectory(Path.Combine(live, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(live, "node_modules", "pkg", "index.json"), "{}");
        Directory.CreateDirectory(Path.Combine(live, "Data"));
        File.WriteAllText(Path.Combine(live, "Data", "local.json"), "{}");

        // Export of the real Dota coordinator.
        var export = w.Packager.Export(PluginKind.Gc, "570");
        var names = ZipNames(export.Path);
        check(names.Contains("570/gc.json") && names.Contains("570/main.ts") && names.Any(n => n.StartsWith("570/framework/")) && names.Any(n => n.StartsWith("570/modules/")) && names.Any(n => n.StartsWith("570/generated/")) && names.Contains("570/contracts/routes.json") && names.Contains("570/runtime-globals.d.ts"),
            "export: gc.json, entry, framework, modules, generated and contracts are in the zip");
        check(names.Contains("570/contracts/DotaContracts-test.dll"), "export: the contracts DLL travels");
        check(!names.Any(n => n.Contains("node_modules") || n.Contains("/Data/") || n.Contains("/bin/") || n.Contains("/obj/") || n.Contains("/tests/")), "export: no node_modules, Data, bin, obj or tests by default");
        check(export.Skipped > 0 && !names.Any(n => n.EndsWith(".js") || n.EndsWith(".ps1")), "export: files an import would refuse (.js, .ps1) are left out and counted");

        // Import of that export over the live folder (after a local edit): replaced, previous kept, local folders stay, unload/reload around it.
        var mainPath = Path.Combine(live, "main.ts");
        var original = File.ReadAllText(mainPath);
        File.WriteAllText(mainPath, original + "\n// local edit\n");
        File.WriteAllText(Path.Combine(live, "stale.json"), "{}");
        w.Source.Clear();
        var order = new List<string>();
        w.Packager.TestHook = step => { if (step == "old-aside-done") order.AddRange(w.Source.Snapshot()); };
        var imported = w.Packager.Import(PluginKind.Gc, export.Path);
        w.Packager.TestHook = null;
        w.Packager.Discard(Path.GetDirectoryName(export.Path)!);
        check(imported.Success && imported.Code == "imported" && imported.Id == "570" && imported.Changed == 1 && imported.Removed == 2 && imported.Added == 0 && imported.Previous == 1,
            $"import: replaces the folder and reports changed 1, removed 2 (the stale file and tests/, which the zip does not carry), added 0 ({imported.Code} {imported.Detail} +{imported.Added} ~{imported.Changed} -{imported.Removed})");
        check(File.ReadAllText(mainPath) == original && !File.Exists(Path.Combine(live, "stale.json")), "import: the folder now equals the zip");
        check(order.SequenceEqual(new[] { "unload 570" }) && w.Source.Snapshot().SequenceEqual(new[] { "unload 570", "reload 570" }), "import: an enabled coordinator is unloaded before the swap and reloaded after it");
        check(File.Exists(Path.Combine(live, "node_modules", "pkg", "index.json")) && File.Exists(Path.Combine(live, "Data", "local.json")), "import: node_modules and Data stay with the live folder");
        check(NoLeftovers(w.GcRoot, StagingLeft(w)), "import: no staging or swap leftovers");

        var rolled = w.Packager.Rollback(PluginKind.Gc, "570");
        check(rolled.Success && rolled.Code == "rolledback" && File.ReadAllText(mainPath).EndsWith("// local edit\n") && File.Exists(Path.Combine(live, "stale.json")) && rolled.Previous == 1, "rollback: the previous version is back and the replaced one is now the previous one");
        check(File.Exists(Path.Combine(live, "node_modules", "pkg", "index.json")), "rollback: node_modules stay with the live folder");
        var again = w.Packager.Rollback(PluginKind.Gc, "570");
        check(again.Success && File.ReadAllText(mainPath) == original, "rollback: a rollback can itself be rolled back");

        // A new coordinator for an app that has no folder yet.
        var newZip = MakeZip(Path.Combine(w.Zips, "new.zip"), GoodGc(4242));
        w.Source.Clear();
        var created = w.Packager.Import(PluginKind.Gc, newZip);
        check(created.Success && created.Added == 3 && created.Previous == 0 && GameCoordinatorAppCatalog.IsValidAppDirectory(Path.Combine(w.GcRoot, "4242")), "new app: imported without an existing folder, nothing to roll back");
        check(w.Source.Snapshot().SequenceEqual(new[] { "unload 4242", "reload 4242" }), "new app: unload and reload are harmless around a folder that did not exist");
        check(w.Packager.Rollback(PluginKind.Gc, "4242").Code == PluginOutcome.NothingToRollBack, "new app: rollback says there is nothing to roll back");

        // A disabled coordinator stays disabled: no unload, no reload, no change of the switch.
        w.Switch.Set(4242, false, Actor, "app 4242");
        w.Source.Clear();
        var disabledImport = w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "b.zip"), GoodGc(4242, "B")));
        check(disabledImport.Success && !w.Switch.IsEnabled(4242) && w.Source.Snapshot().Length == 0 && File.ReadAllText(Path.Combine(w.GcRoot, "4242", "main.ts")).StartsWith("// B"), "disabled: the import replaces the files, the coordinator stays disabled, nothing is unloaded or reloaded");
        check(w.Packager.Rollback(PluginKind.Gc, "4242").Success && !w.Switch.IsEnabled(4242), "disabled: a rollback keeps it disabled too");
        w.Switch.Set(4242, true, Actor, "app 4242");

        // Previous versions are bounded and the live folder is never one of them.
        for (var i = 0; i < 6; i++)
        {
            w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, $"v{i}.zip"), GoodGc(4242, "V" + i)));
        }

        var slots = Path.Combine(w.Data, "Plugins", "previous", "gc-4242");
        check(w.Packager.PreviousCount(PluginKind.Gc, "4242") == 3 && Directory.GetDirectories(slots).Length == 3 && File.ReadAllText(Path.Combine(w.GcRoot, "4242", "main.ts")).StartsWith("// V5"), "previous: only the newest 3 are kept and the live folder is untouched");

        RunHostile(w, check);
        RunCrashes(work, check);
        RunLocksAndRaces(work, check);
        RunCopyFallback(work, check);
        RunRealSources(work, source, check);
    }

    private static void RunHostile(GcWorld w, Action<bool, string> check)
    {
        var good = GoodGc(4300);
        var before = Tree(w.GcRoot);
        var staging = StagingLeft(w);
        void Refuses(string name, string zip, string? mention = null)
        {
            var result = w.Packager.Import(PluginKind.Gc, zip);
            var same = Tree(w.GcRoot) == before && NoLeftovers(w.GcRoot, staging);
            check(!result.Success && result.Code == PluginOutcome.Refused && same && (mention == null || result.Detail.Contains(mention, StringComparison.OrdinalIgnoreCase)),
                $"hostile: {name} is refused and nothing changes ({result.Code}: {result.Detail})");
        }

        string Z(string file, params (string, byte[])[] entries) => MakeZip(Path.Combine(w.Zips, file + ".zip"), entries);
        (string, byte[])[] With(params (string, byte[])[] extra) => good.Concat(extra).ToArray();

        Refuses("zip-slip", Z("slip", With(("../evil.ts", Bytes("x")))));
        Refuses("zip-slip inside the folder", Z("slip2", With(("4300/../../evil.ts", Bytes("x")))));
        Refuses("rooted path", Z("root", With(("/evil.ts", Bytes("x")))));
        Refuses("drive path", Z("drive", With(("C:/evil.ts", Bytes("x")))));
        Refuses("backslash name", Z("back", With(("4300\\evil.ts", Bytes("x")))));
        Refuses("alternate data stream", Z("ads", With(("4300/main.ts:stream", Bytes("x")))));
        Refuses("NUL in a name", Z("nul", With(("4300/ev\0il.ts", Bytes("x")))));
        Refuses("device name", Z("dev", With(("4300/con.ts", Bytes("x")))));
        Refuses("case duplicate", Z("dup", With(("4300/MAIN.ts", Bytes("x")))), "duplicate");
        Refuses("hidden folder", Z("hidden", With(("4300/.git/config.json", Bytes("{}")))));
        Refuses("reserved folder node_modules", Z("nm", With(("4300/node_modules/a.json", Bytes("{}")))));
        Refuses("reserved folder Data", Z("data", With(("4300/Data/a.json", Bytes("{}")))));
        Refuses("second top folder", Z("two", With(("other/x.ts", Bytes("x")))));
        Refuses("no top folder", Z("flat", ("gc.json", Bytes(GcJson(4300))), ("main.ts", Bytes(GoodMain))));
        Refuses("dll outside contracts", Z("dll1", With(("4300/framework/x.dll", File.ReadAllBytes(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location)))), ".dll");
        Refuses("dll at the plugin root", Z("dll2", With(("4300/x.dll", File.ReadAllBytes(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location)))), ".dll");
        Refuses("dll in a contracts subfolder", Z("dll3", With(("4300/contracts/sub/x.dll", File.ReadAllBytes(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location)))), ".dll");
        Refuses("contracts dll that is not an assembly", Z("dll4", With(("4300/contracts/x.dll", Bytes("not a dll at all")))), "not a .NET assembly");
        Refuses("exe", Z("exe", With(("4300/tool.exe", Bytes("MZ")))), "not allowed");
        Refuses("script file", Z("ps1", With(("4300/tool.ps1", Bytes("x")))), "not allowed");
        Refuses("javascript file", Z("js", With(("4300/tool.js", Bytes("x")))), "not allowed");
        Refuses("symlink entry", MakeZip(Path.Combine(w.Zips, "link.zip"), (entry, name) => { if (name.EndsWith("link.ts")) entry.ExternalAttributes = 0xA1FF << 16; }, With(("4300/link.ts", Bytes("main.ts")))), "link");
        Refuses("unknown entryVersion", Z("ev", ("4300/gc.json", Bytes(GcJson(4300, 2))), ("4300/main.ts", Bytes(GoodMain))), "entryVersion");
        Refuses("broken manifest", Z("broken", ("4300/gc.json", Bytes("{ nope")), ("4300/main.ts", Bytes(GoodMain))));
        Refuses("missing manifest", Z("nomanifest", ("4300/main.ts", Bytes(GoodMain))), "gc.json");
        Refuses("appId that does not match the folder", Z("mismatch", ("4300/gc.json", Bytes(GcJson(4301))), ("4300/main.ts", Bytes(GoodMain))), "does not match");
        Refuses("missing entry point", Z("noentry", ("4300/gc.json", Bytes(GcJson(4300))), ("4300/other.ts", Bytes(GoodMain))), "entry point");
        Refuses("entry point outside the folder", Z("escape", ("4300/gc.json", Bytes(GcJson(4300, null, ", \"entryPoint\": \"../main.ts\""))), ("4300/main.ts", Bytes(GoodMain))));
        Refuses("unsupported host service", Z("host", ("4300/gc.json", Bytes(GcJson(4300, null, ", \"hostServices\": [\"dota\"]"))), ("4300/main.ts", Bytes(GoodMain))), "host service");
        Refuses("contracts assembly that is not in the package", Z("nodll", ("4300/gc.json", Bytes(GcJson(4300, null, ", \"protoContracts\": { \"sources\": [ { \"assembly\": \"server\" }, { \"assembly\": \"contracts/Missing.dll\" } ] }"))), ("4300/main.ts", Bytes(GoodMain))), "contracts");
        Refuses("TypeScript that does not parse", Z("syntax", ("4300/gc.json", Bytes(GcJson(4300))), ("4300/main.ts", Bytes("export function ( {{{ =>\n"))), "main.ts");
        Refuses("not a zip", WriteGarbage(Path.Combine(w.Zips, "garbage.zip")));
        Refuses("invalid app id as folder", Z("badid", ("0570/gc.json", Bytes(GcJson(570))), ("0570/main.ts", Bytes(GoodMain))), "valid plugin id");

        var bomb = Z("bomb", With(("4300/modules/Zeros.ts", Bytes("// " + new string('0', 3 * 1024 * 1024) + "\n"))));
        Refuses("zip bomb (ratio)", bomb, "ratio");

        var small = NewGcWorld(Path.GetDirectoryName(w.Work)!, "gc-small", new PluginLimits { MaxFileBytes = 2048, MaxEntries = 6, MaxTotalBytes = 4096 });
        var smallBefore = Tree(small.GcRoot);
        var big = MakeZip(Path.Combine(small.Zips, "big.zip"), ("4300/gc.json", Bytes(GcJson(4300))), ("4300/main.ts", Bytes(GoodMain + "// " + new string('x', 5000) + "\n")));
        var bigResult = small.Packager.Import(PluginKind.Gc, big);
        check(!bigResult.Success && bigResult.Detail.Contains("too large") && Tree(small.GcRoot) == smallBefore, $"hostile: a file over the size limit is refused ({bigResult.Detail})");
        var many = MakeZip(Path.Combine(small.Zips, "many.zip"), Enumerable.Range(0, 8).Select(i => ($"4300/m{i}.ts", Bytes("export {}"))).Append(("4300/gc.json", Bytes(GcJson(4300)))).ToArray());
        var manyResult = small.Packager.Import(PluginKind.Gc, many);
        check(!manyResult.Success && manyResult.Detail.Contains("too many") && Tree(small.GcRoot) == smallBefore, $"hostile: too many entries are refused ({manyResult.Detail})");
        var sum = MakeZip(Path.Combine(small.Zips, "sum.zip"), Enumerable.Range(0, 4).Select(i => ($"4300/s{i}.ts", Bytes("// " + new string((char)('a' + i), 1500)))).Append(("4300/gc.json", Bytes(GcJson(4300)))).Append(("4300/main.ts", Bytes(GoodMain))).ToArray());
        var sumResult = small.Packager.Import(PluginKind.Gc, sum);
        check(!sumResult.Success && sumResult.Detail.Contains("too large") && Tree(small.GcRoot) == smallBefore, $"hostile: a package over the total size limit is refused ({sumResult.Detail})");

        var okAfter = w.Packager.Import(PluginKind.Gc, Z("fine", good));
        check(okAfter.Success, "hostile: a valid package still imports after all the refusals");
        var absent = w.Packager.Import(PluginKind.Gc, Path.Combine(w.Zips, "does-not-exist.zip"));
        check(!absent.Success, "hostile: a missing zip file is refused");
    }

    private static string WriteGarbage(string path)
    {
        File.WriteAllBytes(path, Enumerable.Range(0, 4096).Select(i => (byte)(i * 31)).ToArray());
        return path;
    }

    private static List<string> ZipNames(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.Select(e => e.FullName).ToList();
    }

    private static void RunCrashes(string work, Action<bool, string> check)
    {
        // Killed after the old folder was moved aside: the old folder comes back, the half-way folder goes.
        var w = NewGcWorld(work, "gc-crash");
        w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "a.zip"), GoodGc(4400, "A")));
        var live = Path.Combine(w.GcRoot, "4400");
        Directory.CreateDirectory(Path.Combine(live, "node_modules"));
        File.WriteAllText(Path.Combine(live, "node_modules", "x.json"), "{}");
        var before = Tree(live);
        w.Packager.TestHook = step => { if (step == "old-aside-done") throw new PluginPackager.SimulatedCrash(); };
        try { w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "b.zip"), GoodGc(4400, "B"))); } catch (PluginPackager.SimulatedCrash) { /* the process "died" here */ }
        w.Packager.TestHook = null;
        check(!Directory.Exists(live) && Directory.GetDirectories(w.GcRoot, "_old-*").Length == 1, "crash: killed between the two renames leaves no live folder and the old one aside");
        var restarted = new PluginPackager(w.Data).AddKind(new GcPluginKind(w.GcRoot, w.Switch));
        restarted.Recover();
        check(Tree(live) == before && NoLeftovers(w.GcRoot, StagingLeft(w)), "crash: recovery at startup restores the old folder with its local folders and cleans the rest");

        // Killed after the new folder is in place but before the old one was filed.
        w.Packager.TestHook = step => { if (step == "new-in") throw new PluginPackager.SimulatedCrash(); };
        try { w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "c.zip"), GoodGc(4400, "C"))); } catch (PluginPackager.SimulatedCrash) { }
        w.Packager.TestHook = null;
        var leftover = Directory.GetDirectories(w.GcRoot, "_old-*").Length == 1;
        restarted.Recover();
        check(leftover && File.ReadAllText(Path.Combine(live, "main.ts")).StartsWith("// C") && NoLeftovers(w.GcRoot, StagingLeft(w)) && restarted.PreviousCount(PluginKind.Gc, "4400") >= 1 && Directory.Exists(Path.Combine(live, "node_modules")), "crash: a finished swap keeps the new folder and files the old one as a previous version");

        // Killed while a new app was about to move in: nothing is left.
        w.Packager.TestHook = step => { if (step == "new-app-before-in") throw new PluginPackager.SimulatedCrash(); };
        try { w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "d.zip"), GoodGc(4500))); } catch (PluginPackager.SimulatedCrash) { }
        w.Packager.TestHook = null;
        restarted.Recover();
        check(!Directory.Exists(Path.Combine(w.GcRoot, "4500")) && NoLeftovers(w.GcRoot, StagingLeft(w)), "crash: a new app that never moved in leaves nothing behind");

        // An ordinary failure of the second rename puts the old folder back by itself.
        w.Packager.RenameAttempts = 1;
        w.Packager.TestHook = step => { if (step == "old-aside-done") throw new IOException("simulated failure"); };
        var failed = w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "e.zip"), GoodGc(4400, "E")));
        w.Packager.TestHook = null;
        check(!failed.Success && failed.Code == PluginOutcome.Failed, $"failure: an I/O error during the swap is reported ({failed.Code})");
        check(File.ReadAllText(Path.Combine(live, "main.ts")).StartsWith("// C") && NoLeftovers(w.GcRoot, StagingLeft(w)), "failure: the old folder is already back and nothing is left over");
        restarted.Recover();
        check(File.ReadAllText(Path.Combine(live, "main.ts")).StartsWith("// C"), "failure: Recover finds nothing to do afterwards");
    }

    private static void RunLocksAndRaces(string work, Action<bool, string> check)
    {
        var w = NewGcWorld(work, "gc-race");
        w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "base.zip"), GoodGc(4600, "base")));
        var live = Path.Combine(w.GcRoot, "4600");

        // A file held open inside the folder (Windows keeps the folder from being renamed): bounded retries, then a clean failure.
        w.Packager.RenameAttempts = 2;
        var locked = new FileStream(Path.Combine(live, "main.ts"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var before = Tree(live);
        var stuck = w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "locked.zip"), GoodGc(4600, "locked")));
        locked.Dispose();
        check((OperatingSystem.IsWindows() ? !stuck.Success : stuck.Success) && (!OperatingSystem.IsWindows() || Tree(live) == before) && NoLeftovers(w.GcRoot, StagingLeft(w)),
            $"lock: a folder that cannot be renamed fails cleanly after a few retries ({stuck.Code})");

        // A lock that goes away in time is waited out.
        w.Packager.RenameAttempts = 8;
        var transient = new FileStream(Path.Combine(live, "main.ts"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(() => { Thread.Sleep(400); transient.Dispose(); });
        var waited = w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "waited.zip"), GoodGc(4600, "waited")));
        release.Wait();
        check(waited.Success && File.ReadAllText(Path.Combine(live, "main.ts")).StartsWith("// waited"), "lock: a lock that is released within the retries is waited out");
        w.Packager.RenameAttempts = 6;

        // Two imports and a rollback racing each other while a reader looks at the folder: the reader only ever sees one complete version.
        var zipA = MakeZip(Path.Combine(w.Zips, "ra.zip"), GoodGc(4600, "RA"));
        var zipB = MakeZip(Path.Combine(w.Zips, "rb.zip"), GoodGc(4600, "RB"));
        var stop = false;
        var known = new HashSet<string> { "base", "waited", "RA", "RB" };
        var torn = 0;
        var seen = 0;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    var main = File.ReadAllText(Path.Combine(live, "main.ts"));
                    var extra = File.ReadAllText(Path.Combine(live, "modules", "Extra.ts"));
                    // Two reads can straddle a swap, so each file is only checked to belong to some complete version.
                    var marker = main.Split('\n')[0][3..];
                    var extraMarker = extra.Split('"').ElementAtOrDefault(1) ?? string.Empty;
                    if (!known.Contains(marker) || !known.Contains(extraMarker)) Interlocked.Increment(ref torn);
                    GameCoordinatorAppCatalog.LoadApp(4600, live);
                    Interlocked.Increment(ref seen);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    // the folder is between its two renames
                }
            }
        });
        var results = new PluginOutcome[6];
        Parallel.For(0, 6, i => results[i] = i % 3 == 2 ? w.Packager.Rollback(PluginKind.Gc, "4600") : w.Packager.Import(PluginKind.Gc, i % 2 == 0 ? zipA : zipB));
        Volatile.Write(ref stop, true);
        reader.Wait();
        var finalMarker = File.ReadAllText(Path.Combine(live, "main.ts")).Split('\n')[0][3..];
        check(torn == 0 && seen > 0 && results.All(r => r.Success || r.Code == PluginOutcome.NothingToRollBack) && GameCoordinatorAppCatalog.IsValidAppDirectory(live) && NoLeftovers(w.GcRoot, StagingLeft(w)) && w.Packager.PreviousCount(PluginKind.Gc, "4600") <= 3,
            $"race: concurrent imports and rollbacks leave one complete version and a reader never sees a torn folder (final {finalMarker}, {seen} reads)");
        check(w.Source.Snapshot().Count(c => c.StartsWith("unload")) == w.Source.Snapshot().Count(c => c.StartsWith("reload")), "race: every unload was followed by a reload");
    }

    private static void RunCopyFallback(string work, Action<bool, string> check)
    {
        var w = NewGcWorld(work, "gc-copy");
        w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "base.zip"), GoodGc(4700, "base")));
        w.Packager.ForceCopy = true;
        var copied = w.Packager.Import(PluginKind.Gc, MakeZip(Path.Combine(w.Zips, "copy.zip"), GoodGc(4700, "copied")));
        var rolled = w.Packager.Rollback(PluginKind.Gc, "4700");
        w.Packager.ForceCopy = false;
        check(copied.Success && rolled.Success && File.ReadAllText(Path.Combine(w.GcRoot, "4700", "main.ts")).StartsWith("// base") && w.Packager.PreviousCount(PluginKind.Gc, "4700") == 1 && NoLeftovers(w.GcRoot, StagingLeft(w)),
            "copy fallback: import and rollback work when the folders are moved by verified copy instead of rename");
    }

    private static void RunRealSources(string work, string source, Action<bool, string> check)
    {
        var w = NewGcWorld(work, "gc-real");
        CopyTree(Path.Combine(source, "GC", "570"), Path.Combine(w.GcRoot, "570"));
        var live = Path.Combine(w.GcRoot, "570");
        var export = w.Packager.Export(PluginKind.Gc, "570");
        var other = NewGcWorld(work, "gc-real-b");
        var imported = other.Packager.Import(PluginKind.Gc, export.Path);
        check(imported.Success && imported.Added > 20 && GameCoordinatorAppCatalog.IsValidAppDirectory(Path.Combine(other.GcRoot, "570")), $"real GC/570: its export imports into an empty server and every .ts passes the syntax check ({imported.Detail})");
        var app = GameCoordinatorAppCatalog.LoadApp(570, Path.Combine(other.GcRoot, "570"));
        check(app.HasHostService("dota") && app.EntryVersion == 1, "real GC/570: the manifest keeps its host service and reads as entryVersion 1");
        check(Directory.Exists(live), "real GC/570: the source folder was only read");
    }

    // ---- Backend modules ------------------------------------------------------------------------------------------

    private static void RunBackends(string work, string source, Action<bool, string> check)
    {
        var data = Path.Combine(work, "b-data");
        var root = Path.Combine(work, "Backends");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(root);
        var zips = Path.Combine(work, "b-zips");
        Directory.CreateDirectory(zips);
        var catalog = new BackendCatalog(root);
        var packager = new PluginPackager(data).AddKind(new BackendPluginKind(catalog));
        var staging = Path.Combine(data, "Plugins", "staging");

        var created = packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "new.zip"), GoodBackend("sample-mod")));
        check(created.Success && catalog.Find("sample-mod") is { Error: null, Name: "Sample A" }, $"backend: a new module imports and the catalog lists it at once ({created.Code} {created.Detail})");
        var export = packager.Export(PluginKind.Backend, "sample-mod");
        check(ZipNames(export.Path).OrderBy(n => n).SequenceEqual(new[] { "sample-mod/backend.json", "sample-mod/fixtures/body.txt", "sample-mod/main.ts" }), "backend: the export holds the manifest, the entry and the captured bodies");
        File.WriteAllText(Path.Combine(root, "sample-mod", "main.ts"), "// local\nexport function handle(): void {\n}\n");
        Directory.CreateDirectory(Path.Combine(root, "sample-mod", "fixtures", "gamedata"));
        File.WriteAllText(Path.Combine(root, "sample-mod", "fixtures", "gamedata", "private.json"), "{}");
        var withData = packager.Export(PluginKind.Backend, "sample-mod");
        check(!ZipNames(withData.Path).Any(n => n.Contains("gamedata")), "backend: imported game data (fixtures/gamedata) is never exported");
        packager.Discard(Path.GetDirectoryName(withData.Path)!);
        var replaced = packager.Import(PluginKind.Backend, export.Path);
        packager.Discard(Path.GetDirectoryName(export.Path)!);
        check(replaced.Success && replaced.Changed == 1 && replaced.Previous == 1 && File.ReadAllText(Path.Combine(root, "sample-mod", "main.ts")).StartsWith("// A"), "backend: an existing module is replaced and the old one kept");
        check(File.Exists(Path.Combine(root, "sample-mod", "fixtures", "body.txt")) && File.Exists(Path.Combine(root, "sample-mod", "fixtures", "gamedata", "private.json")), "backend: the folder equals the zip and imported game data stays with the live folder");
        var back = packager.Rollback(PluginKind.Backend, "sample-mod");
        check(back.Success && File.ReadAllText(Path.Combine(root, "sample-mod", "main.ts")).StartsWith("// local") && File.Exists(Path.Combine(root, "sample-mod", "fixtures", "gamedata", "private.json")), "backend: rollback restores the previous folder including its game data");

        // Whether a module is on is the owner's choice: the live value wins on import and rollback, a new module takes the zip's value.
        var manifestPath = Path.Combine(root, "sample-mod", "backend.json");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"enabled\": true", "\"enabled\": false"));
        var keptOff = packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "off.zip"), GoodBackend("sample-mod", "B")));
        check(keptOff.Success && catalog.Find("sample-mod") is { Enabled: false, Name: "Sample B" }, "backend: an import keeps the live enabled=false although the zip says true");
        check(packager.Rollback(PluginKind.Backend, "sample-mod").Success && catalog.Find("sample-mod") is { Enabled: false }, "backend: a rollback keeps the live enabled value too");
        var disabledNew = GoodBackend("off-mod");
        disabledNew[0] = ("off-mod/backend.json", Bytes("{ \"id\": \"off-mod\", \"enabled\": false, \"appIds\": [1], \"hosts\": [\"off.example.test\"] }"));
        packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "offnew.zip"), disabledNew));
        check(catalog.Find("off-mod") is { Enabled: false }, "backend: a new module takes enabled from the zip");
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("\"enabled\": false", "\"enabled\": true"));
        var offZip = GoodBackend("sample-mod");
        offZip[0] = ("sample-mod/backend.json", Bytes("{ \"id\": \"sample-mod\", \"enabled\": false, \"appIds\": [1], \"hosts\": [\"sample-mod.example.test\"] }"));
        packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "on.zip"), offZip));
        check(catalog.Find("sample-mod") is { Enabled: true }, "backend: a zip that says enabled=false does not switch a live module off");

        // The catalog reads names case-insensitively, so does the import: {"Enabled": false} stays off and leaves one spelling behind.
        const string ManifestOpen = "{ \"id\": \"sample-mod\", \"appIds\": [1], \"hosts\": [\"sample-mod.example.test\"], ";
        File.WriteAllText(manifestPath, ManifestOpen + "\"Enabled\": false }");
        packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "case.zip"), GoodBackend("sample-mod", "C")));
        check(catalog.Find("sample-mod") is { Enabled: false, Name: "Sample C" } && File.ReadAllText(manifestPath).Split("nabled", StringSplitOptions.None).Length == 2, "backend: a live {\"Enabled\": false} stays disabled and the manifest ends with one enabled key");

        // A manifest the adjustment cannot handle (duplicate keys, a non-boolean) is a clean failure; nothing changes and no previous version is lost.
        var slotsDir = Path.Combine(data, "Plugins", "previous", "backend-sample-mod");
        void FailsCleanly(string name, Func<PluginOutcome> action)
        {
            var liveBefore = Tree(Path.Combine(root, "sample-mod"));
            var slotsBefore = Tree(slotsDir);
            var count = packager.PreviousCount(PluginKind.Backend, "sample-mod");
            var result = action();
            check(!result.Success && result.Code == PluginOutcome.Failed && Tree(Path.Combine(root, "sample-mod")) == liveBefore && Tree(slotsDir) == slotsBefore && packager.PreviousCount(PluginKind.Backend, "sample-mod") == count && NoLeftovers(root, staging) && result.Detail.Length > 0,
                $"backend: {name} fails cleanly and keeps the live folder and every previous version ({result.Code}: {result.Detail})");
        }

        var goodManifest = File.ReadAllText(manifestPath);
        File.WriteAllText(manifestPath, ManifestOpen + "\"enabled\": true, \"enabled\": false }");
        FailsCleanly("an import over a live manifest with duplicate keys", () => packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "dl.zip"), GoodBackend("sample-mod", "D"))));
        FailsCleanly("a rollback over a live manifest with duplicate keys", () => packager.Rollback(PluginKind.Backend, "sample-mod"));
        File.WriteAllText(manifestPath, ManifestOpen + "\"enabled\": \"yes\" }");
        // a non-boolean live value is a broken choice: the import repairs it and takes the zip's value
        var repaired = packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "nb.zip"), GoodBackend("sample-mod", "E")));
        check(repaired.Success && !File.ReadAllText(manifestPath).Contains("\"yes\"", StringComparison.Ordinal), $"backend: an import over a live manifest with a non-boolean enabled repairs it ({repaired.Code}: {repaired.Detail})");
        File.WriteAllText(manifestPath, goodManifest);
        var dupZip = GoodBackend("sample-mod", "F");
        dupZip[0] = ("sample-mod/backend.json", Bytes(ManifestOpen + "\"enabled\": true, \"ENABLED\": false, \"enabled\": true }"));
        FailsCleanly("an import of a zip with duplicate keys", () => packager.Import(PluginKind.Backend, MakeZip(Path.Combine(zips, "dz.zip"), dupZip)));
        var slot = Directory.GetDirectories(slotsDir).OrderByDescending(d => d, StringComparer.Ordinal).First();
        var slotManifest = Path.Combine(slot, "backend.json");
        var slotOriginal = File.ReadAllText(slotManifest);
        File.WriteAllText(slotManifest, ManifestOpen + "\"enabled\": true, \"enabled\": true }");
        FailsCleanly("a rollback of a previous version with duplicate keys", () => packager.Rollback(PluginKind.Backend, "sample-mod"));
        check(Directory.Exists(slot), "backend: that previous version is back in its own slot");
        File.WriteAllText(slotManifest, slotOriginal);

        var beforeTree = Tree(root);
        void Refuses(string name, string zip, string? mention = null)
        {
            var result = packager.Import(PluginKind.Backend, zip);
            check(!result.Success && result.Code == PluginOutcome.Refused && Tree(root) == beforeTree && NoLeftovers(root, staging) && (mention == null || result.Detail.Contains(mention, StringComparison.OrdinalIgnoreCase)),
                $"backend hostile: {name} is refused and nothing changes ({result.Code}: {result.Detail})");
        }

        string Z(string file, params (string, byte[])[] entries) => MakeZip(Path.Combine(zips, file + ".zip"), entries);
        var good = GoodBackend("other-mod");
        Refuses("a .dll", Z("dll", good.Append(("other-mod/contracts/x.dll", File.ReadAllBytes(typeof(Microsoft.Extensions.Logging.ILogger).Assembly.Location))).ToArray()), ".dll");
        Refuses("zip-slip", Z("slip", good.Append(("../x.ts", Bytes("x"))).ToArray()));
        Refuses("game data in the zip", Z("gamedata", good.Append(("other-mod/fixtures/gamedata/a.json", Bytes("{}"))).ToArray()), "game data");
        Refuses("game data spelled GameData", Z("gamedata2", good.Append(("other-mod/fixtures/GameData/x.txt", Bytes("x"))).ToArray()), "game data");
        Refuses("game data spelled GAMEDATA", Z("gamedata3", good.Append(("other-mod/fixtures/GAMEDATA/x.json", Bytes("{}"))).ToArray()), "game data");
        Refuses("unknown entryVersion", Z("ev", ("other-mod/backend.json", Bytes("{ \"id\": \"other-mod\", \"entryVersion\": 9, \"hosts\": [\"a.example.test\"] }")), ("other-mod/main.ts", Bytes("export function handle(): void {}\n"))), "entryVersion");
        Refuses("id that does not match the folder", Z("id", ("other-mod/backend.json", Bytes("{ \"id\": \"different\", \"hosts\": [\"a.example.test\"] }")), ("other-mod/main.ts", Bytes("export function handle(): void {}\n"))), "id must equal");
        Refuses("broken manifest", Z("broken", ("other-mod/backend.json", Bytes("{ nope")), ("other-mod/main.ts", Bytes("export {}\n"))), "backend.json");
        Refuses("no hosts", Z("nohosts", ("other-mod/backend.json", Bytes("{ \"id\": \"other-mod\" }")), ("other-mod/main.ts", Bytes("export {}\n"))), "no hosts");
        Refuses("a .txt outside fixtures", Z("txt", good.Append(("other-mod/notes.txt", Bytes("x"))).ToArray()), "not allowed");
        Refuses("case duplicate", Z("dup", good.Append(("other-mod/MAIN.ts", Bytes("x"))).ToArray()), "duplicate");
        Refuses("invalid id", Z("badid", ("Bad_Id/backend.json", Bytes("{}")), ("Bad_Id/main.ts", Bytes("x"))), "valid plugin id");
        Refuses("syntax error", Z("syntax", ("other-mod/backend.json", Bytes("{ \"id\": \"other-mod\", \"hosts\": [\"a.example.test\"] }")), ("other-mod/main.ts", Bytes("export function ( {{{\n"))), "main.ts");

        // A module on disk that a newer server wrote is listed with a clear error instead of being run.
        Directory.CreateDirectory(Path.Combine(root, "future-mod"));
        File.WriteAllText(Path.Combine(root, "future-mod", "backend.json"), "{ \"id\": \"future-mod\", \"entryVersion\": 2, \"hosts\": [\"f.example.test\"] }");
        File.WriteAllText(Path.Combine(root, "future-mod", "main.ts"), "export {}\n");
        catalog.Rescan();
        check(catalog.Find("future-mod") is { Error: { } e } && e.Contains("entryVersion 2") && catalog.Find("sample-mod")?.Error == null, "backend: an unknown entryVersion on disk shows an error row and does not touch the other modules");
        Directory.Delete(Path.Combine(root, "future-mod"), true);

        // The real modules round-trip through export and import (this also proves the syntax check has no false positives on them).
        foreach (var name in new[] { "tbh", "battlerite" })
        {
            var realRoot = Path.Combine(work, "real-" + name);
            Directory.CreateDirectory(realRoot);
            var realCatalog = new BackendCatalog(Path.Combine(realRoot, "Backends"));
            var realPackager = new PluginPackager(Path.Combine(realRoot, "Data")).AddKind(new BackendPluginKind(realCatalog));
            var copy = Path.Combine(realRoot, "src");
            CopyTree(Path.Combine(source, "Backends", name), Path.Combine(copy, name));
            var sourcePackager = new PluginPackager(Path.Combine(realRoot, "DataSrc")).AddKind(new BackendPluginKind(new BackendCatalog(copy)));
            var exported = sourcePackager.Export(PluginKind.Backend, name);
            var imported = realPackager.Import(PluginKind.Backend, exported.Path);
            check(imported.Success && realCatalog.Find(name) is { Error: null } && ZipNames(exported.Path).All(n => !n.Contains("gamedata")), $"real module {name}: export and import work and the catalog loads it ({imported.Code} {imported.Detail})");
        }
    }
}
