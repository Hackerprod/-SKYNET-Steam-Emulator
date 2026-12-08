using System.Reflection;
using SKYNET_server.Services.Backends;

namespace SKYNET_server.Services.Plugins;

public enum PluginKind { Gc, Backend }

/// <summary>A refusal with a reason an administrator can act on (English detail; the page puts it into its own translated sentence).</summary>
public sealed class PluginException : Exception
{
    public PluginException(string message) : base(message) { }
}

/// <summary>
/// What differs between a Game Coordinator folder (<c>GC/&lt;appId&gt;</c>) and a backend module folder (<c>Backends/&lt;id&gt;</c>): where the
/// folders live, which ids and files are valid, how a staged folder is validated, and what has to happen around the file swap.
/// Everything else (zip reading, staging, atomic swap, previous versions, recovery) is shared in <see cref="PluginPackager"/>.
/// </summary>
public abstract class PluginKindSpec
{
    /// <summary>Folders that belong to this install, not to the plugin: they never travel in a zip and stay with the current version through a swap.</summary>
    public static readonly string[] LocalOnlyFolders = { "node_modules", "bin", "obj", "Data" };

    protected PluginKindSpec(string root) => Root = Path.GetFullPath(root);

    public string Root { get; }

    /// <summary>The folders (relative, '/') that stay with the live version through a swap.</summary>
    public virtual string[] LocalOnlyPaths => LocalOnlyFolders;

    /// <summary>Adjusts the validated staged folder just before the swap, given the live folder (which may not exist).</summary>
    public virtual void PrepareStaged(string id, string staged, string live) { }

    public abstract PluginKind Kind { get; }
    public abstract string Label { get; }
    public abstract bool IsValidId(string id);

    /// <summary>The extension allowlist, on a path relative to the plugin folder ('/' separated). Never allows a .dll except where the kind says so.</summary>
    public virtual bool AllowsFile(string rel)
    {
        var name = rel[(rel.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            return false;
        }

        return name[dot..].ToLowerInvariant() is ".ts" or ".json" or ".md";
    }

    /// <summary>Files the exporter leaves out although their type is allowed (game data that must never be packaged).</summary>
    public virtual bool ExcludedFromExport(string rel) => false;

    /// <summary>Throws <see cref="PluginException"/> when the folder (named like its id) is not a plugin this server would load.</summary>
    public abstract void Validate(string id, string folder);

    /// <summary>Runs the file swap of one plugin. A kind with a runtime to quiesce wraps it.</summary>
    public virtual T RunSwap<T>(string id, Func<T> swap) => swap();

    /// <summary>Called after the folder changed (or was rolled back).</summary>
    public virtual void AfterChange(string id) { }

    public string FolderOf(string id) => Path.Combine(Root, id);

    /// <summary>Syntax check of every executable .ts file with the runtime's own parser: a file the runtime could not compile is refused before the swap.</summary>
    protected static void CheckTypeScriptSyntax(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.ts", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
            try
            {
                var tokens = new TypeSharp.Syntax.Lexer(File.ReadAllText(file), rel).Tokenize();
                var parser = new TypeSharp.Syntax.Parser.Parser(tokens);
                parser.Parse(rel);
                var error = parser.Diagnostics.FirstOrDefault(d => d.Severity == TypeSharp.Syntax.Diagnostics.DiagnosticSeverity.Error);
                if (error != null)
                {
                    throw new PluginException($"{rel}: {error.Message}");
                }
            }
            catch (PluginException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new PluginException($"{rel}: could not be parsed ({ex.Message})");
            }
        }
    }
}

/// <summary>Game Coordinator plugins: <c>GC/&lt;appId&gt;</c>, swapped through the coordinator switch so an enabled one is unloaded and rebuilt and a disabled one stays disabled.</summary>
public sealed class GcPluginKind : PluginKindSpec
{
    private readonly GameCoordinatorSwitchService _switch;

    public GcPluginKind(string root, GameCoordinatorSwitchService gcSwitch) : base(root) => _switch = gcSwitch;

    public override PluginKind Kind => PluginKind.Gc;
    public override string Label => "gc";

    public override bool IsValidId(string id) =>
        id.Length is > 0 and <= 10 && id.All(char.IsAsciiDigit) && uint.TryParse(id, out var appId) && appId != 0 && appId.ToString(System.Globalization.CultureInfo.InvariantCulture) == id;

    /// <summary>The hot-loaded contracts DLL (<c>contracts/*.dll</c>) is the only binary a coordinator may carry.</summary>
    public override bool AllowsFile(string rel)
    {
        if (rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var parts = rel.Split('/');
            return parts.Length == 2 && parts[0] == "contracts" && parts[1].Length > 4;
        }

        return base.AllowsFile(rel);
    }

