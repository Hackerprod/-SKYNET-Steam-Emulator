using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf.Reflection;
using ProtoBuf.Reflection;

namespace SKYNET.DotaSchemaGen;

/// <summary>
/// Regenerates the C# GC contracts from the protobuf descriptors embedded in the game's own client.dll and
/// server.dll. Nothing but the generated C# and a small _schema.json is written; the descriptors, the .proto
/// text and the binaries stay in memory / on the user's disk.
/// </summary>
internal static class Program
{
    // Root files the server needs; their dependency closure is generated too. Everything else the binaries
    // embed (engine messages, user messages, demo files) is left out.
    private static readonly string[] AllowedRoots =
    {
        "base_gcmessages.proto",
        "dota_gcmessages_*.proto",
        "dota_shared_enums.proto",
        "dota_client_enums.proto",
        "dota_match_metadata.proto",
        "econ_*.proto",
        "event_gcmessages_*.proto",
        "events.proto",
        "gcsdk_gcmessages.proto",
        "steammessages.proto",
        "network_connection.proto",
        "networkbasetypes.proto",
    };

    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or InvalidDataException)
        {
            Console.Error.WriteLine("FAILED: " + ex.Message);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        string? dota = null, repo = null, outDir = null;
        bool dry = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dota": dota = Next(args, ref i); break;
                case "--repo": repo = Next(args, ref i); break;
                case "--out": outDir = Next(args, ref i); break;
                case "--dry-run": dry = true; break;
                case "-h" or "--help": Usage(); return 0;
                default: throw new ArgumentException("unknown argument " + args[i]);
            }
        }
        if (dota == null) { Usage(); return 2; }

        repo ??= FindRepoRoot();
        var serverDir = Path.Combine(repo, "SKYNET server");
        outDir ??= Path.Combine(serverDir, "Services", "GameCoordinator", "Generated");
        outDir = Path.GetFullPath(outDir);

        var bin = Path.Combine(dota, "game", "dota", "bin", "win64");
        var clientDll = Path.Combine(bin, "client.dll");
        var serverDll = Path.Combine(bin, "server.dll");
        foreach (var p in new[] { clientDll, serverDll })
            if (!File.Exists(p)) throw new IOException("not found: " + p);

        // 1. extract and merge
        var all = new Dictionary<string, DescriptorBlob>(StringComparer.Ordinal);
        foreach (var blob in DescriptorExtractor.ExtractAll(clientDll).Concat(DescriptorExtractor.ExtractAll(serverDll)))
        {
            if (all.TryGetValue(blob.Name, out var prev))
            {
                if (!prev.Raw.AsSpan().SequenceEqual(blob.Raw))
                    throw new InvalidOperationException($"'{blob.Name}' differs between {prev.Source} and {blob.Source}");
                continue;
            }
            all[blob.Name] = blob;
        }
        foreach (var kv in DescriptorExtractor.ShiftCounts.OrderBy(k => k.Key))
            Console.WriteLine($"option wire fix: {kv.Key.Item1} #{kv.Key.Item2} (wire {kv.Key.Item3}) x{kv.Value}");
        AssertSane(all.Values);

        // 2. allowlist + dependency closure
        var closure = Closure(all);
        Console.WriteLine($"{all.Count} descriptors, {closure.Count} in the allowlist closure");

        // 3. descriptors -> .proto text (memory only) -> C#
        var maps = ProtoPrinter.CollectMaps(all.Values.Select(b => b.File));
        var set = new FileDescriptorSet();
        foreach (var name in closure)
        {
            var text = ProtoPrinter.Print(all[name].File, maps);
            if (!set.Add(name, true, new StringReader(text))) throw new InvalidOperationException("the .proto parser rejected " + name);
        }
        set.Process();
        var errors = set.GetErrors().Where(e => e.IsError).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException("protobuf-net rejected the schema:\n" + string.Join("\n", errors.Take(20).Select(e => $"  {e.File}:{e.LineNumber} {e.Message}")));

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in CSharpCodeGenerator.Default.Generate(set, NameNormalizer.Default, new Dictionary<string, string>()))
        {
            var name = Path.GetFileName(f.Name);
            if (files.ContainsKey(name)) throw new InvalidOperationException("two generated files named " + name);
            files[name] = Crlf(f.Text);
        }

        // 4. refuse to shadow hand written types
        var generatedTypes = GeneratedTypeNames(files);
        var collisions = HandWrittenGlobalTypes(repo, outDir).Where(t => generatedTypes.ContainsKey(t.Name)).ToList();
        if (collisions.Count > 0)
            throw new InvalidOperationException("generated types collide with hand-written ones:\n" +
                string.Join("\n", collisions.Select(c => $"  {c.Name}: generated in {generatedTypes[c.Name]}, hand-written in {c.File}")) +
                "\nRemove the hand-written type (the game defines it now) or exclude it from the allowlist.");

        // 5. write
        Console.WriteLine($"{files.Count} C# files, {generatedTypes.Count} top level types");
        if (dry) { Console.WriteLine("dry run: nothing written"); return 0; }
        Directory.CreateDirectory(outDir);
        foreach (var old in Directory.GetFiles(outDir, "*.cs", SearchOption.TopDirectoryOnly)) File.Delete(old);
        foreach (var (name, text) in files) File.WriteAllText(Path.Combine(outDir, name), text, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "_schema.json"), SchemaJson(dota, all, closure, files.Count), new UTF8Encoding(false));
        Console.WriteLine("written to " + outDir);
        return 0;
    }

    private static string Next(string[] a, ref int i) =>
        i + 1 < a.Length ? a[++i] : throw new ArgumentException(a[i] + " needs a value");

    private static void Usage() => Console.WriteLine(
        "dota-schema-gen --dota <Dota install folder> [--repo <repo root>] [--out <folder>] [--dry-run]\n" +
        "Reads game\\dota\\bin\\win64\\client.dll and server.dll, writes the C# contracts and _schema.json.");

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "SKYNET server", "SKYNET server.csproj"))) return d.FullName;
        throw new IOException("repository root not found; pass --repo");
    }

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static bool Matches(string pattern, string name) =>
        Regex.IsMatch(name, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$");

    private static List<string> Closure(Dictionary<string, DescriptorBlob> all)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pattern in AllowedRoots)
        {
            var hits = all.Keys.Where(n => Matches(pattern, n)).ToList();
            if (hits.Count == 0) throw new InvalidOperationException($"allowlist entry '{pattern}' matches no embedded descriptor");
            foreach (var h in hits) Add(h);
        }
        void Add(string name)
        {
            if (ProtoPrinter.IsSkippedFile(name) || !result.Add(name)) return;
            foreach (var dep in all[name].File.Dependencies)
            {
                if (ProtoPrinter.IsSkippedFile(dep)) continue;
                if (!all.ContainsKey(dep)) throw new InvalidOperationException($"'{name}' imports '{dep}' which is not embedded in the binaries");
                Add(dep);
            }
        }
        return result.ToList();
    }

    private static void AssertSane(IEnumerable<DescriptorBlob> blobs)
    {
        int packed = 0, deprecated = 0, mapEntries = 0, fields = 0;
        void Walk(DescriptorProto m)
        {
            if (m.Options?.MapEntry == true) mapEntries++;
            foreach (var f in m.Fields)
            {
                fields++;
                if (f.Options != null && f.Options.ShouldSerializePacked() && f.Options.Packed) packed++;
                if (f.Options != null && f.Options.Deprecated) deprecated++;
            }
            foreach (var n in m.NestedTypes) Walk(n);
        }
        foreach (var b in blobs) foreach (var m in b.File.MessageTypes) Walk(m);
        Console.WriteLine($"{fields} fields, {packed} packed, {deprecated} deprecated, {mapEntries} map entries");
        // These standard options are present in every build seen so far; a count of zero means the option
        // parsing broke (for example a standard field was shifted out of place), not that the game dropped them.
        if (packed == 0 || deprecated == 0 || mapEntries == 0)
            throw new InvalidOperationException($"standard options vanished from the descriptors (packed={packed}, deprecated={deprecated}, map_entry={mapEntries}); the option wire fix is wrong for this build");
    }

    private static readonly Regex TypeDecl = new(@"^(?:public |internal )(?:(?:partial|sealed|static|abstract|readonly) )*(?:class|enum|struct|interface|record) (\w+)", RegexOptions.Multiline);

    private static Dictionary<string, string> GeneratedTypeNames(SortedDictionary<string, string> files)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, text) in files)
            foreach (Match m in TypeDecl.Matches(text))
                if (!names.TryAdd(m.Groups[1].Value, file))
                    throw new InvalidOperationException($"type {m.Groups[1].Value} generated twice ({names[m.Groups[1].Value]}, {file})");
        return names;
    }

    /// <summary>Column-0 types of C# files without a namespace declaration, outside the folder this tool owns.</summary>
    private static IEnumerable<(string Name, string File)> HandWrittenGlobalTypes(string repo, string outDir)
    {
        foreach (var root in new[] { "SKYNET server", "Shared" })
        {
            var dir = Path.Combine(repo, root);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in EnumerateCs(dir))
            {
                var full = Path.GetFullPath(file);
                // The tool's own output: top level files of outDir. Its subfolders (kept by hand) do count.
                if (string.Equals(Path.GetDirectoryName(full), outDir, StringComparison.OrdinalIgnoreCase)) continue;
                var text = File.ReadAllText(full);
                if (Regex.IsMatch(text, @"^\s*namespace\s", RegexOptions.Multiline)) continue;
                foreach (Match m in TypeDecl.Matches(text)) yield return (m.Groups[1].Value, Path.GetRelativePath(repo, full));
            }
        }
    }

    private static IEnumerable<string> EnumerateCs(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*.cs")) yield return f;
        foreach (var d in Directory.EnumerateDirectories(dir))
        {
            var n = Path.GetFileName(d);
            if (n is "bin" or "obj" or "node_modules" or ".git") continue;
            foreach (var f in EnumerateCs(d)) yield return f;
        }
    }

    private static string SchemaJson(string dota, Dictionary<string, DescriptorBlob> all, List<string> closure, int fileCount)
    {
        var inf = new Dictionary<string, string>();
        var infPath = Path.Combine(dota, "game", "dota", "steam.inf");
        if (File.Exists(infPath))
            foreach (var line in File.ReadAllLines(infPath))
            {
                var eq = line.IndexOf('=');
                if (eq > 0) inf[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        string? steamBuild = null;
        var acf = Path.Combine(dota, "..", "..", "appmanifest_570.acf");
        if (File.Exists(acf))
        {
            var m = Regex.Match(File.ReadAllText(acf), "\"buildid\"\\s+\"(\\d+)\"");
            if (m.Success) steamBuild = m.Groups[1].Value;
        }
        var lines = all.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key} {k.Value.Sha256}\n");
        var overall = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(lines)))).ToLowerInvariant();

        string S(string k) => inf.TryGetValue(k, out var v) ? Json(v) : "null";
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"clientVersion\": ").Append(S("ClientVersion")).Append(",\n");
        sb.Append("  \"serverVersion\": ").Append(S("ServerVersion")).Append(",\n");
        sb.Append("  \"versionDate\": ").Append(S("VersionDate")).Append(",\n");
        sb.Append("  \"versionTime\": ").Append(S("VersionTime")).Append(",\n");
        sb.Append("  \"steamBuildId\": ").Append(steamBuild == null ? "null" : Json(steamBuild)).Append(",\n");
        sb.Append("  \"descriptorsSha256\": ").Append(Json(overall)).Append(",\n");
        sb.Append("  \"descriptorCount\": ").Append(all.Count).Append(",\n");
        sb.Append("  \"generatedDescriptorCount\": ").Append(closure.Count).Append(",\n");
        sb.Append("  \"generatedFileCount\": ").Append(fileCount).Append(",\n");
        sb.Append("  \"descriptors\": {\n");
        var items = all.OrderBy(k => k.Key, StringComparer.Ordinal).ToList();
        for (int i = 0; i < items.Count; i++)
            sb.Append("    ").Append(Json(items[i].Key)).Append(": ").Append(Json(items[i].Value.Sha256)).Append(i + 1 < items.Count ? ",\n" : "\n");
        sb.Append("  }\n}\n");
        return sb.ToString();
    }

    private static string Json(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