    public override void Validate(string id, string folder)
    {
        var appId = uint.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        if (!File.Exists(Path.Combine(folder, GameCoordinatorAppCatalog.ManifestFileName)))
        {
            throw new PluginException("gc.json is missing");
        }

        GameCoordinatorAppDefinition app;
        try
        {
            app = GameCoordinatorAppCatalog.LoadApp(appId, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or NotSupportedException or ArgumentException)
        {
            throw new PluginException(ex.Message.Replace(folder, id));
        }

        if (!File.Exists(app.MainScriptPath))
        {
            throw new PluginException($"entry point not found: {app.EntryPoint}");
        }

        foreach (var service in app.HostServices)
        {
            var known = string.Equals(service, "storage", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(service, "dota", StringComparison.OrdinalIgnoreCase) && appId == 570);
            if (!known)
            {
                throw new PluginException($"unsupported host service '{service}' for app {appId}");
            }
        }

        foreach (var source in app.ProtoContracts.Sources)
        {
            var assembly = source.Assembly?.Trim();
            if (string.IsNullOrWhiteSpace(assembly)
                || string.Equals(assembly, "server", StringComparison.OrdinalIgnoreCase)
                || string.Equals(assembly, "default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rel = assembly.Replace('\\', '/');
            if (!rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                rel += ".dll";
            }

            if (!AllowsFile(rel) || !File.Exists(Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar))))
            {
                throw new PluginException($"gc.json lists the contracts assembly '{assembly}' but contracts/<name>.dll is not in the package");
            }
        }

        foreach (var dll in Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories))
        {
            CheckManagedAssembly(dll, Path.GetRelativePath(folder, dll).Replace('\\', '/'));
        }

        CheckTypeScriptSyntax(folder);
    }

    // The DLL is read, never loaded, here: a .NET assembly has a readable name; a text file with a .dll name does not.
    private static void CheckManagedAssembly(string path, string rel)
    {
        try
        {
            using (var stream = File.OpenRead(path))
            {
                if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
                {
                    throw new BadImageFormatException();
                }
            }

            AssemblyName.GetAssemblyName(path);
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException)
        {
            throw new PluginException($"{rel} is not a .NET assembly");
        }
    }

    public override T RunSwap<T>(string id, Func<T> swap) => _switch.RunWithAppUnloaded(uint.Parse(id, System.Globalization.CultureInfo.InvariantCulture), swap);
}

/// <summary>Backend modules: <c>Backends/&lt;id&gt;</c>. The catalog notices a changed folder by itself, so the swap needs nothing around it but a rescan.</summary>
public sealed class BackendPluginKind : PluginKindSpec
{
    private readonly BackendCatalog _catalog;

    public BackendPluginKind(BackendCatalog catalog) : base(catalog.RootPath) => _catalog = catalog;

    public override PluginKind Kind => PluginKind.Backend;
    public override string Label => "backend";

    public override bool IsValidId(string id) => id.Length is > 0 and <= 40 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>Captured bodies are .txt files under <c>fixtures</c>; imported game data (<c>fixtures/gamedata</c>) is never packaged.</summary>
    public override bool AllowsFile(string rel) =>
        base.AllowsFile(rel) || (rel.StartsWith("fixtures/", StringComparison.Ordinal) && rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));

    public override bool ExcludedFromExport(string rel) => rel.StartsWith("fixtures/gamedata/", StringComparison.OrdinalIgnoreCase) || string.Equals(rel, "fixtures/gamedata", StringComparison.OrdinalIgnoreCase);

    public override void Validate(string id, string folder)
    {
        if (!File.Exists(Path.Combine(folder, "backend.json")))
        {
            throw new PluginException("backend.json is missing");
        }

        var definition = BackendCatalog.Read(folder);
        if (definition.Error != null)
        {
            throw new PluginException(definition.Error);
        }

        CheckTypeScriptSyntax(folder);
    }

    public override string[] LocalOnlyPaths { get; } = PluginKindSpec.LocalOnlyFolders.Append("fixtures/gamedata").ToArray();

    /// <summary>Whether a module is on is the owner's choice on this server: the live <c>enabled</c> value wins over the zip's. A new module takes the zip's value.</summary>
    public override void PrepareStaged(string id, string staged, string live)
    {
        var livePath = Path.Combine(live, "backend.json");
        if (!File.Exists(livePath))
        {
            return;
        }

        var options = new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip };
        // The catalog reads property names case-insensitively, so this does too. The caller treats any exception as a failed import.
        // With two spellings present the catalog takes the last one, so this does too.
        static bool? Read(System.Text.Json.Nodes.JsonObject o) => o.LastOrDefault(p => string.Equals(p.Key, "enabled", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<bool>();
        bool? liveEnabled;
        try
        {
            liveEnabled = Read(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(livePath), documentOptions: options)!.AsObject());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return; // a broken live manifest (or a non-boolean enabled) has no choice to keep, and an import must be able to repair it
        }

        var stagedPath = Path.Combine(staged, "backend.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(stagedPath), documentOptions: options)!.AsObject();
        var wanted = liveEnabled ?? true;
        if (Read(node) != wanted)
        {
            foreach (var key in node.Select(p => p.Key).Where(k => string.Equals(k, "enabled", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                node.Remove(key);
            }

            node["enabled"] = wanted;
            var temp = stagedPath + ".tmp";
            File.WriteAllText(temp, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, stagedPath, overwrite: true);
        }
    }

    public override void AfterChange(string id) => _catalog.Rescan();
}
